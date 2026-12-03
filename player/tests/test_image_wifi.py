"""First boot's Wi-Fi hardening (issue #236, player-spec.md §2.4): the keys written into the
imported keyfile, and the retry script's guard (no profile, nothing to do). NetworkManager
itself needs the Pi."""

import subprocess
from pathlib import Path

FILES = Path(__file__).resolve().parents[1] / "image/stage-signora/01-system/files"


def harden(path: Path) -> str:
    subprocess.run(
        ["sh", "-c", f'. "{FILES}/firstboot-wifi.sh"; harden_wifi_keyfile "$1"', "sh", str(path)],
        check=True,
    )
    return path.read_text()


def section(text: str, name: str) -> list[str]:
    out: list[str] = []
    inside = False
    for line in text.splitlines():
        if line.startswith("["):
            inside = line == f"[{name}]"
        elif inside and line:
            out.append(line)
    return out


def test_adds_keys_to_a_minimal_keyfile(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_text(
        "[connection]\nid=signora-wifi\ntype=wifi\n\n[wifi-security]\nkey-mgmt=wpa-psk\npsk=x\n"
    )
    text = harden(f)
    conn = section(text, "connection")
    assert {"auth-retries=0", "autoconnect-retries=0", "autoconnect=true"} <= set(conn)
    assert "id=signora-wifi" in conn
    assert set(section(text, "wifi-security")) == {"key-mgmt=wpa-psk", "psk=x", "psk-flags=0"}


def test_overrides_user_values(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_text(
        "[connection]\nauth-retries=3\nautoconnect-retries = 2\nautoconnect=false\n"
        "[wifi-security]\npsk-flags=1\npsk=x\n"
    )
    text = harden(f)
    conn = [ln.replace(" ", "") for ln in section(text, "connection")]
    for line in ("auth-retries=0", "autoconnect-retries=0", "autoconnect=true"):
        assert conn.count(line) == 1
    assert len(conn) == 4  # plus id
    assert section(text, "wifi-security").count("psk-flags=0") == 1
    assert "psk-flags=1" not in text


def test_open_network_gets_no_security_section(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_text("[connection]\nid=x\n\n[wifi]\nssid=cafe\n")
    text = harden(f)
    assert "[wifi-security]" not in text
    assert "psk-flags" not in text


def test_missing_connection_section_is_created(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_text("[wifi]\nssid=cafe\n")
    assert "auth-retries=0" in section(harden(f), "connection")


def test_profile_stays_0600_and_is_named_signora_wifi(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_text("[connection]\nid=HomeNet\n[wifi-security]\npsk=x\n")
    f.chmod(0o600)
    text = harden(f)
    assert f.stat().st_mode & 0o777 == 0o600
    assert section(text, "connection").count("id=signora-wifi") == 1
    assert "id=HomeNet" not in text


def test_canonical_section_names(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_text(
        "[connection]\nid=x\n[802-11-wireless]\nssid=a\n"
        "[802-11-wireless-security]\npsk-flags=1\npsk=x\n"
    )
    text = harden(f)
    assert "[wifi-security]" not in text
    assert text.count("[802-11-wireless-security]") == 1
    assert sorted(section(text, "802-11-wireless-security")) == ["psk-flags=0", "psk=x"]


def test_crlf_keyfile(tmp_path):
    f = tmp_path / "w.nmconnection"
    f.write_bytes(b"[connection]\r\nid=x\r\nauth-retries=3\r\n[wifi-security]\r\npsk=x\r\n")
    text = harden(f)
    assert "\r" not in text
    assert section(text, "connection").count("auth-retries=0") == 1
    assert "auth-retries=3" not in text
    assert "psk-flags=0" in section(text, "wifi-security")


def test_retry_script_does_nothing_without_a_profile():
    # The build host has no /etc/NetworkManager/system-connections/signora-wifi.nmconnection.
    result = subprocess.run(["sh", str(FILES / "wifi-retry.sh")], capture_output=True, text=True)
    assert result.returncode == 0
    assert result.stdout == "" and result.stderr == ""


def test_stage_installs_and_enables_the_retry():
    stage = FILES.parent
    run = (stage / "00-run.sh").read_text()
    for name in ("firstboot-wifi.sh", "wifi-retry.sh", "signora-wifi-retry.timer"):
        assert name in run
    assert "signora-wifi-retry.timer" in (stage / "01-run-chroot.sh").read_text()
    assert ". /usr/lib/signora/firstboot-wifi.sh" in (FILES / "firstboot.sh").read_text()
