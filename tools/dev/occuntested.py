#!/usr/bin/env python3
"""The functions with a way through our compiler (tools/occ_opt.c) that no test has been over: tools/coverage/13.0.5_untested.txt,
which tools/occ_build.py leaves to clang.

Usage: occuntested.py <dump folder> --work DIR[!FILE][,DIR] --cache DIR [--cover FILE[,FILE]] [--out FILE] [--jobs 2] [--values] [--sysv 1]
       occuntested.py <dump folder> --ways FILE[,FILE] --cache DIR [--cover ...] [--out FILE] [--jobs 2] [--values] [--sysv 1]

A case is the set of the compiler's branches one guest instruction takes (occcases.py). It is tested when a run that agreed
went over code made that way (occcover.py: --cover its cover.npz), or when a run of the sweep that agreed went over an
instruction of the game that has it (--work: occsweep.py's folders, state.npz; !FILE: but for these functions, by address:
their code was not the build's in those runs, occsame.py --out). Then every function of every swept module is
compiled once more, copies too, and one with any other case goes on the list. The list names the module's file and the
compiler's source by their SHA-256: with another of either, occ_build takes nothing of the module.

--ways, the stricter count: only occways.py's files (FILE may have a *), the ways on the very code that ran, in runs to the
function's end; every module of the dump gets its line, swept or not.

A way is not only the branches: also which operation it is, where the compiler takes that from a table (occcases.c form).

The two systems' code differs in the registers a call uses and keeps and in the frame, which are ways of the function as a whole
or are looked after by the compiler's own check. So a way of an instruction seen in either system's sweep is seen, but for the
instructions whose code has to do with the system: a call's registers, the flags' and the monitor's places in the frame, registers
asked for by name (occcases.c asked). Those are ways of each system's own.

Two instruction sets (tools/isa.py): the compiler decodes otherwise for x86-64-v2 only the vector fmla and fmls (occ_opt.c, isa ==
2), which are the lifter's helpers there. The functions that have one (fused) are compiled for both, and must have been seen in
both; of all others the code is the same (occgrow.py --isas). The list names the sets it is for.

A function with a 32-bit shift by zero is on the list whatever was tested (zero_shifts)."""
import glob
import hashlib
import json
import os
import sys
import time
from concurrent.futures import ProcessPoolExecutor

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)
import cc
import coldcode
import lift
import occ_build
import occ_opt
import occcases
import occcover
import occsweep
import recomp
from eh import landing_pads
from lift import Lifter
from nso import Module
from occtest import nro_base

arg = occcases.arg
HEAD = """# The functions of 13.0.5 with a way through our own compiler (tools/occ_opt.c) that no test has been over: they stay on
# clang (tools/occ_build.py, SSBU_OCC=1). A way: what is computed and how; which register or slot has a value the compiler
# checks itself, in every function. And those with a 32-bit shift by zero (occuntested.py zero_shifts). Made by tools/dev/occuntested.py --values, never by hand. A line a module: its name, its
# file's SHA-256, the offsets (hex, from the module's start). A module that is not here, another file, or another compiler
# than the one below: nothing of it goes to our compiler. Addresses only, no game content.
"""



def zero_shifts(words):
    """Which of these instructions shift a 32-bit register by zero: lsr and asr (ubfm, sbfm #0, #31), bfm #0, #31, ror
    (extr #0), an operand shifted right by zero. occ_opt.c writes nothing for the first two when the register stays the same
    one, and takes the upper half for cleared, which it need not be. 13.0.5 has one such place, sdk 43ab40, in a function
    that is hot (clang's) anyway; no other version, and no other compiler's list, is to meet it."""
    w = np.asarray(words, "u4")
    return (((w & 0x9FFFFC00) == 0x13007C00) & ((w & 0x60000000) != 0x60000000) | (w & 0xFFE0FC00 == 0x13800000)
            | (((w & 0x9F000000) == 0x0A000000) | ((w & 0x9F200000) == 0x0B000000)) & ((w >> 22 & 3) > 0) & ((w >> 10 & 63) == 0))


def refused(image, funcs):
    """The functions (offset, size) that hold one."""
    at = np.nonzero(zero_shifts(np.frombuffer(bytes(image[:len(image) & ~3]), "<u4")))[0] * 4
    return {a for a, z in funcs if np.searchsorted(at, a) < np.searchsorted(at, a + z)} if len(at) else set()


def fused(image, funcs):
    """The functions (offset, size) with a vector fmla or fmls, by a vector or by an element: the ones x86-64-v2 has other code for."""
    w = np.frombuffer(bytes(image[:len(image) & ~3]), "<u4")
    at = np.nonzero(((w & 0xBF20FC00) == 0x0E20CC00) | ((w & 0xBF80B400) == 0x0F801000))[0] * 4
    return [(a, z) for a, z in funcs if np.searchsorted(at, a) < np.searchsorted(at, a + z)]


ISAS = ("avx2", "x86-64-v2")
_count = {}


def counter(cache):
    """The counting compiler, each process its own."""
    if not _count:
        folder = os.path.join(cache, f"p{os.getpid()}")
        os.makedirs(folder, exist_ok=True)
        _count[0] = occcover.Count(folder)
    return _count[0], os.path.join(cache, f"p{os.getpid()}", "cases.obj")


def sysv():
    """--sysv 1: the Linux build's list (13.0.5_untested_linux.txt), from sweeps with the same switch."""
    return "--sysv" in sys.argv and arg("--sysv") == "1"


def module(dump, state):
    name = os.path.basename(os.path.dirname(state))
    path = next(p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p))
    mod = Module(path)
    found, funcs = recomp.functions(mod)
    base, pads = recomp.MODULES.get(name) or nro_base(path), landing_pads(mod)
    plugin = recomp.plugin_like(mod, found, recomp.sizes_of(mod))
    for k, v in zip(occsweep.XFER, "011"):   # (as in occsweep.Sweep; read when the Module is made)
        os.environ.update({k: v}) if plugin else os.environ.pop(k, None)
    lift.DYNAMIC_JUMPS = plugin
    if plugin:
        for f, sites in recomp.adr_landing_pads(mod, funcs).items():
            pads.setdefault(f, []).extend(sites)
    L = Lifter(bytes(mod.image).ljust((len(mod.image) + 3) & ~3, b"\0"), set(found), base, pads=pads, **({} if plugin else occsweep.as_built(dump, mod, name, base, found, funcs)))
    return path, L, [f for f in funcs if f[1] >= 4]


def swept(dump, state, cache, kept, void):
    """The cases of the places a sweep's runs went over."""
    count, obj = counter(cache)
    _path, L, _funcs = module(dump, state)
    some = [tuple(x) for x in np.fromfile(os.path.join(os.path.dirname(state), "fns.bin"), "<u4").reshape(-1, 2).tolist()]
    got = np.load(state)["got"]
    for a, z in some:
        if a + L.base in void:
            got[a // 4:(a + z) // 4] = 0
    m = occ_opt.Module(L, some, [a for a, _z in some])
    m.sysv = sysv()
    c = count(m, some, (got | got >> 4) & 15, obj)
    np.save(kept, np.unique(c["key"][c["tested"] > 0]))


def left(dump, state, cache, kept, mark):
    """The functions of a module, copies too, that have another case."""
    count, obj = counter(cache)
    tested = np.load(os.path.join(cache, "tested.npy"))
    path, L, funcs = module(dump, state)
    others, c, pairs = np.zeros((len(L.img) + 3) // 4 + 2, "u1"), [], []
    old = {}
    for cc.ISA in ISAS:
        some = funcs if cc.ISA == ISAS[0] else fused(L.img, funcs)
        if not some:
            continue
        m = occ_opt.Module(L, some, [a for a, _z in funcs])
        m.sysv, mark_ = sysv(), np.zeros(len(others), "u1")
        c.append(count(m, some, np.zeros(len(others), "u1"), obj, (tested, mark_)))
        others |= mark_
        pairs.append(count.pairs)
        old[cc.ISA] = sorted(a for a, _z in some if mark_[a // 4])
    cc.ISA = ISAS[0]
    c, zero = np.concatenate(c), refused(L.img, funcs)
    np.savez(kept[:-10] + ".pairs.npz", pairs=np.unique(np.concatenate(pairs), axis=0), funcs=np.array(funcs, "u8"), base=L.base)   # (which function waits for which case: what to sweep next)
    with open(kept + ".new", "w") as f:
        json.dump({"mark": mark, "base": f"{L.base:x}", "sha": coldcode.file_sha256(path), "functions": len(funcs), "insns": sum(z // 4 for _a, z in funcs),
                   "left": [[a, z // 4] for a, z in funcs if others[a // 4] or a in zero], "zero": sorted(zero), "older": sorted(set(old.get(ISAS[1], ())) - set(old[ISAS[0]])), "cases": len(c), "uses": int(c["used"].sum()),
                   "keys": {f"{int(x['key']):x}": [int(x["used"]), int(x["kind"]), int(x["op"]), int(x["word"]), int(x["some"][0])] for x in c}}, f)
    os.replace(kept + ".new", kept)


def main():
    dump, cache, void = sys.argv[1], arg("--cache"), {}
    works = [w.split("!")[0] for w in arg("--work", "").split(",") if w]
    for w in arg("--work", "").split(","):
        if "!" in w:
            void[w.split("!")[0]] = {int(a, 16) for a in open(w.split("!")[1]).read().split(",")}
    os.makedirs(cache, exist_ok=True)
    t0, digest = time.time(), occ_opt.digest()
    tested = [np.load(f)["tested"] for f in arg("--cover", "").split(",") if f]
    for f in sorted(x for g in arg("--ways", "").split(",") if g for x in glob.glob(g) or [g]):
        with np.load(f) as z:
            if "rule" not in z or (str(z["digest"]), str(z["rule"]), bool(z["values"]), str(z["isa"])) != (digest, occcases.rule(), "--values" in sys.argv, ISAS[0]):
                raise SystemExit(f"{f}: another compiler's, or counted in another way")
            tested.append(z["end"])
    states = [x for w in works for x in sorted(glob.glob(os.path.join(w, "*", "state.npz")), key=os.path.getsize, reverse=True)]
    byname = {os.path.basename(os.path.dirname(x)): x for x in states}
    if arg("--ways"):   # (module() takes the name only)
        byname = {n: os.path.join(n, "state.npz") for n in [n for n in ("main", "sdk", "subsdk0") if os.path.exists(os.path.join(dump, "exefs", n))]
                  + sorted(os.path.basename(p)[:-4] for p in glob.glob(os.path.join(dump, "nro", "*.nro")))}
    with ProcessPoolExecutor(int(arg("--jobs", "2")), initializer=sys.argv.extend, initargs=(["--values"] * ("--values" in sys.argv) + ["--sysv", "1"] * sysv(),)) as pool:
        files, wait = [], []
        for state in states:
            folder = os.path.dirname(os.path.dirname(state))
            files.append(os.path.join(cache, os.path.basename(folder) + "." + os.path.basename(os.path.dirname(state)) + ".tested.npy"))
            if not os.path.exists(files[-1]) or os.path.getmtime(files[-1]) < os.path.getmtime(state):
                wait.append(pool.submit(swept, dump, state, cache, files[-1], void.get(folder, ())))
        for f in wait:
            f.result()
        tested = np.unique(np.concatenate(tested + [np.load(f) for f in files])).astype("u8")
        np.save(os.path.join(cache, "tested.npy"), tested)
        mark = hashlib.sha256(tested.tobytes() + digest.encode() + occcases.rule().encode() + repr((ISAS, sysv())).encode()).hexdigest()
        print(f"{len(tested):,} cases tested; {time.time() - t0:.0f} s", flush=True)
        wait = []
        for name, state in byname.items():
            kept = os.path.join(cache, name + ".left.json")
            if not os.path.exists(kept) or json.load(open(kept))["mark"] != mark:
                wait.append(pool.submit(left, dump, state, cache, kept, mark))
        for f in wait:
            f.result()
    lines, sums, every, hot, older = [], np.zeros(6, "i8"), [], coldcode._load(occ_build.HOT), 0
    for name in sorted(byname):
        with open(os.path.join(cache, name + ".left.json")) as f:
            old = json.load(f)
        ran = hot[name][2] if name in hot else frozenset()
        big = coldcode.big_threshold() if coldcode.big_scope(name) else 0
        mine = [(a, z) for a, z in old["left"] if a not in ran or (big and z > big)]   # (the others are on clang already; listed all the same)
        lines.append(" ".join([name, old["sha"], *(f"{a:x}" for a, _z in old["left"])]))
        now = [old["functions"], old["insns"], len(old["left"]), len(mine), sum(z for _a, z in mine), old["uses"]]
        sums += now
        every += [(old["base"], a) for a, _z in old["left"]]
        older += len([a for a in old["older"] if a not in ran])
        if old["zero"]:
            print(f"{name}: a 32-bit shift by zero, refused: {', '.join(f'{a:x}' for a in old['zero'])}")
        print(f"{name}: {now[0]:,} functions; {now[2]:,} with an untested case ({old['cases']:,} cases, {now[5]:,} uses), {now[3]:,} of them on our compiler, {now[4]:,} instructions")
    with open(os.path.join(cache, "functions.txt"), "w") as f:   # (for occcover.py --only @FILE)
        f.write(",".join(f"{int(b, 16) + a:x}" for b, a in every))
    print(f"TOTAL {sums[0]:,} functions, {sums[1]:,} instructions; {sums[2]:,} with an untested case ({sums[5]:,} uses); not hot: {sums[3]:,} functions, {sums[4]:,} instructions, {older:,} of them for {ISAS[1]}'s sake alone")
    if arg("--out"):
        with open(arg("--out"), "w", encoding="ascii", newline="\n") as f:
            f.write(HEAD + f"# compiler {digest}\n# instruction sets {' '.join(ISAS)}\n" + "\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
