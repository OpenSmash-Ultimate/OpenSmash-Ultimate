"""tools/update.py's hash_blocks on a Mac and on Linux: the same digests at half the processor's time, and on a Mac none of the 17 GB it reads left in
the system's cache of the disk. The check runs beside the build (tools/build_game.py DataCheck), whose processors and whose files in that
cache it took. What is read goes straight into one buffer, is decrypted there and hashed from there."""
import bisect
import ctypes
import fcntl
import hashlib
import mmap
import os
import sys

import aes_ctr
from nca import LAYER_ZERO, RomfsImage

ROOM, PAGE = 4 << 20, 1 << 14
F_NOCACHE = 48   # (sys/fcntl.h)


class Source:
    """One of the image's files (nca.open_source's), read into the buffer, its encrypted regions decrypted there."""

    def __init__(self, f):
        self.f, self.fd, self.regions = f, getattr(f, "f", f).fileno(), getattr(f, "regions", None)
        if sys.platform == "darwin":
            try:
                fcntl.fcntl(self.fd, F_NOCACHE, 1)
            except OSError:
                pass

    def read(self, buf, at, off, size):
        """The bytes [off, off + size) of the file into buf, a view at address `at`; the view of them (shorter at the file's end)."""
        first = off & ~(PAGE - 1)   # (whole pages, for the disk to write into the buffer itself)
        want, got = off + size - first, 0
        while got < want:
            n = os.preadv(self.fd, [buf[got:(want + PAGE - 1) & ~(PAGE - 1)]], first + got)
            if not n:
                break
            got += n
        end = min(off + size, first + got)
        for start, stop, nca, key, counter in self.regions.over(off, end) if self.regions else ():
            lo, hi = max(off, start), min(end, stop)
            if lo >= hi:
                continue
            a = lo - (lo - nca) % 16
            iv = counter + ((a - nca) >> 4).to_bytes(8, "big")
            if a < max(first, start) or not aes_ctr.crypt_here(key, iv, at + a - first, hi - a):
                pad = lo - a   # (a region that begins inside a block of 16, a counter that wraps)
                buf[lo - first:hi - first] = memoryview(aes_ctr.crypt(key, iv, bytes(pad) + bytes(buf[lo - first:hi - first])))[pad:]
        return buf[off - first:max(end, off) - first]


def hash_blocks(cfg, block, first, count):
    img = RomfsImage(cfg)
    if img.entries is None:
        at, entries, sources = [0], [(0, 0, img.base)], [Source(img.f)]
        size = os.path.getsize(img.paths[0]) - img.base
    else:
        at, entries, sources, size = img.at, img.entries, [Source(f) for f in img.sources], img.size
    room = max(1, ROOM // block) * block
    memory, whole = mmap.mmap(-1, room + 2 * PAGE), bytearray(room)
    view, joined = memoryview(memory), memoryview(whole)
    base, out, sha256 = ctypes.addressof(ctypes.c_char.from_buffer(memory)), bytearray(), hashlib.sha256
    try:
        for begin in range(first * block, (first + count) * block, room):
            n, done, part = min(room, (first + count) * block - begin), 0, None
            k = bisect.bisect_right(at, begin) - 1
            while done < n and 0 <= k < len(entries):
                here, src, soff = entries[k]
                m = min(n, (at[k + 1] if k + 1 < len(entries) else size) - begin) - done
                if m <= 0:
                    break
                if src == LAYER_ZERO:
                    joined[done:done + m] = bytes(m)
                    got = m
                else:
                    try:
                        part = sources[src].read(view, base, soff + (begin + done - here), m)
                    except OSError as e:
                        raise OSError(e.errno, e.strerror, img.paths[src]) from e
                    got = len(part)
                    if m == n:
                        break   # (all of it one piece: hashed where it is)
                    joined[done:done + got] = part
                part = None
                done += got
                if got < m:
                    break   # (a file cut short: what is not there counts as zeros, and matches nothing)
                k += 1
            if part is None or len(part) < n:
                if part is not None:
                    joined[:len(part)] = part
                    done = len(part)
                joined[done:n] = bytes(n - done)
                part = joined
            for a in range(0, n, block):
                out += sha256(part[a:a + block]).digest()
    finally:
        img.close()
    return bytes(out)
