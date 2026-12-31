#!/usr/bin/env python3
"""Runs made for the cases of our compiler (tools/occ_opt.c): each distinct way through it that the game's functions take is
looked for until a run that agrees with the interpreter has been over code made exactly that way.

Usage: occcover.py <dump folder> --work DIR [--modules main,sdk,...|scripts|all] [--minutes N] [--passes N] [--jobs 12] [--resume] [--at ADDR,...]
                   [--only ADDR,...|@FILE] [--known tested.npy]

A case is the set of the compiler's own branches that one guest instruction takes (tools/dev/occcases.py). In each pass, for
each case not tested yet, one of up to four places that have it is picked, runs start at its block or at one of the up to
five blocks before it (tools/dev/occsweep.py), and the compiler that counts then compiles the very code that was run, entries
and turned branches included: what counts is a case of the code that ran, not of the place in the game. Printed: the cases the game uses
and how many are tested, by kind, and every difference. <DIR>/cover.npz keeps the tested ones; <DIR>/untested.json has the rest."""
import ctypes
import glob
import json
import os
import sys
import time

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)
import cc
import occ_opt
import occcases
import occsweep
import recomp
from occtest import nro_base

arg = occsweep.arg
KINDS = occcases.KINDS
CASE = [("key", "u8"), ("pc", "u8"), ("used", "u4"), ("tested", "u4"), ("kind", "u4"), ("size", "u4"), ("some", "u8", 4), ("op", "u4"), ("word", "u4")]
RAN, TOOK, PASSED, ODD = 1, 2, 4, 8


class Count:
    """The counting compiler in place of the compiler."""
    def __init__(self, work):
        self.lib, self.real = occcases.build(work), occ_opt.dll
        self.lib.occ_case_clear.restype = self.lib.occ_case_known.restype = None
        self.lib.occ_case_known.argtypes = [ctypes.c_void_p, ctypes.c_uint64, ctypes.c_void_p]

    def __call__(self, m, funcs, marks, path, known=None):
        """The cases of these functions, with the marks of the runs of this very code. known: (the tested cases, sorted; a
        byte for each word of the module): only the other cases, and in each function's first byte how often it has one;
        self.pairs then has each (case, function) once."""
        lib = self.lib
        if known:
            lib.occ_case_known(known[0].ctypes.data, len(known[0]), known[1].ctypes.data)
        else:
            lib.occ_case_known(None, 0, None)

        class Counting:
            occ_scan = lib.occ_scan

            @staticmethod
            def occ_compile(s):
                return lib.occ_cases(s, marks.ctypes.data)
        lib.occ_case_clear()
        occ_opt.dll = lambda folder=None: Counting
        try:
            m.compile(funcs, path)
        finally:
            occ_opt.dll = self.real
        p = ctypes.POINTER(occcases.Case)()
        n = lib.occ_case_list(ctypes.byref(p))
        c = np.ctypeslib.as_array(ctypes.cast(p, ctypes.POINTER(ctypes.c_uint8)), (n * ctypes.sizeof(occcases.Case),)).view(CASE)
        p = ctypes.POINTER(ctypes.c_uint64)()
        self.lib.occ_case_pairs.restype = ctypes.c_uint64
        n = self.lib.occ_case_pairs(ctypes.byref(p))
        self.pairs = np.unique(np.ctypeslib.as_array(p, (n, 2)), axis=0) if n else np.zeros((0, 2), "u8")
        return c[c["key"] > 0].copy()


def told(cases, tested):
    """The totals, by kind: cases used, tested, and by use."""
    out = []
    for k, what in enumerate(KINDS):
        c = cases[cases["kind"] == k]
        if len(c):
            ok = np.isin(c["key"], tested)
            keys = np.unique(c["key"])
            out.append(f"{what} {int(np.isin(keys, tested).sum()):,} of {len(keys):,} ({100 * np.isin(keys, tested).mean():.2f} %, by use {100 * c['used'][ok].sum() / c['used'].sum():.3f})")
    return "; ".join(out)


def aim(s, c, tested, rng, r, near):
    """(functions to run, entries, branches turned) for the cases of module s not tested yet. The first passes start at the
    functions' own starts only. Then: an entry has everything in the context, so the code of its own block is seldom the
    game's; the one to look at is some blocks further on, and with few entries near it. near: (cases no run has been near)
    also a few instructions before it, inside its block: what is behind a memory access that never works is not reached else."""
    c = c[~np.isin(c["key"], tested)]
    if not len(c):
        return None
    some = c["some"][np.arange(len(c)), rng.integers(0, 4, len(c))]
    some = np.where(some == 0, c["some"][:, 0], some)
    at = ((some - s.base) // 4).astype("i8")
    starts = r < 3 and not near
    if not starts:
        at = at[rng.random(len(at)) < ((0.3, 0.6, 1) if near else (0.15, 0.4, 0.7))[r % 3]] if len(at) > 9 else at
    b = s.block[at]
    level = rng.choice([0, 1, 2, 3, 4, 5], len(at), p=[0.06, 0.3, 0.24, 0.18, 0.12, 0.1])
    for k in range(5):   # (back along any of the ways to it)
        go = level > k
        n = s.before_n[b]
        q = s.before[s.before_at[b] + (rng.random(len(b)) * np.maximum(n, 1)).astype("i8")]
        b = np.where(go & (n > 0), q, b)
    enter = s.leader[b]
    if near:
        close = np.maximum(at - rng.choice([1, 2, 4, 7, 12, 20, 35], len(at)), s.leader[s.block[at]])
        enter = np.where(rng.random(len(at)) < 0.5, close, enter)
    enter = np.unique(enter)
    enter = enter[:0] if starts else enter[s.inside[enter] & ~s.is_start[enter]]
    todo = np.zeros(len(s.funcs), bool)
    todo[s.func[at]] = True
    todo &= s.is_done
    w = s.words
    turned = s.cond & (rng.random(len(w)) < (0.0, 0.3, 0.12, 0.45)[r % 4])
    turned[at[rng.random(len(at)) < 0.6]] = False
    return todo, enter, turned


def ready(s):
    """The blocks before each block, and what is where."""
    w, n = s.words, len(s.leader)
    s.cond = s.inside & (((w & 0x7E000000) == 0x34000000) | ((w & 0x7E000000) == 0x36000000) | (((w & 0xFF000010) == 0x54000000) & ((w & 15) < 14)))
    s.is_start = np.zeros(len(w), bool)
    s.is_start[[a // 4 for a, _z in s.funcs]] = True
    s.is_done = np.isin(np.array([a for a, _z in s.funcs]), np.array(s.done))
    last = np.append(s.leader[1:], len(w)) - 1   # (the block before, unless it ends in a jump or a return)
    end = ((w & 0xFC000000) == 0x14000000) | ((w & 0xFFFFFC1F) == 0xD65F0000) | ((w & 0xFFFFFC1F) == 0xD61F0000)
    flows = np.nonzero(~end[last[:-1]] & (s.func[last[:-1]] == s.func[s.leader[1:]]))[0]
    to, by = np.concatenate([s.block[s.arcs[1]], flows + 1]), np.concatenate([s.block[s.arcs[0]], flows])
    o = np.argsort(to, kind="stable")
    s.before, s.before_n = np.append(by[o], 0), np.bincount(to, minlength=n)
    s.before_at = np.concatenate([[0], np.cumsum(s.before_n)[:-1]])


def main():
    dump, work, jobs = sys.argv[1], arg("--work"), int(arg("--jobs", "12"))
    minutes, passes, states, seed = float(arg("--minutes", "1e9")), int(arg("--passes", "1000")), int(arg("--states", "40")), int(arg("--seed", "11"))
    at = np.array([int(a, 16) for a in arg("--at", "").split(",") if a], "u8")   # (only the cases of these instructions)
    if arg("--source"):
        occ_opt.SOURCE = arg("--source")
    paths = [os.path.join(dump, "exefs", n) for n in ("main", "subsdk0", "sdk")] + sorted(glob.glob(os.path.join(dump, "nro", "*.nro")))
    want = set(arg("--modules", "all").split(","))
    paths = [p for p in paths if "all" in want or os.path.basename(p).removesuffix(".nro") in want or ("scripts" in want and "lua2cpp_" in p)]
    os.makedirs(os.path.join(work, "lib"), exist_ok=True)
    lib = {"dir": os.path.join(work, "lib"), "n": 0, "objects": [], "harness": os.path.join(work, "occsweep.obj")}
    cc.compile_one(os.path.join(HERE, "occsweep.c"), lib["harness"])
    known = np.load(arg("--known")).astype("u8") if arg("--known") else None   # (tested already: not looked for)
    count, seen, mods, t0 = Count(work), set(), [], time.time()
    for p in paths:
        name = os.path.basename(p).removesuffix(".nro")
        s = occsweep.Sweep(p, os.path.join(dump, "modules", name + ".reloc.bin"), recomp.MODULES.get(name) or nro_base(p), work, seen, jobs)
        if not s.funcs:
            continue
        s.prepare(lib)
        s.module.enter = b""
        ready(s)
        s.filled = s.globals()
        s.cases = count(s.module, s.funcs, np.zeros(len(s.words), "u1"), os.path.join(s.work, "cases.obj"), known is not None and (known, np.zeros(len(s.words) + 1, "u1")))
        if len(at):
            s.cases = s.cases[np.isin(s.cases["some"], at).any(1)]
        s.at = {}
        s.kept, s.diffs, s.runs = [], {}, np.zeros(6, "i8")
        mods.append(s)
        print(f"{name}: {len(s.done):,} functions, {len(s.cases):,} cases; {time.time() - t0:.0f} s", flush=True)
    every = np.concatenate([s.cases for s in mods])
    path, first = os.path.join(work, "cover.npz"), 0
    tested = np.zeros(0, "u8")
    if "--resume" in sys.argv and os.path.exists(path):
        old = np.load(path)
        tested, first = old["tested"], int(old["passes"])
    for r in range(first, first + passes):
        if time.time() - occsweep.START > 60 * minutes:
            break
        ran, once, twice = 0, np.zeros(0, "u8"), np.zeros(0, "u8")   # (cases looked for in this pass, in one module and in two)
        for k, s in enumerate(mods):
            if time.time() - occsweep.START > 60 * minutes:
                break
            rng = np.random.default_rng((seed, r, k))
            c = s.cases[~np.isin(s.cases["key"], twice)]
            twice = np.union1d(twice, np.intersect1d(once, c["key"]))
            once = np.union1d(once, c["key"])
            what = aim(s, c, tested, rng, r, known is not None)
            if what is None or not what[0].any():
                continue
            todo, enter, turned = what
            s.on = r % 5 < 3
            exe, code = s.build(lib, s.turn(turned, s.on), todo, enter)
            image = s.filled if r % 4 else s.image
            os.environ.pop("OCCSWEEP_POINTERS", None) if r % 3 else os.environ.__setitem__("OCCSWEEP_POINTERS", "1")
            fresh, ended = s.go(exe, code, image, todo, enter, turned, states, seed * 1000 + r, r, s.diffs, s.kept, s.runs)
            ran += int(todo.sum())
            for a in at.tolist():
                i = (a - s.base) // 4
                if 0 <= i < len(fresh) and s.func[i] >= 0:
                    s.at[a] = s.at.get(a, 0) | int(fresh[i] | fresh[i] >> 4) & 15
            some = [f for f, t in zip(s.funcs, todo) if t]
            c = count(s.module, some, (fresh | fresh >> 4) & 15, os.path.join(s.work, "cases.obj"))
            tested = np.union1d(tested, c["key"][c["tested"] > 0])
        np.savez(path, tested=tested, passes=r + 1)
        print(f"pass {r}: {ran:,} functions; {told(every, tested)}; {sum(len(s.diffs) for s in mods)} functions differ; {time.time() - t0:.0f} s", flush=True)
        if np.isin(every["key"], tested).all():
            break
    bad = 0
    for s in mods:
        for a, line in sorted(s.diffs.items())[:20]:
            print("   " + line[:420], flush=True)
        s.replay(lib, s.kept)
        bad += len(s.diffs)
        for a, m in s.at.items():
            print(f"   {a:x}: " + (", ".join(t for b, t in ((RAN, "run"), (TOOK, "jumped"), (PASSED, "went on"), (ODD, "a NaN result")) if m & b) or "never run"))
    holes = sum(len(s.holes) for s in mods)
    left = every[~np.isin(every["key"], tested)]
    with open(os.path.join(work, "untested.json"), "w") as f:
        json.dump([{"key": hex(int(c["key"])), "kind": KINDS[c["kind"]], "used": int(c["used"]), "at": [hex(int(x)) for x in c["some"] if x]} for c in left], f, indent=0)
    runs = sum(s.runs for s in mods)
    print(f"TOTAL {runs[0]:,} runs: agreed to the end {runs[1]:,}, to the same bad access {runs[2]:,}, no verdict {runs[3]:,}, differ {runs[4]:,}; {bad} functions DIFFERENT; "
          f"{len(np.unique(left['key'])):,} cases untested; {time.time() - t0:.0f} s" + (f"; NOT TESTED: {holes} ranges (above)" if holes else ""))
    return 1 if bad or holes else 0


if __name__ == "__main__":
    sys.exit(main())
