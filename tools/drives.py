# SPDX-License-Identifier: GPL-3.0-or-later
"""Whether a file is on a drive the game can read it from while it is played: not one over the network, not a stick, a card or a
disk on a USB cable (pulled out, or slow), not a file whose bytes are only in the cloud (OneDrive, iCloud).

    python tools/drives.py <file>    why it is not, or nothing"""
import os
import subprocess
import sys

NETWORK = {"nfs", "nfs4", "cifs", "smb3", "smbfs", "9p", "afs", "ceph", "ncpfs", "davfs", "fuse.sshfs", "fuse.rclone", "fuse.davfs2", "fuse.gvfsd-fuse"}
OFFLINE = 0x1000 | 0x40000 | 0x400000   # (Windows' marks: offline, recalled when opened, recalled when read)


def _windows(path):
    import ctypes
    from ctypes import wintypes
    if getattr(os.stat(path), "st_file_attributes", 0) & OFFLINE:
        return "its bytes are only in the cloud"
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    where = ctypes.create_unicode_buffer(1024)
    if not k.GetVolumePathNameW(path, where, 1024):
        return None
    kind = k.GetDriveTypeW(where.value)
    if kind == 4:
        return "it is on a network drive"
    if kind in (2, 5):
        return "it is on a drive that can be taken out"
    volume = ctypes.create_unicode_buffer(64)
    if not k.GetVolumeNameForVolumeMountPointW(where.value, volume, 64):
        return None
    k.CreateFileW.restype = wintypes.HANDLE
    h = k.CreateFileW(volume.value.rstrip("\\"), 0, 3, None, 3, 0, None)   # (no access asked for: no administrator needed)
    if h == wintypes.HANDLE(-1).value:
        return None
    try:   # IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceProperty: STORAGE_DEVICE_DESCRIPTOR.BusType
        ask, out, got = (ctypes.c_uint32 * 3)(0, 0, 0), ctypes.create_string_buffer(1024), wintypes.DWORD()
        if k.DeviceIoControl(wintypes.HANDLE(h), 0x2D1400, ask, 12, out, 1024, ctypes.byref(got), None) and got.value >= 32:
            if int.from_bytes(out.raw[28:32], "little") in (4, 7, 12, 13):   # (1394, USB, SD, MMC)
                return "it is on a drive on a cable or a card"
    finally:
        k.CloseHandle(wintypes.HANDLE(h))
    return None


def _mount(path, lines):
    """(device number, file system) of the mount `path` is in, from /proc/self/mountinfo's lines."""
    best = (None, None, "")
    for line in lines:
        left, _, right = line.partition(" - ")
        p, q = left.split(), right.split()
        if len(p) < 5 or not q:
            continue
        at = p[4].encode().decode("unicode_escape").encode("latin-1", "replace").decode("utf-8", "replace")
        if (path == at or path.startswith(at.rstrip("/") + "/")) and len(at) >= len(best[2]):
            best = (p[2], q[0], at)
    return best[:2]


def _linux(path, mounts="/proc/self/mountinfo", sys_block="/sys/dev/block"):
    with open(mounts, encoding="utf-8", errors="replace") as f:
        device, system = _mount(os.path.realpath(path), f.read().splitlines())
    if system in NETWORK:
        return "it is on a network drive"
    real = os.path.realpath(os.path.join(sys_block, device)) if device else ""
    if "/usb" in real:
        return "it is on a drive on a cable or a card"
    for folder in (real, os.path.dirname(real)):   # (a partition's own folder is inside its disk's)
        try:
            with open(os.path.join(folder, "removable"), encoding="ascii") as f:
                if f.read().strip() == "1":
                    return "it is on a drive that can be taken out"
        except OSError:
            pass
    return "it is on a drive on a cable or a card" if "/mmc" in real and _card(real) else None


def _card(real):
    """An SD card, not the memory soldered into the PC (a Steam Deck's 64 GB)."""
    while len(real) > 1:
        try:
            with open(os.path.join(real, "type"), encoding="ascii") as f:
                return f.read().strip() == "SD"
        except OSError:
            real = os.path.dirname(real)
    return False


def _mac(path):
    if getattr(os.stat(path), "st_flags", 0) & 0x40000000:   # (SF_DATALESS)
        return "its bytes are only in the cloud"
    where = os.path.realpath(path)
    while not os.path.ismount(where):
        where = os.path.dirname(where)
    said = subprocess.run(["/sbin/mount"], capture_output=True, text=True, timeout=20).stdout
    line = next((l for l in said.splitlines() if f" on {where} (" in l), "")
    if line and "local" not in line.rsplit("(", 1)[1]:
        return "it is on a network drive"
    info = subprocess.run(["/usr/sbin/diskutil", "info", where], capture_output=True, text=True, timeout=30).stdout
    said = {k.strip(): v.strip() for k, _, v in (l.partition(":") for l in info.splitlines())}
    if said.get("Device Location") == "External" or said.get("Removable Media") == "Removable":
        return "it is on a drive on a cable or a card"
    return None


UNKNOWN = "what drive it is on could not be told"
# STORAGE_BUS_TYPE of a disk that is in the PC: SCSI, ATAPI, ATA, RAID, SAS, SATA, a virtual machine's, Storage Spaces, NVMe, SCM, UFS
INSIDE = {1, 2, 3, 8, 10, 11, 14, 16, 17, 18, 19}
LOCAL = {"ext2", "ext3", "ext4", "btrfs", "xfs", "f2fs", "jfs", "bcachefs", "ntfs", "ntfs3", "fuseblk", "exfat", "vfat"}


def _bus(path):
    """(Windows) The bus of the disk `path` is on (STORAGE_BUS_TYPE), or None."""
    import ctypes
    from ctypes import wintypes
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    where, volume = ctypes.create_unicode_buffer(1024), ctypes.create_unicode_buffer(64)
    if (not k.GetVolumePathNameW(path, where, 1024) or k.GetDriveTypeW(where.value) != 3
            or not k.GetVolumeNameForVolumeMountPointW(where.value, volume, 64)):
        return None
    k.CreateFileW.restype = wintypes.HANDLE
    h = k.CreateFileW(volume.value.rstrip("\\"), 0, 3, None, 3, 0, None)
    if h == wintypes.HANDLE(-1).value:
        return None
    try:
        ask, out, got = (ctypes.c_uint32 * 3)(0, 0, 0), ctypes.create_string_buffer(1024), wintypes.DWORD()
        if k.DeviceIoControl(wintypes.HANDLE(h), 0x2D1400, ask, 12, out, 1024, ctypes.byref(got), None) and got.value >= 32:
            return int.from_bytes(out.raw[28:32], "little")
    finally:
        k.CloseHandle(wintypes.HANDLE(h))
    return None


def _disks(name, sys_class="/sys/class/block"):
    """(Linux) The real folders of the disks behind a block device: itself, or what an encrypted or joined one (dm, md) lies on."""
    real = os.path.realpath(os.path.join(sys_class, name))
    try:
        under = os.listdir(os.path.join(real, "slaves"))
    except OSError:
        under = []
    return [d for n in under for d in _disks(n, sys_class)] if under else [real] if os.path.isdir(real) else []


def _inside_linux(path, mounts="/proc/self/mountinfo", sys_class="/sys/class/block"):
    with open(mounts, encoding="utf-8", errors="replace") as f:
        lines = f.read().splitlines()
    device, system = _mount(path, lines)
    if system not in LOCAL:
        return False
    # (btrfs has a device number of its own: its disk is the one the mount names)
    source = next((l.partition(" - ")[2].split()[1] for l in lines if l.split()[2:3] == [device] and len(l.partition(" - ")[2].split()) > 1), "")
    disks = _disks(os.path.basename(os.path.realpath(source)), sys_class) if source.startswith("/dev/") else []

    def fixed(real):
        if "/usb" in real or "/mmc" in real and _card(real):
            return False
        for folder in (real, os.path.dirname(real)):
            try:
                with open(os.path.join(folder, "removable"), encoding="ascii") as f:
                    return f.read().strip() == "0"
            except OSError:
                pass
        return False
    return bool(disks) and all(map(fixed, disks))


def _inside_mac(path):
    while not os.path.ismount(path):
        path = os.path.dirname(path)
    info = subprocess.run(["/usr/sbin/diskutil", "info", path], capture_output=True, text=True, timeout=30).stdout
    return any(l.split(":", 1)[0].strip() == "Device Location" and l.split(":", 1)[1].strip() == "Internal" for l in info.splitlines() if ":" in l)


def not_sure(path):
    """why_not, for what cannot be taken back (tools/free_copy.py removes the other copy of the data): a drive that cannot be told to be a
    disk inside this computer is none, and links on the way are followed first."""
    try:
        path = os.path.realpath(path)
        why = why_not(path)
        if why:
            return why
        inside = _bus(path) in INSIDE if os.name == "nt" else _inside_mac(path) if sys.platform == "darwin" else _inside_linux(path)
        return None if inside else UNKNOWN
    except (OSError, ValueError, AttributeError, IndexError, subprocess.SubprocessError):
        return UNKNOWN


def why_not(path):
    """Why the game should not read `path` where it is, in words, or None. A drive that cannot be asked counts as a good one."""
    try:
        return (_windows if os.name == "nt" else _mac if sys.platform == "darwin" else _linux)(os.path.abspath(path))
    except (OSError, ValueError, AttributeError, subprocess.SubprocessError):
        return None


if __name__ == "__main__":
    said = why_not(sys.argv[1])
    if said:
        print(said)
