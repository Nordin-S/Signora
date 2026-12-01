"""First boot's partition step (issue #191, player-spec.md §2.2): the reserved root slot and
the data partition, made by firstboot-partitions.sh on a sparse image file with sfdisk (no root,
no loop devices). The kernel-side steps (partx, mkfs, mounts) need a real device (Pi check)."""

import shutil
import subprocess
from pathlib import Path

import pytest

SCRIPT = (
    Path(__file__).resolve().parents[1]
    / "image/stage-signora/01-system/files/firstboot-partitions.sh"
)
pytestmark = pytest.mark.skipif(
    shutil.which("sfdisk") is None or shutil.which("sh") is None, reason="needs sfdisk"
)

SECTOR = 512
MIB = 2048  # sectors
BOOT_START, BOOT_SIZE = 8192, 1048576  # 512 MiB bootfs, as pi-gen builds it
ROOT_START, ROOT_SIZE = BOOT_START + BOOT_SIZE, 6291456  # a 3 GiB rootfs


def make_card(path: Path, gib: float, *, stale_fs_at: int | None = None) -> Path:
    """A flashed card: the image's bootfs and rootfs, nothing after them."""
    total = int(gib * 1024 * MIB)
    with path.open("wb") as f:
        f.truncate(total * SECTOR)
    script = f"label: dos\n{BOOT_START},{BOOT_SIZE},c\n{ROOT_START},{ROOT_SIZE},83\n"
    subprocess.run(["sfdisk", "-q", str(path)], input=script, text=True, check=True)
    if stale_fs_at is not None:  # an ext4 superblock magic from an earlier flash
        with path.open("r+b") as f:
            f.seek(stale_fs_at * SECTOR + 1024 + 56)
            f.write(b"\x53\xef")
    return path


def run(card: Path, total_sectors: int | None = None):
    total = total_sectors or card.stat().st_size // SECTOR
    return subprocess.run(
        ["sh", "-c", f'. "{SCRIPT}"; create_partitions "$1" "$2"', "sh", str(card), str(total)],
        capture_output=True,
        text=True,
    )


def table(card: Path) -> dict[int, dict[str, int | str]]:
    out = subprocess.run(
        ["sfdisk", "-q", "--dump", str(card)], capture_output=True, text=True, check=True
    ).stdout
    parts = {}
    for line in out.splitlines():
        if " : " not in line:
            continue
        name, fields = line.split(" : ")
        number = int(name.removeprefix(str(card)))
        entry: dict[str, int | str] = {}
        for item in fields.split(","):
            key, value = (x.strip() for x in item.split("="))
            entry[key] = value if key == "type" else int(value)
        parts[number] = entry
    return parts


def check_layout(card: Path):
    parts = table(card)
    assert sorted(parts) == [1, 2, 3, 4]  # the four MBR primaries, no more
    root, slot, data = parts[2], parts[3], parts[4]
    assert slot["size"] == root["size"]
    assert slot["type"] == "da"
    assert slot["start"] % MIB == 0 and data["start"] % MIB == 0
    assert slot["start"] >= root["start"] + root["size"]
    assert data["start"] >= slot["start"] + slot["size"]
    assert data["start"] + data["size"] == card.stat().st_size // SECTOR  # to the end of the card
    assert data["size"] >= 8388608
    return parts


def test_creates_slot_and_data_after_root(tmp_path):
    card = make_card(tmp_path / "card.img", 16)
    result = run(card)
    assert result.returncode == 0, result.stderr
    parts = check_layout(card)
    assert parts[3]["start"] == ROOT_START + ROOT_SIZE  # already 1 MiB aligned


def test_rerun_changes_nothing(tmp_path):
    card = make_card(tmp_path / "card.img", 16)
    assert run(card).returncode == 0
    before = card.read_bytes()[:512]
    assert run(card).returncode == 0
    assert card.read_bytes()[:512] == before
    check_layout(card)


def test_a_cut_before_the_table_write_converges(tmp_path):
    """The only cut that matters: before sfdisk wrote (nothing changed, possibly after the
    wipe), or after (both partitions there). The table is one 512-byte write."""
    card = make_card(tmp_path / "card.img", 16)
    slot_start = ROOT_START + ROOT_SIZE
    # A cut after the wipe, before the write: the wiped bytes are there, the table is not.
    with card.open("r+b") as f:
        f.seek(slot_start * SECTOR)
        f.write(bytes(4 * 1024 * 1024))
    assert set(table(card)) == {1, 2}
    assert run(card).returncode == 0
    check_layout(card)


def test_stale_file_system_signature_in_the_slot_is_wiped(tmp_path):
    """An older flash (or the previous layout) left an ext4 exactly where the slot starts."""
    card = make_card(tmp_path / "card.img", 16, stale_fs_at=ROOT_START + ROOT_SIZE)
    assert run(card).returncode == 0
    with card.open("rb") as f:
        f.seek((ROOT_START + ROOT_SIZE) * SECTOR + 1024 + 56)
        assert f.read(2) == b"\x00\x00"
    check_layout(card)


def test_a_card_too_small_for_four_gib_of_data_is_refused_untouched(tmp_path):
    # boot 0.5 + root 3 + slot 3 = 6.5 GiB, so 10 GiB leaves 3.5 GiB for data
    card = make_card(tmp_path / "card.img", 10)
    before = card.read_bytes()[:512]
    result = run(card)
    assert result.returncode != 0
    assert "too small" in result.stderr
    assert card.read_bytes()[:512] == before
    assert set(table(card)) == {1, 2}


def test_smallest_supported_card_fits(tmp_path):
    # 16 GB cards hold about 14.5 GiB: 0.5 + 3 + 3 leaves about 8 GiB of data
    card = make_card(tmp_path / "card.img", 14.5)
    assert run(card).returncode == 0
    assert table(card)[4]["size"] >= 7.9 * 1024 * MIB


def test_a_third_partition_that_is_not_the_slot_is_refused(tmp_path):
    """A table from some other layout (here the old one: data as partition 3)."""
    card = make_card(tmp_path / "card.img", 16)
    start = ROOT_START + ROOT_SIZE
    subprocess.run(
        ["sfdisk", "-q", "--append", str(card)], input=f"{start},,L\n", text=True, check=True
    )
    result = run(card)
    assert result.returncode != 0
    assert "not the reserved slot" in result.stderr


def test_other_stage_files_install_the_script():
    run_script = SCRIPT.parent.parent / "00-run.sh"
    assert "firstboot-partitions.sh" in run_script.read_text()
    assert (
        ". /usr/lib/signora/firstboot-partitions.sh" in (SCRIPT.parent / "firstboot.sh").read_text()
    )
