"""Whether each function that catches the game's exceptions still has its own table after the link (tools/mac/build_mac.py).

A C++ exception of the game (one is thrown when a move is cut short) lands where its function's table in __gcc_except_tab says, and the
linker writes which table is whose into __unwind_info. Xcode 16.4's and 26's linkers gave all the functions of an object the first
one's (occ_macho.h says why): the program linked and started, and would have stopped in the middle of a match.

Read here: that list in the linked file, and how many of the functions in our own compiler's objects have a table. Each must be there,
and no table twice. The formats: Apple's mach-o/loader.h and mach-o/compact_unwind_encoding.h."""
import array
import mmap
import struct

HAS_TABLE = 0x40000000   # (UNWIND_HAS_LSDA)


def section(m, wanted):
    """(its place in the file, its size) of an arm64 Mach-O file's section, or None."""
    if len(m) < 32 or struct.unpack_from("<2I", m) != (0xFEEDFACF, 0x100000C):
        raise ValueError("not an arm64 Mach-O file")
    at = 32
    for _ in range(struct.unpack_from("<I", m, 16)[0]):
        cmd, length = struct.unpack_from("<2I", m, at)
        if cmd == 0x19:   # (LC_SEGMENT_64)
            for s in range(at + 72, at + 72 + 80 * struct.unpack_from("<I", m, at + 64)[0], 80):
                if m[s:s + 16].rstrip(b"\0") == wanted:
                    size, place = struct.unpack_from("<QI", m, s + 40)
                    return place, size
        at += length
    return None


def words(m, place, size):
    a = array.array("I")
    a.frombytes(m[place:place + size])
    return a


def opened(path, what):
    with open(path, "rb") as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
        return what(m)


def linked(path):
    """Where the table of each function that has one is, in the functions' order, in a linked program or library."""
    def read(m):
        at = section(m, b"__unwind_info")
        if not at:
            return array.array("I")
        version, _, _, _, _, index, count = struct.unpack_from("<7I", m, at[0])
        if version != 1:
            raise ValueError(f"__unwind_info of version {version}")
        first, last = (struct.unpack_from("<I", m, at[0] + index + 12 * i + 8)[0] for i in (0, max(count, 1) - 1))
        return words(m, at[0] + first, last - first)[1::2]
    return opened(path, read)


def wanted(path):
    """How many functions of an object have a table."""
    def read(m):
        at = section(m, b"__compact_unwind")
        return sum(1 for how in words(m, *at)[3::8] if how & HAS_TABLE) if at else 0
    return opened(path, read)


def mixed_up(program, objects):
    """What is wrong with the tables of the linked program (or library) our compiler's objects are in; None: nothing."""
    want, tables = sum(map(wanted, objects)), linked(program)
    apart = len(set(tables))
    if len(tables) < want:
        return f"{want - len(tables):,} of {want:,} functions have lost their table"
    if apart < len(tables):
        return f"{len(tables):,} functions have a table, and only {apart:,} of the tables are separate"
    return None
