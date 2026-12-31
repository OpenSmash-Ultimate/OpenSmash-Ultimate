#!/usr/bin/env python3
"""Compressed packages (.nsz) made plain (.nsp) again, so the other tools can read them.

Usage:
  nsz.py <package.nsz> <out.nsp>

An .nsz is a PFS0 (as an .nsp) whose .ncz entries are NCAs with their body compressed: the first
0x4000 bytes are the NCA header as it is, then 'NCZSECTN' (the sections: offset, size, crypto
type, key, counter), then one zstd stream or 'NCZBLOCK' (blocks of 2^exp bytes, each zstd or
stored), holding the decrypted body from 0x4000 on. The NCA is rebuilt by decompressing and
encrypting each section again (AES-128-CTR for crypto types 3 and 4: the counter is the section's
upper 8 bytes and the offset / 16). No keys are needed: the section keys travel in the NCZ header.
Other entries (tickets, certificates, .cnmt) are copied.

tools/gamefiles.py takes an .nsz in a game folder through plain_nsp: the plain copy is made once
in dump/nsz/ (several GB, minutes), and made again only when the .nsz changes.
(Ported from ssbu-recomp's tools/extract/nsz_to_nsp.py.)

A split copy (0.6.4; split_wanted: a build that gives the plain copy back as soon as it is done with it): an update's
data, 3.6 of its 3.9 GB, is in the .nsz as tools/update.py writes it to dump/modules/romfs_patch.bin - decrypted. It was
encrypted here into the plain copy, read back there, decrypted and written again. In a split copy it goes to a file of
its own (<name>.nsp.body), the plain copy has a hole (a sparse file) in its place and <name>.nsp.split says so: Split,
which tools/nca.py reads that section through. update.py apply makes the body romfs_patch.bin itself (Split.take).
"""
import bisect
import json
import os
import struct
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import aes_ctr  # noqa: E402
import objcache  # noqa: E402
import patient  # noqa: E402

try:
    from compression.zstd import ZstdDecompressor, decompress as zstd_decompress   # Python 3.14
except ImportError:                                                                  # 3.10 to 3.13
    import zstandard

    def zstd_decompress(data):
        return zstandard.ZstdDecompressor().decompressobj().decompress(data)

    class ZstdDecompressor:   # (only what ncz_to_nca uses: decompress() of the stream piece by piece)
        def __init__(self):
            # (write_size: the default 128 KB output steps made the 3.6 GB update ~18x slower than zstd itself -
            # 13.8 s a GB against 0.75; 4 MB steps: 1.3 s a GB)
            self._d = zstandard.ZstdDecompressor().decompressobj(write_size=1 << 22)

        def decompress(self, data):
            return self._d.decompress(data)

def _log(line):   # (stderr: gamefiles.py --json keeps stdout for its answer)
    print(line, file=sys.stderr, flush=True)


def _patiently(do, what):
    """do(), tried again for about ten seconds when it is refused (PermissionError): on Windows an antivirus that reads
    a new file, here one of 3.6 GB, holds it open meanwhile. The log says so when it was."""
    began = time.monotonic()
    for attempt in range(40):
        try:
            done = do()
        except PermissionError:
            if attempt == 39:
                _log("[nsz] %s: still refused after %.1f s" % (what, time.monotonic() - began))
                raise
            time.sleep(0.25)
        else:
            if attempt:
                _log("[nsz] %s: refused %d time(s), done after %.1f s" % (what, attempt, time.monotonic() - began))
            return done


def _cut(path, size):
    """The file without what follows its first `size` bytes. Refused for good, it stays longer: disk space, and nothing
    reads by its length (the layer map and .split say how much of it counts). The next run cuts it."""
    def cut():
        with open(path, "r+b") as f:
            f.truncate(size)
    try:
        _patiently(cut, "cutting " + os.path.basename(path))
    except PermissionError:
        _log("[nsz] %s stays %d bytes longer than it needs to be" % (path, os.path.getsize(path) - size))


ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CACHE = os.path.join(ROOT, "dump", "nsz")
CHUNK = 16 << 20


def pfs0(f):
    """[(name, absolute offset, size)] of a PFS0's entries."""
    f.seek(0)
    magic, count, strsize, _ = struct.unpack("<4sIII", f.read(16))
    if magic != b"PFS0":
        raise ValueError("not a PFS0 package")
    ents = [struct.unpack("<QQII", f.read(24)) for _ in range(count)]
    strings = f.read(strsize)
    base = 16 + 24 * count + strsize
    return [(strings[n:strings.index(b"\0", n)].decode(), base + o, s) for o, s, n, _ in ents]


def encrypt(secs, off, data, starts=None):
    """The decrypted bytes of the NCA at off (0x4000 or more), encrypted where a section says so. starts: the
    sections' offsets (sorted with them, ncz_to_nca's), to go only through the sections this piece is in (an update
    has ~8,800, and every piece went through all of them)."""
    out = bytearray(data)
    first = 0
    if starts is not None:
        first = max(0, bisect.bisect_right(starts, off) - 1)
    end = off + len(data)
    for s_off, s_size, crypto, key, ctr in secs[first:]:
        if starts is not None and s_off >= end:
            break
        lo, hi = max(off, s_off), min(end, s_off + s_size)
        if lo >= hi or crypto not in (3, 4):
            continue
        a = lo & ~0xF                          # (CTR works in 16-byte steps)
        pad = lo - a
        piece = bytes(pad) + bytes(out[lo - off:hi - off]) if pad else memoryview(out)[lo - off:hi - off]
        out[lo - off:hi - off] = memoryview(aes_ctr.crypt(key, ctr[:8] + (a >> 4).to_bytes(8, "big"), piece))[pad:]
    return out


class Body:
    """Where ncz_to_nca writes: the NCA's bytes to dst, but [0x4000, end) decrypted to `body`, a hole in dst (body
    None: all to dst)."""
    def __init__(self, dst, body=None, end=0):
        self.dst, self.body, self.end = dst, body, end

    def write(self, secs, off, data, starts):
        if self.body and off < self.end:
            n = min(len(data), self.end - off)
            self.body.write(memoryview(data)[:n])
            self.dst.seek(n, os.SEEK_CUR)
            off, data = off + n, data[n:]
        if data:
            self.dst.write(encrypt(secs, off, data, starts))


def beside(items, room=2):
    """items, which on a Mac are made in a thread of their own, up to `room` of them ahead: a package's reading, its
    decompression and its writing go on at once there (none of the three holds Python's lock). Elsewhere: items."""
    if sys.platform != "darwin":
        yield from items
        return
    import queue
    import threading
    ready, stop = queue.Queue(room), threading.Event()

    def make():
        failed = None
        try:
            for item in items:
                ready.put((item, None, False))
                if stop.is_set():
                    break
        except BaseException as e:   # (said where the items are used)
            failed = e
        ready.put((None, failed, True))

    thread = threading.Thread(target=make, daemon=True)
    thread.start()
    last = False
    try:
        while not last:
            item, failed, last = ready.get()
            if failed:
                raise failed
            if not last:
                yield item
    finally:   # (left before its end, by an error where the items are used: the thread ends too, the file it reads may be closed)
        stop.set()
        while not last:
            last = ready.get()[2]
        thread.join()


def ncz_to_nca(src, start, size, dst, body=None, end=0):
    """The NCA of the NCZ at src[start:start+size], written to dst; its size. body, end: Body's."""
    to = Body(dst, body, end)
    src.seek(start)
    dst.write(src.read(0x4000))
    magic, n = struct.unpack("<8sQ", src.read(16))
    if magic != b"NCZSECTN":
        raise ValueError("no NCZSECTN after the NCA header")
    secs = []
    for _ in range(n):
        o, s, crypto, _pad = struct.unpack("<QQQQ", src.read(32))
        secs.append((o, s, crypto, src.read(16), src.read(16)))
    pos = src.tell()
    off = 0x4000
    order = sorted(range(len(secs)), key=lambda i: secs[i][0])
    if all(secs[order[i]][0] + secs[order[i]][1] <= secs[order[i + 1]][0] for i in range(len(order) - 1)):
        secs = [secs[i] for i in order]          # (sections that don't overlap: encrypt looks up the ones a piece is in)
        starts = [sec[0] for sec in secs]
    else:
        starts = None                          # (overlapping sections: each piece goes through all of them, as before)
    if src.read(8) == b"NCZBLOCK":
        _ver, _typ, _u, exp, nblk, total = struct.unpack("<BBBBIQ", src.read(16))
        sizes = struct.unpack("<%dI" % nblk, src.read(4 * nblk))
        bsize = 1 << exp

        def plain():
            at = off
            for i, raw in enumerate(beside(src.read(cs) for cs in sizes)):
                want = min(bsize, 0x4000 + total - at) if i == nblk - 1 else bsize
                data = raw if sizes[i] >= want else zstd_decompress(raw)
                yield data
                at += len(data)
    else:
        src.seek(pos)

        def pieces():
            left = start + size - pos
            while left > 0:
                piece = src.read(min(CHUNK, left))
                if not piece:
                    break
                left -= len(piece)
                yield piece

        def plain():
            d = ZstdDecompressor()
            for piece in beside(pieces()):
                data = d.decompress(piece)
                if data:
                    yield data
    for data in beside(plain()):
        to.write(secs, off, data, starts)
        off += len(data)
    return off


def make_sparse(f):
    """The open file marked sparse (Windows; the parts never written take no disk). False where it can't be. APFS leaves
    out what was never written of any file, and so do Linux's file systems; a disk that does not (exFAT) holds zeros there,
    which read the same."""
    if sys.platform in ("darwin", "linux"):
        return True
    if sys.platform != "win32":
        return False
    import ctypes
    import msvcrt
    from ctypes import wintypes
    call = ctypes.WinDLL("kernel32").DeviceIoControl
    call.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD,
                     ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    call.restype = wintypes.BOOL
    return bool(call(msvcrt.get_osfhandle(f.fileno()), 0x900C4, None, 0, None, 0, ctypes.byref(wintypes.DWORD()), None))   # (FSCTL_SET_SPARSE)


def split_wanted(env=os.environ):
    """Whether an update's plain copy is made split: only in a build that removes the copy as soon as the game data is
    set up (SSBU_TRIM with nsp: "Save disk space", on by default). SSBU_NSZ_SPLIT=0: never, as before."""
    return (sys.platform in ("win32", "darwin", "linux") and env.get("SSBU_NSZ_SPLIT", "1").strip() != "0"
            and "nsp" in env.get("SSBU_TRIM", "").lower().replace(",", " ").split())


class Split:
    """The decrypted section of a split copy: [0x4000, end) of the NCA at `nca` in the .nsp, in one file or more, one
    after the other (parts: [path, size])."""
    def __init__(self, nsp):
        self.path = nsp + ".split"
        try:
            with open(self.path, encoding="utf-8") as f:
                said = json.load(f)
            self.nca, self.end, self.parts, self.files = said["nca"], said["end"], said["parts"], {}
        except (ValueError, KeyError, TypeError) as e:   # (an empty or cut file, a power cut's: the copy is made again, plain_nsp)
            if os.path.exists(nsp + ".src"):
                os.remove(nsp + ".src")
            raise ValueError("%s, made from your .nsz, is damaged. Try again: it is made once more." % os.path.basename(nsp)) from e

    @staticmethod
    def of(nsp, offset):
        """The Split of the NCA at `offset` of this package, or None."""
        if not os.path.exists(nsp + ".split"):
            return None
        split = Split(nsp)
        return split if split.nca == offset else None

    def whole(self):
        """Every part is there (romfs_patch.bin can be gone: the game data set up again)."""
        return (sum(size for _p, size in self.parts) == self.end - 0x4000
                and all(os.path.isfile(p) and os.path.getsize(p) >= size for p, size in self.parts))

    def save(self):
        with open(self.path + ".partial", "w", encoding="utf-8") as f:
            json.dump({"nca": self.nca, "end": self.end, "parts": self.parts}, f)
        _patiently(lambda: os.replace(self.path + ".partial", self.path), "the split copy's list")

    def read(self, off, size):
        """The decrypted bytes at `off` of the NCA."""
        out, at = [], 0x4000
        for path, n in self.parts:
            lo, hi = max(off, at), min(off + size, at + n)
            if lo < hi:
                f = self.files.get(path) or self.files.setdefault(path, open(path, "rb"))
                f.seek(lo - at)
                out.append(f.read(hi - lo))
            at += n
        return out[0] if len(out) == 1 else b"".join(out)

    def close(self):
        for f in self.files.values():
            f.close()
        self.files = {}

    def take(self, path, size):
        """The section's first `size` bytes become the file `path`, moved there, not copied; what follows them goes to
        <name>.nsp.tail. False when they can't be (then they are copied: update.write_patch_data)."""
        (body, whole), *rest = self.parts
        path = os.path.abspath(path)
        if os.path.normcase(body) == os.path.normcase(path) and whole == size:
            # (it is there already: a run stopped between the move and the cut to size, or the data set up again. Written anew
            # it would be read while it is replaced, which Windows refuses, each time)
            self.close()
            if os.path.getsize(path) < size:   # (the cut would fill it up with zeros)
                raise ValueError("%s is shorter than it was made: run this again" % path)
            _cut(path, size)
            return True
        if rest or whole < size or os.path.normcase(body) == os.path.normcase(path):
            return False
        tail = self.path[:-len(".split")] + ".tail"
        with open(tail, "wb") as out, open(body, "rb") as f:
            f.seek(size)
            while data := f.read(CHUNK):
                out.write(data)
        self.close()
        was, said = self.parts, False
        try:
            # (an older one there goes first, or, cut short after the save, it would be taken for this one)
            if os.path.exists(path):
                objcache._retried(lambda: os.remove(path))
            # (said first: cut short between the two, a part is missing, and the plain copy is made again - whole)
            self.parts = [[path, size], [os.path.abspath(tail), whole - size]]
            self.save()
            said = True
            _patiently(lambda: os.replace(body, path), "moving " + os.path.basename(path))   # (given up, it is copied: 3.6 GB)
        except OSError:
            self.parts = was
            if said:   # (else the list on the disk is still the old one)
                self.save()
            return False
        _cut(path, size)
        return True


def convert(src_path, out_path, log=_log, split=None):
    """A plain .nsp of the .nsz at src_path, at out_path (written as out_path.partial first). The header goes first
    with room for its table (the names are known before the sizes), the entries after it, and the table is written
    in at the end: the NCAs were written whole to a .body file and copied behind the header (3.9 GB written twice).
    split: (an .ncz's name, the end of its section to keep decrypted), for a split copy where the disk can hold one."""
    partial, body, kept = out_path + ".partial", out_path + ".body", None
    for old in (out_path + ".split", body, out_path + ".tail"):
        if os.path.exists(old):
            os.remove(old)
    with open(src_path, "rb") as src:
        ents = pfs0(src)
        names = [n[:-4] + ".nca" if n.lower().endswith(".ncz") else n for n, _o, _s in ents]
        strings = b"".join(n.encode() + b"\0" for n in names)
        strings += b"\0" * ((-(16 + 24 * len(names) + len(strings))) % 0x20)
        head = 16 + 24 * len(names) + len(strings)
        out_ents = []
        with open(partial, "wb") as out:
            out.write(bytes(head))
            if split and not make_sparse(out):
                split = None
            for (name, off, size), new_name in zip(ents, names):
                at = out.tell() - head
                if split and name == split[0]:
                    with open(body, "wb") as plain:
                        n = ncz_to_nca(src, off, size, out, plain, split[1])
                    kept = {"nca": head + at, "end": split[1], "parts": [[os.path.abspath(body), split[1] - 0x4000]]}
                elif name.lower().endswith(".ncz"):
                    n = ncz_to_nca(src, off, size, out)
                else:
                    src.seek(off)
                    left = size
                    while left:
                        b = src.read(min(CHUNK, left))
                        out.write(b)
                        left -= len(b)
                    n = size
                out_ents.append((new_name, at, n))
                log("    %-48s %14s bytes" % (new_name, format(n, ",")))
            name_off, table = 0, b""
            for n, at, size in out_ents:
                table += struct.pack("<QQII", at, size, name_off, 0)
                name_off += len(n) + 1
            out.seek(0)
            out.write(struct.pack("<4sIII", b"PFS0", len(out_ents), len(strings), 0) + table + strings)
    if kept:
        with open(out_path + ".split", "w", encoding="utf-8") as f:
            json.dump(kept, f)
        if not Split(out_path).whole():
            raise ValueError("%s: the package ends early" % os.path.basename(src_path))
    patient.replace(partial, out_path)


def stamp_of(path):
    """An .nsz's size and time, as its plain copy's <name>.nsp.src says (tools/trim.py looks for it too)."""
    st = os.stat(path)
    return "%d %d" % (st.st_size, int(st.st_mtime))


def _boot():
    """(Linux) Which start of the PC this is: after another one, a power cut perhaps, a split copy is made again. Nothing
    is flushed to the disk while it is made, and a file cut to its size can then hold zeros. "" elsewhere."""
    try:
        with open("/proc/sys/kernel/random/boot_id", encoding="ascii") as f:
            return " " + f.read().strip()
    except (OSError, ValueError):
        return ""


def plain_nsp(nsz_path, cache=CACHE, log=_log, split=None):
    """The plain .nsp for an .nsz: dump/nsz/<name>.nsp, made now unless it is there from this
    very .nsz (its size and time, in <name>.nsp.src; a split copy's says "split" too, so that an older OpenSmash's
    tools, which can't read one, make their own). split: what gives convert's, asked when the copy is to be made."""
    os.makedirs(cache, exist_ok=True)
    out = os.path.join(cache, os.path.splitext(os.path.basename(nsz_path))[0] + ".nsp")
    stamp = out + ".src"
    want = stamp_of(nsz_path)
    want_split = want + _boot() + " split"
    try:
        with open(stamp, encoding="utf-8") as f:
            said = f.read().strip()
        if os.path.isfile(out) and (said == want and not os.path.exists(out + ".split")
                                    or said == want_split and os.environ.get("SSBU_NSZ_SPLIT", "1").strip() != "0"
                                    and Split(out).whole()):
            return out
    except (OSError, ValueError, KeyError):
        pass
    if os.path.exists(stamp):   # (the copy is about to change)
        os.remove(stamp)
    log("  %s: compressed (.nsz); making a plain copy in dump\\nsz (once, a few minutes)" % os.path.basename(nsz_path))
    convert(nsz_path, out, log, split() if split else None)
    with open(stamp, "w", encoding="utf-8") as f:
        f.write((want_split if os.path.exists(out + ".split") else want) + "\n")
    return out


def main():
    if len(sys.argv) != 3:
        print(__doc__)
        return 1
    convert(sys.argv[1], sys.argv[2])
    print("written %s" % sys.argv[2])
    return 0


if __name__ == "__main__":
    sys.exit(main())
