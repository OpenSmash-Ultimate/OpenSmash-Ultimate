#!/usr/bin/env python3
"""The bit masks of the complete save (OpenSmash.Core/CompleteSave.cs), read from YOUR game data (13.0.5's data.arc,
through dump/modules/romfs.cfg). Nothing of the game is kept: only the masks it prints.

Usage:
  complete_save_masks.py [--romfs-cfg <romfs.cfg>] [--check]

Prints, as hex (bit n = save_no n, little endian), the masks CompleteSave.cs holds:
  BGM        ui_bgm_db rows with save_no >= 0 and not DLC (is_dlc 0)          save +0x1d0 (owned), +0x5b45dc (known)
  HATS       ui_mii_hat_db rows not added by a paid update (is_patch 0)        save +0x20
  BODIES     ui_mii_body_db rows not added by a paid update (is_patch 0)       save +0x54
  MOVIES     ui_movie_db rows not DLC                                          save +0x30c
  HELP       the "how to play" pages a mode shows the first time               save +0x310
  CHALLENGES the count of the Challenges board's rows ("clear_getter_*")       save +0x555bb8, 3 bits each
--check: compares them with CompleteSave.cs's and fails when they differ.

The method is SSBU Arena's (tools/save/complete_save_masks.py there, made 2026-11-10 from 13.0.4's data.arc); this
copy reads 13.0.5's archive with tools/arc.py.
"""
import argparse
import os
import re
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from arc import Arc, hash40 as h40  # noqa: E402

M40 = (1 << 40) - 1
DB = "ui/param/database/"
# the Challenges board's list and the how-to-play pages (SSBU Arena's script knew them only by their names' hash40,
# 0x1676e4c0c4 and 0x13498650ff: these are those names)
CHALLENGE_DB, HELP_DB = "ui_clear_getter_db.prc", "ui_howtoplay_db.prc"
CORE = os.path.join(HERE, "..", "OpenSmash.Core", "CompleteSave.cs")


def parse(d):
    hs, rs = struct.unpack_from("<II", d, 8)
    hashes = [struct.unpack_from("<Q", d, 16 + i * 8)[0] & M40 for i in range(hs // 8)]
    base, pb = 16 + hs, 16 + hs + rs
    fmt = {1: "<B", 2: "<b", 3: "<B", 4: "<h", 5: "<H", 6: "<i", 7: "<I", 8: "<f"}

    def walk(p):
        t = d[pb + p]
        if t == 12:
            n, ref = struct.unpack_from("<II", d, pb + p + 1)
            return {hashes[h]: walk(p + off) for h, off in (struct.unpack_from("<II", d, base + ref + i * 8) for i in range(n))}
        if t == 11:
            n = struct.unpack_from("<I", d, pb + p + 1)[0]
            return [walk(p + struct.unpack_from("<I", d, pb + p + 5 + i * 4)[0]) for i in range(n)]
        if t == 10:
            o = struct.unpack_from("<I", d, pb + p + 1)[0]
            return d[base + o:d.index(b"\0", base + o)].decode("utf-8", "replace")
        if t == 9:
            return hashes[struct.unpack_from("<I", d, pb + p + 1)[0]]
        return struct.unpack_from(fmt[t], d, pb + p + 1)[0]
    return walk(0)


def rows(arc, name):
    d = arc.get(DB + name)
    if d is None:
        raise SystemExit(f"{name}: not in this data.arc")
    return [r for r in parse(d)[h40("db_root")] if r[h40("save_no")] >= 0]


def mask(rs, keep):
    n = max(r[h40("save_no")] for r in rs) + 1
    b = bytearray((n + 7) // 8)
    for r in rs:
        if keep(r):
            s = r[h40("save_no")]
            b[s >> 3] |= 1 << (s & 7)
    return bytes(b)


def masks(arc):
    return {
        "BGM": mask(rows(arc, "ui_bgm_db.prc"), lambda r: not r.get(h40("is_dlc"))),
        "HATS": mask(rows(arc, "ui_mii_hat_db.prc"), lambda r: not r.get(h40("is_patch"))),
        "BODIES": mask(rows(arc, "ui_mii_body_db.prc"), lambda r: not r.get(h40("is_patch"))),
        "MOVIES": mask(rows(arc, "ui_movie_db.prc"), lambda r: not r.get(h40("is_dlc"))),
        "HELP": mask(rows(arc, HELP_DB), lambda r: True),
    }, len(rows(arc, CHALLENGE_DB))


def core_masks():
    """The masks and the challenge count CompleteSave.cs holds (its const strings)."""
    src = open(CORE, encoding="utf-8").read()
    out = {}
    for key, name in (("BGM", "BgmMask"), ("HATS", "HatsMask"), ("BODIES", "BodiesMask"), ("MOVIES", "MoviesMask"), ("HELP", "HelpMask")):
        m = re.search(name + r'\s*=\s*((?:"[0-9a-f]*"\s*\+?\s*)+)', src)
        out[key] = bytes.fromhex("".join(re.findall(r'"([0-9a-f]*)"', m.group(1))))
    count = int(re.search(r"ChallengeCount\s*=\s*(\d+)", src).group(1))
    return out, count


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--romfs-cfg", default=os.path.join(HERE, "..", "dump", "modules", "romfs.cfg"))
    ap.add_argument("--check", action="store_true", help="compare with OpenSmash.Core/CompleteSave.cs")
    a = ap.parse_args()
    arc = Arc(a.romfs_cfg)
    got, challenges = masks(arc)
    for k, v in got.items():
        print("%-8s %3d bits of %4d: %s" % (k, sum(bin(x).count("1") for x in v), len(v) * 8, v.hex()))
    print("CHALLENGES %d" % challenges)
    if a.check:
        want, count = core_masks()
        # (CompleteSave.cs keeps a mask without its trailing zero bytes: the DLC rows at the end of a list)
        bad = [k for k in got if got[k].rstrip(b"\0") != want[k].rstrip(b"\0")] + (["CHALLENGES"] if count != challenges else [])
        if bad:
            raise SystemExit("differs from CompleteSave.cs: " + ", ".join(bad))
        print("CompleteSave.cs matches this game data")


if __name__ == "__main__":
    main()
