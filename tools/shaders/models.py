"""What the game's shader libraries say of the models' pipelines: a .nufxlb names each effect's vertex and pixel program, the .nushdb files
hold the programs by those names.

A material names one effect. The game changes some of a material's options as it plays, which is another effect of the same library: so
every effect counts, not only those a material names. They are few: 3,682 different pairs.
"""
import struct


def _u64(data, at):
    return struct.unpack_from("<Q", data, at)[0]


def _text(data, at):
    to = _u64(data, at)
    if not to:
        return ""
    end = data.index(b"\0", at + to)
    return bytes(data[at + to:end]).decode("latin1")


def named(data):
    """[(name, where its bytes begin, where they end)] of one library; nothing for a file of another form."""
    if data[:4] != b"HBSS" or data[0x10:0x14] != b"RDHS" or struct.unpack_from("<HH", data, 0x14) != (1, 2):
        return []
    try:
        table, count = 0x18 + _u64(data, 0x18), _u64(data, 0x20)
        out = []
        for i in range(count):
            entry = table + i * 0x38
            start = entry + 0x10 + _u64(data, entry + 0x10)
            out.append((_text(data, entry), start, start + _u64(data, entry + 0x18)))
        return out
    except (struct.error, IndexError, ValueError):
        return []


def pairs(data):
    """{(vertex program's name, pixel program's name)} of one effect library."""
    if data[:4] != b"HBSS" or data[0x10:0x14] != b"XFUN":
        return set()
    try:
        entry = 0x60 if struct.unpack_from("<HH", data, 0x14)[1] else 0x50   # (a newer form lists each effect's inputs too)
        table, count = 0x18 + _u64(data, 0x18), _u64(data, 0x20)
        # (an entry: its name, its pass, then its programs' names, the vertex program's first and the pixel program's fifth)
        found = {(_text(data, at + 0x10), _text(data, at + 0x30)) for at in range(table, table + count * entry, entry)}
        return {pair for pair in found if all(pair)}
    except (struct.error, IndexError, ValueError):
        return set()
