#!/usr/bin/env python3
"""The ways through our compiler (occcases.py) that a sweep's agreeing runs went over, counted on the very code that ran: each
round's, with its entries and turned branches (occsweep.py --keep-rounds), as occcover.py counts its own.

Usage: occways.py <dump folder> --work DIR --modules NAME --only @LIST --cache DIR --out FILE.npz --values [--sysv 1]

DIR, LIST: the sweep's. FILE: end, the ways seen in a run that agreed to the function's end, all registers compared; any, those
and the ways seen in a run up to a bad access both made (only the address, the calls and the memory are compared there); digest,
the compiler's; rounds. occuntested.py counts the game's own code against the marks of all rounds together instead: a block behind an
entry is not made as it is without one, and a way that is only in the game's code was then taken as seen."""
import glob
import os
import sys
import time

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)
import occ_opt
import occcases
import occcover
import occsweep
import cc
import recomp
from occtest import nro_base

arg = occsweep.arg


def main():
    dump, name, work, cache, t0 = sys.argv[1], arg("--modules"), arg("--work"), arg("--cache"), time.time()
    path = next(p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p))
    os.makedirs(cache, exist_ok=True)
    s = occsweep.Sweep(path, None, recomp.MODULES.get(name) or nro_base(path), cache, set(), 1)
    rounds = sorted(glob.glob(os.path.join(work, name, "round*.npz")), key=lambda p: int(os.path.basename(p)[5:-4]))
    if [int(os.path.basename(p)[5:-4]) for p in rounds] != list(range(len(rounds))) or not rounds:
        raise SystemExit(f"{name}: a round is missing")
    count, sets, obj = occcover.Count(cache), {"end": [], "any": []}, os.path.join(s.work, "cases.obj")
    for p in rounds:
        z = np.load(p)
        fresh, turned = np.zeros(len(s.words), "u1"), np.zeros(len(s.words), bool)
        fresh[z["at"]], turned[z["turned"]] = z["mark"], True
        code = s.turn(turned)
        s.module.enter = (z["enter"].astype("<u4") * 4).astype("<u4").tobytes()
        occsweep.ctypes.memmove(s.module.img, code.tobytes(), len(s.img))
        for what, marks in (("end", fresh & 15), ("any", (fresh | fresh >> 4) & 15)):
            c = count(s.module, s.funcs, marks, obj)
            sets[what].append(np.unique(c["key"][c["tested"] > 0]))
    sets = {k: np.unique(np.concatenate(v)).astype("u8") for k, v in sets.items()}
    np.savez(arg("--out"), **sets, digest=occ_opt.digest(), rule=occcases.rule(), rounds=len(rounds), values="--values" in sys.argv, sysv=occsweep.SYSV, isa=cc.ISA)
    print(f"{name}: {len(rounds)} rounds, {len(s.funcs):,} functions: {len(sets['end']):,} ways seen in runs to the end, {len(sets['any']):,} with those up to a bad access; {time.time() - t0:.0f} s")
    return 0


if __name__ == "__main__":
    sys.exit(main())
