"""What the game ran: the counters of a build made with SSBU_OCC=... SSBU_OCC_COUNT=1 (tools/occ_opt.c), read from the
running game.

    python tools/dev/occcount.py <out.tsv> [--pid <pid>] [--from <seconds>] [--seconds <seconds>]

Waits --from seconds (default 0), then counts over --seconds (default 20). One line per function that ran in that time:
guest address, entries, guest instructions; the whole time's totals since the start in two more columns; last the write
marks set in that time (SSBU_STORE_MARKS=1). The counters are
not atomic: threads running the same function at once lose some."""
import ctypes
import struct
import subprocess
import sys
import time
from ctypes import wintypes as W


def arg(name, default):
    return type(default)(sys.argv[sys.argv.index(name) + 1]) if name in sys.argv else default


k32 = ctypes.WinDLL("kernel32", use_last_error=True)
psapi = ctypes.WinDLL("psapi")
k32.OpenProcess.restype = W.HANDLE
k32.ReadProcessMemory.argtypes = [W.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p]
psapi.EnumProcessModules.argtypes = [W.HANDLE, ctypes.c_void_p, W.DWORD, ctypes.c_void_p]
psapi.GetModuleBaseNameW.argtypes = [W.HANDLE, ctypes.c_void_p, W.LPWSTR, W.DWORD]


def read(h, at, n):
    b = ctypes.create_string_buffer(n)
    if not k32.ReadProcessMemory(h, at, b, n, None):
        raise OSError(f"cannot read {n} bytes at {at:#x}")
    return b.raw


def counters(h):
    """(address, size) of the DLL's .occcnt section."""
    mods, need = (ctypes.c_void_p * 1024)(), W.DWORD()
    psapi.EnumProcessModules(h, mods, ctypes.sizeof(mods), ctypes.byref(need))
    for m in mods[:need.value // 8]:
        name = ctypes.create_unicode_buffer(260)
        psapi.GetModuleBaseNameW(h, m, name, 260)
        if name.value.lower() == "ssbu_game.dll":
            pe = m + struct.unpack("<I", read(h, m + 0x3C, 4))[0]
            count, opt = struct.unpack("<H", read(h, pe + 6, 2))[0], struct.unpack("<H", read(h, pe + 20, 2))[0]
            for k in range(count):
                s = read(h, pe + 24 + opt + 40 * k, 40)
                if s[:8].rstrip(b"\0") == b".occcnt":
                    size, rva = struct.unpack_from("<II", s, 8)
                    return m + rva, size
    raise SystemExit("no counters: no ssbu_game.dll built with SSBU_OCC_COUNT=1 in this process")


def snapshot(h, where):
    out, raw = {}, read(h, *where)
    for a, n, i, m in struct.iter_unpack("<QQQQ", raw[:len(raw) // 32 * 32]):
        if a:
            out[a] = (n, i, m)
    return out


def main():
    pid = arg("--pid", 0)
    if not pid:
        for line in subprocess.run(["tasklist", "/FI", "IMAGENAME eq ssbu.exe", "/FO", "CSV", "/NH"], capture_output=True, text=True).stdout.splitlines():
            if "ssbu.exe" in line:
                pid = int(line.split('","')[1])
    h = k32.OpenProcess(0x410, False, pid)   # (query, read)
    if not h:
        raise SystemExit("no game running")
    time.sleep(arg("--from", 0.0))
    where = counters(h)
    a = snapshot(h, where)
    time.sleep(arg("--seconds", 20.0))
    b = snapshot(h, where)
    ran = 0
    with open(sys.argv[1], "w", newline="\n") as f:
        for g, (n, i, m) in sorted(b.items()):
            if i:
                n0, i0, m0 = a.get(g, (0, 0, 0))
                ran += i > i0
                f.write(f"{g:x}\t{n - n0}\t{i - i0}\t{n}\t{i}\t{m - m0}\n")
    print(f"{len(b):,} counted functions; {sum(v[1] > 0 for v in b.values()):,} ran since the start, {ran:,} in the time measured")


if __name__ == "__main__":
    main()
