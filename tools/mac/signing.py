"""The app signed without a second copy of its program (tools/mac/build_mac.py).

codesign writes a signed program as a new file beside the old one: with the game's, a gigabyte, that copy was the most disk a whole
setup ever took, and it took two seconds. Here codesign signs the app with a program of a few KB in the game's place, which gives all
a signature says of an app (its identifier, Info.plist, the seal of its resources), and that signature is written at the end of the
game's own file with the SHA-256 of each of its pages, in the room of the one Apple's linker leaves there. What comes out is what
codesign makes, and `codesign --verify --strict --deep` is what the tests ask.

The format (Apple's cs_blobs.h, big-endian): a list of blobs, the first of them the code directory: 88 bytes, the identifier, the
special slots' hashes and then the pages'."""
import hashlib
import mmap
import os
import struct
import subprocess
from concurrent.futures import ThreadPoolExecutor

LC_SEGMENT_64, LC_CODE_SIGNATURE = 0x19, 0x1D
SUPERBLOB, DIRECTORY = 0xFADE0CC0, 0xFADE0C02
VERSION, SHA256 = 0x20400, 2


class NotThis(Exception):
    """A file or a signature of another form than the one known here: codesign does it all."""


def commands(f):
    """{"__TEXT" / "__LINKEDIT" / "signature": (where its load command is, (file offset, size))} of an arm64 program."""
    f.seek(0)
    magic, cpu, _sub, kind, count, size = struct.unpack("<6I", f.read(24))
    if (magic, cpu, kind) != (0xFEEDFACF, 0x100000C, 2):
        raise NotThis("not an arm64 program")
    f.seek(32)
    text, at, out = f.read(size), 0, {}
    for _ in range(count):
        cmd, length = struct.unpack_from("<II", text, at)
        if cmd == LC_CODE_SIGNATURE:
            out["signature"] = 32 + at, struct.unpack_from("<II", text, at + 8)
        elif cmd == LC_SEGMENT_64:
            name = text[at + 8:at + 24].rstrip(b"\0").decode()
            if name in ("__TEXT", "__LINKEDIT"):
                out[name] = 32 + at, struct.unpack_from("<QQ", text, at + 40)
        at += length
    if len(out) != 3:
        raise NotThis("no signature")
    return out


def blobs(path):
    """[(slot, blob)] of a program's signature, its code directory first."""
    with open(path, "rb") as f:
        at, size = commands(f)["signature"][1]
        f.seek(at)
        data = f.read(size)
    magic, _length, count = struct.unpack_from(">III", data)
    out = []
    for i in range(count):
        slot, off = struct.unpack_from(">II", data, 12 + 8 * i)
        out.append((slot, data[off:off + struct.unpack_from(">I", data, off + 4)[0]]))
    if magic != SUPERBLOB or not out or out[0][0] or any(struct.unpack_from(">I", b)[0] == DIRECTORY for _s, b in out[1:]):
        raise NotThis("a signature of another form")
    return out


def page_hashes(f, size, page, workers=4):
    """The SHA-256 of each page of the file's first size bytes, one after the other."""
    with mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m, memoryview(m) as view:
        def some(first):
            return b"".join(hashlib.sha256(view[a:min(a + page, size)]).digest() for a in range(first, min(first + 1024 * page, size), page))
        with ThreadPoolExecutor(workers) as pool:
            return b"".join(pool.map(some, range(0, size, 1024 * page)))


def graft(program, signed):
    """program, as Apple's linker left it, signed in place as `signed` (a small program codesign signed) is."""
    (_slot, directory), *others = blobs(signed)
    _m, _l, version, _flags, hashes, _ident, special, _n, _limit, hash_size, hash_type, _platform, page = struct.unpack_from(">9I4B", directory)
    if version != VERSION or (hash_size, hash_type) != (32, SHA256) or not 12 <= page <= 16 or hashes < 88 + 32 * special:
        raise NotThis("a code directory of another form")
    with open(program, "r+b") as f:
        at = commands(f)
        (where, (limit, _old)), (edit, (start, _size)), (_t, (_o, text)) = at["signature"], at["__LINKEDIT"], at["__TEXT"]
        pages = (limit + (1 << page) - 1) >> page
        length = hashes + 32 * pages
        if limit >= 1 << 32 or limit % 16:
            raise NotThis("too long a program")
        head = bytearray(directory[:hashes])
        struct.pack_into(">I", head, 4, length)
        struct.pack_into(">II", head, 28, pages, limit)
        struct.pack_into(">Q", head, 72, text)   # (execSegLimit)
        slots = [(0, length), *((slot, len(b)) for slot, b in others)]
        whole = 12 + 8 * len(slots) + sum(n for _s, n in slots)
        room = whole + 15 & ~15
        f.seek(where + 12)
        f.write(struct.pack("<I", room))
        f.seek(edit + 32)
        f.write(struct.pack("<QQQ", limit + room - start + 16383 & ~16383, start, limit + room - start))   # (vmsize, offset, size)
        f.truncate(limit)
        f.truncate(limit + room)
        f.flush()   # (the load commands are in the first page)
        table, off = struct.pack(">III", SUPERBLOB, whole, len(slots)), 12 + 8 * len(slots)
        for slot, n in slots:
            table += struct.pack(">II", slot, off)
            off += n
        body = page_hashes(f, limit, 1 << page)
        f.seek(limit)
        f.write(table + bytes(head) + body + b"".join(b for _s, b in others))


def sign_app(app, program, codesign, clang, target, aside):
    """The app signed (ad hoc), its program (in it already) by graft; aside: a name on the same disk for the program meanwhile.
    None, or why it was not: the app is then as it was, unsigned, for codesign to do whole."""
    stub, why = aside + ".stub", None
    try:
        r = subprocess.run([clang, *target, "-x", "c", "-", "-o", stub], input="int main(void) { return 0; }\n", capture_output=True, text=True)
        if r.returncode:
            return r.stderr
        os.replace(program, aside)
        try:
            os.replace(stub, program)
            r = subprocess.run([codesign, "--force", "--deep", "--sign", "-", app], capture_output=True, text=True)
            if r.returncode:
                why = r.stdout + r.stderr
            else:
                graft(aside, program)
        finally:
            os.replace(aside, program)
        if not why:   # (0.4 s for the whole of it, and a signature that is not right is an app that does not start)
            r = subprocess.run([codesign, "--verify", "--strict", app], capture_output=True, text=True)
            why = (r.stdout + r.stderr or "not valid") if r.returncode else None
    except (OSError, NotThis, struct.error, ValueError) as e:
        why = f"{type(e).__name__}: {e}"
    finally:
        if os.path.exists(stub):
            os.remove(stub)
    return why
