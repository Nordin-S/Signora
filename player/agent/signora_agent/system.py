"""What the device knows about itself (player-spec.md §6.6): network, identity facts for pairing,
health and inventory. Every probe is best effort: a missing tool or file gives `None`, never an
error, so a workstation and a Pi run the same code.

Blocking calls (subprocesses, sysfs): run these functions in a thread.
"""

import os
import platform
import re
import socket
import subprocess
import time
import unicodedata
from pathlib import Path
from typing import Any

import psutil

from signora_common.ipc import Network

PROC_MODEL = Path("/proc/device-tree/model")
PROC_SERIAL = Path("/proc/device-tree/serial-number")
CPUINFO = Path("/proc/cpuinfo")
BOOT_ID = Path("/proc/sys/kernel/random/boot_id")
OS_RELEASE = Path("/etc/os-release")
THERMAL = Path("/sys/class/thermal/thermal_zone0/temp")
SYS_NET = Path("/sys/class/net")
DRM = Path("/sys/class/drm")
CONNECTOR = "HDMI-A-1"

_MAC = re.compile(r"[0-9a-f]{2}(:[0-9a-f]{2}){5}")
_COMMAND_TIMEOUT = 3.0


def plain_text(value: object, max_length: int) -> str | None:
    """One line of device-supplied text the API accepts (api-spec.md §8.1): no control or
    format characters, no lone surrogates, at most `max_length` characters. None if empty."""
    if not isinstance(value, str):
        return None
    text = "".join(
        char for char in value if unicodedata.category(char) not in ("Cc", "Cf", "Cs", "Zl", "Zp")
    ).strip()
    return text[:max_length] or None


def normalize_mac(value: str) -> str | None:
    """`aa:bb:cc:dd:ee:ff`, lowercase, as the API requires; None for anything else (including
    the all-zero address of virtual interfaces)."""
    mac = value.strip().lower().replace("-", ":")
    if not _MAC.fullmatch(mac) or mac == "00:00:00:00:00:00":
        return None
    return mac


def _read(path: Path) -> str | None:
    try:
        return path.read_text(errors="replace").strip("\x00\n ")
    except OSError:
        return None


def _run(*command: str) -> str | None:
    try:
        result = subprocess.run(
            command, capture_output=True, text=True, timeout=_COMMAND_TIMEOUT, check=False
        )
    except (OSError, subprocess.SubprocessError):
        return None
    return result.stdout.strip() if result.returncode == 0 else None


def model() -> str:
    return plain_text(_read(PROC_MODEL), 100) or platform.machine() or "unknown"


def serial() -> str | None:
    value = _read(PROC_SERIAL)
    if not value:
        cpuinfo = _read(CPUINFO) or ""
        match = re.search(r"^Serial\s*:\s*(\S+)", cpuinfo, re.MULTILINE)
        value = match.group(1) if match else None
    return plain_text(value, 64)


def _physical_interfaces() -> list[str]:
    """Network interfaces backed by hardware (`/sys/class/net/<name>/device`), sorted."""
    try:
        names = sorted(entry.name for entry in SYS_NET.iterdir())
    except OSError:
        return []
    return [name for name in names if (SYS_NET / name / "device").exists()]


def _kind(name: str) -> str | None:
    if name.startswith(("wl", "wlan")):
        return "wifi"
    if name.startswith(("en", "eth")):
        return "ethernet"
    return None


def macs() -> list[str]:
    addresses = psutil.net_if_addrs()
    result: list[str] = []
    for name in _physical_interfaces():
        for address in addresses.get(name, []):
            mac = normalize_mac(address.address) if address.family == psutil.AF_LINK else None
            if mac and mac not in result:
                result.append(mac)
    return result[:8]


def _ipv4(name: str, addresses: dict[str, list[Any]]) -> list[str]:
    return [a.address for a in addresses.get(name, []) if a.family == socket.AF_INET]


def wifi_ssid() -> str | None:
    """The SSID of the active Wi-Fi connection, from NetworkManager."""
    output = _run("nmcli", "-t", "-f", "ACTIVE,SSID", "device", "wifi")
    return parse_nmcli_ssid(output) if output else None


def parse_nmcli_ssid(output: str) -> str | None:
    """`nmcli -t` escapes `:` and `\\` in values with a backslash."""
    for line in output.splitlines():
        if line.startswith("yes:"):
            ssid = re.sub(r"\\(.)", r"\1", line[4:])
            return plain_text(ssid, 32)
    return None


def network() -> Network:
    """The network line for the screens (player-spec.md §7.4): the first interface that is up
    with an IPv4 address, Ethernet before Wi-Fi; else the first that is up; else none."""
    stats = psutil.net_if_stats()
    addresses = psutil.net_if_addrs()
    candidates = [
        (name, kind)
        for name in _physical_interfaces()
        if (kind := _kind(name)) and name in stats and stats[name].isup
    ]
    candidates.sort(key=lambda item: (not _ipv4(item[0], addresses), item[1] != "ethernet"))
    if not candidates:
        return Network(kind="none", address=None, ssid=None)
    name, kind = candidates[0]
    ipv4 = _ipv4(name, addresses)
    return Network(
        kind=kind,  # type: ignore[arg-type]
        address=ipv4[0] if ipv4 else None,
        ssid=wifi_ssid() if kind == "wifi" else None,
    )


def device_info(player_version: str) -> dict[str, Any]:
    """`deviceInfo` for pairing (api-spec.md §8.1): only the documented fields, within limits."""
    info: dict[str, Any] = {
        "model": model(),
        "serial": serial(),
        "macs": macs(),
        "playerVersion": plain_text(player_version, 100),
        "hostname": plain_text(socket.gethostname(), 100),
    }
    return {key: value for key, value in info.items() if value not in (None, [])}


def boot_id() -> str | None:
    return plain_text(_read(BOOT_ID), 64)


def uptime_seconds() -> int:
    return max(0, int(time.time() - psutil.boot_time()))


def clock_synced() -> bool:
    return _run("timedatectl", "show", "-p", "NTPSynchronized", "--value") == "yes"


def cpu_temp_c() -> float | None:
    value = _read(THERMAL)
    try:
        return round(int(value) / 1000, 1) if value else None
    except ValueError:
        return None


def throttled_flags() -> int | None:
    output = _run("vcgencmd", "get_throttled")  # "throttled=0x50000"
    if not output or "=" not in output:
        return None
    try:
        return int(output.split("=", 1)[1], 16)
    except ValueError:
        return None


def health(data_dir: Path, display: dict[str, Any]) -> dict[str, Any]:
    """`health` for a check-in (api-spec.md §8.2)."""
    try:
        disk = os.statvfs(data_dir)
        free, total = disk.f_bavail * disk.f_frsize, disk.f_blocks * disk.f_frsize
    except OSError:
        free = total = None
    return {
        "cpuPercent": psutil.cpu_percent(interval=None),  # since the previous call
        "memoryPercent": psutil.virtual_memory().percent,
        "cpuTempC": cpu_temp_c(),
        "throttledFlags": throttled_flags(),
        "diskFreeBytes": free,
        "diskTotalBytes": total,
        "droppedPlaybackEvents": 0,  # the check-in replaces it with the buffer's count
        "display": display,
    }


def _connector() -> Path | None:
    try:
        return next(iter(sorted(DRM.glob(f"card*-{CONNECTOR}"))), None)
    except OSError:
        return None


def parse_edid(edid: bytes) -> dict[str, Any] | None:
    """Manufacturer, product code, serial and preferred mode from an EDID base block."""
    if len(edid) < 128 or edid[:8] != b"\x00\xff\xff\xff\xff\xff\xff\x00":
        return None
    packed = int.from_bytes(edid[8:10], "big")
    manufacturer = "".join(chr(((packed >> shift) & 0x1F) + 64) for shift in (10, 5, 0))
    product = int.from_bytes(edid[10:12], "little")
    serial = None
    name = None
    preferred = None
    for offset in range(54, 126, 18):
        block = edid[offset : offset + 18]
        pixel_clock = int.from_bytes(block[0:2], "little")
        if pixel_clock and preferred is None:
            # The first detailed timing descriptor is the preferred mode.
            h_active = block[2] | (block[4] & 0xF0) << 4
            h_blank = block[3] | (block[4] & 0x0F) << 8
            v_active = block[5] | (block[7] & 0xF0) << 4
            v_blank = block[6] | (block[7] & 0x0F) << 8
            total = (h_active + h_blank) * (v_active + v_blank)
            refresh = round(pixel_clock * 10_000 / total) if total else 0
            preferred = f"{h_active}x{v_active}@{refresh}"
        elif not pixel_clock and block[3] in (0xFF, 0xFC):
            text = block[5:18].split(b"\n")[0].decode("ascii", "replace").strip()
            if block[3] == 0xFF:
                serial = text
            else:
                name = text
    result = {
        "manufacturer": plain_text(manufacturer, 200),
        "model": plain_text(name, 200) or f"{product:04X}",
        "serial": plain_text(serial, 200),
        "preferredMode": preferred,
    }
    return result


def edid_and_modes() -> tuple[dict[str, Any] | None, list[str]]:
    connector = _connector()
    if connector is None:
        return None, []
    try:
        edid = parse_edid((connector / "edid").read_bytes())
    except OSError:
        edid = None
    modes: list[str] = []
    for mode in (_read(connector / "modes") or "").splitlines():
        if (text := plain_text(mode, 200)) and text not in modes:
            modes.append(text)
    return edid, modes[:64]


def _os_name() -> str | None:
    match = re.search(r'^PRETTY_NAME="?([^"\n]*)"?', _read(OS_RELEASE) or "", re.MULTILINE)
    return plain_text(match.group(1), 200) if match else None


def inventory(renderer_version: str | None, mpv_version: str | None) -> dict[str, Any]:
    """`inventory` for a check-in (api-spec.md §8.2): sent after boot and every 15 minutes."""
    addresses = psutil.net_if_addrs()
    ssid = wifi_ssid()
    interfaces = []
    for name in _physical_interfaces()[:8]:
        mac = next(
            (
                normalize_mac(a.address)
                for a in addresses.get(name, [])
                if a.family == psutil.AF_LINK
            ),
            None,
        )
        interfaces.append(
            {
                "name": plain_text(name, 200),
                "mac": mac,
                "ipv4": _ipv4(name, addresses)[:8],
                "wifiSsid": ssid if _kind(name) == "wifi" else None,
                "signalDbm": None,
            }
        )
    edid, modes = edid_and_modes()
    return {
        "model": plain_text(model(), 200),
        "serial": serial(),
        "os": _os_name(),
        "kernel": plain_text(platform.release(), 200),
        "rendererVersion": plain_text(renderer_version, 200),
        "mpvVersion": plain_text(mpv_version, 200),
        "network": interfaces,
        "edid": edid,
        "modes": modes,
    }
