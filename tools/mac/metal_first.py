#!/usr/bin/env python3
"""media/metal_first.txt: which of the shipped pipelines macOS makes before the first frame, and which before any match; and
media/metal_pipelines.more: the pipelines it draws with that media/vulkan_pipelines.warm has not.

  python3 tools/mac/metal_first.py <file> [<file> ...]

Each file is what one run wrote with SSBU_WARM_USED=<file> (runtime/macos/gpu_metal_warm.h): a match with other fighters on another
stage each time. <file>.own beside it: that run's metal_pipelines.warm (in its shader cache, removed before the run). "menus": what
the way from the title to a match drew with in any run; "match": what a match drew with in MATCH_SHARE of the runs or more, the
most often used first; "more": in two runs or more, waited for only while there is time. Pipelines' states, their checksums and
programs' hashes: no game data.
"""
import os
import struct
import sys
import zlib
from collections import Counter

MATCH_SHARE = 0.25
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
MORE = os.path.join(ROOT, "media", "metal_pipelines.more")
HEAD = struct.Struct("<8s2I")   # (OwnHead; a WarmRec: kind, checksum, two programs' keys of 24 bytes, two pointers, the state)


def read_own(path):
    """{checksum: record}, the checksum put into the record: of all but itself and the pointers."""
    with open(path, "rb") as f:
        data = f.read()
    if data[:7] != b"OSMTLPW":
        raise SystemExit(f"{path}: not a list of pipelines")
    size, out = HEAD.unpack_from(data)[1], {}
    for at in range(HEAD.size, len(data) - size + 1, size):
        r = data[at:at + size]
        if not struct.unpack_from("<Q", r, 16)[0] and not struct.unpack_from("<Q", r, 40)[0]:   # (jump tables: the key depends on a draw)
            x = zlib.crc32(r[8:56] + r[72:])
            out[f"{x:x}"] = r[:4] + struct.pack("<I", x) + r[8:56] + b"\0" * 16 + r[72:]
    return data[:HEAD.size], out


def listed_pairs():
    """The programs (two keys) of vulkan_pipelines.warm's records: the renderer lists as its own what the game asked for before it was made ahead too."""
    with open(os.path.join(ROOT, "media", "vulkan_pipelines.warm"), "rb") as f:
        data = f.read()
    size = struct.unpack_from("<I", data, 8)[0]
    return {data[at + 8:at + 56] for at in range(32, len(data) - size + 1, size)}


def main(files):
    known = listed_pairs()
    menus, match, runs, head, more = Counter(), Counter(), 0, b"", {}
    if os.path.exists(MORE):
        head, more = read_own(MORE)
    for name in files:
        with open(name, encoding="ascii") as f:
            rows = [line.split() for line in f]
        if not any(r[0] == "2" for r in rows):
            print(f"{name}: no match in it, left out")
            continue
        runs += 1
        drawn = {x: phase for phase, x in rows}
        if os.path.exists(name + ".own"):
            head, own = read_own(name + ".own")
            own = {x: r for x, r in own.items() if r[8:56] not in known}
            more.update(own)
            for x in own:
                drawn.setdefault(x, "2")
        for x, phase in drawn.items():
            (menus if phase == "1" else match)[x] += 1
    order = [(x, n) for x, n in match.most_common() if n >= 2 and x not in menus]
    often = [x for x, n in order if n >= MATCH_SHARE * runs]
    rest = [x for x, n in order if n < MATCH_SHARE * runs]
    out = ["# What macOS makes first of vulkan_pipelines.warm and metal_pipelines.more (runtime/macos/gpu_metal_warm.h), by checksum. Written by tools/mac/metal_first.py"]
    for kind, sums in (("menus", [x for x, _ in menus.most_common()]), ("match", often), ("more", rest)):
        out += [kind + " " + " ".join(sums[i:i + 16]) for i in range(0, len(sums), 16)]
    with open(os.path.join(ROOT, "media", "metal_first.txt"), "w", encoding="ascii", newline="\n") as f:
        f.write("\n".join(out) + "\n")
    if more:
        with open(MORE, "wb") as f:
            f.write(head + b"".join(more[x] for x in sorted(more)))
    print(f"{runs} runs: {len(menus)} for the menus; {len(match)} seen in a match, {len(often)} of them in {MATCH_SHARE:.0%} of the runs or more, "
          f"{len(rest)} in fewer, two at least; {len(more)} the shipped list has not, {sum(x in more for x in often + rest)} of them in two runs")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit(__doc__)
    main(sys.argv[1:])
