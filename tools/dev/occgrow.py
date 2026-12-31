#!/usr/bin/env python3
"""Is what our compiler (tools/occ_opt.c) writes the same wherever its tables grow?

Usage: occgrow.py <dump folder> --work DIR [--jobs 6] [--modules a,b] [--sysv 1|0] [--elf 1|0] [--insns 3000] [--source FILE] [--plant fix|code|stub|room]

--sysv 0 --elf 0: the Windows game's code (not given: Linux's). --source: another version of the compiler.

Its tables (GROW) are enlarged when they are full, at whatever instruction that happens to be, and then lie somewhere else. A
pointer into one kept over that would be a fault that shows only there, and occcases.py does not count such places as ways of their
own. So every function is compiled twice, in small objects of some functions: as always, and by the same source with a GROW that moves
the table EVERY time it is asked for room (in a big one: some 1,000 times on the way), and fills the old one with 0xDD before it is
given back. The two objects must be the same byte for byte. --plant: a pointer kept over a GROW of that table, which must be found.

--isas: not that, but the usual compiler for avx2 and for x86-64-v2: the same bytes for every function without a vector fmla or
fmls (occuntested.py fused), which is why one count of the ways holds for both sets."""
import collections
import ctypes
import hashlib
import json
import os
import re
import sys
import time
from concurrent.futures import ProcessPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [os.path.dirname(HERE), HERE]
MOVES = """static void *moved(void *p, size_t size, size_t n, unsigned *c) {
    static unsigned asked; size_t was = (size_t)*c * size;
    if (n <= *c && was > 65536 && ++asked % (was / 65536 + 1)) return p;
    size_t now = n <= *c ? *c : n + n / 64 + 8; unsigned char *q = malloc(now * size + 1); if (!q) abort();
    memset(q, 0xA5, now * size); if (p) { memcpy(q, p, was); memset(p, 0xDD, was); free(p); }
    *c = (unsigned)now; return q;
}
"""
GROW = "#define GROW(p, n, c, more) ((p) = moved((p), sizeof *(p), (size_t)(n) + (more), &(c)))"
RESERVE = "static void reserve(J *j, u32 more) { GROW(j->t, j->n, j->cap, more); }"
# (the code's bytes are written without a look at the table's end: how many came after a reservation is kept, and compared with what it asked for)
WATCHED = """static u64 most_; static u32 from_, said_, over_, near_ = ~0u; static J *whose_;
__declspec(dllexport) u64 occ_most(void) { return most_ << 32 | over_; }
__declspec(dllexport) u32 occ_near(void) { return near_; }
static void looked(J *j) { if (whose_ == j && j->n > from_) { u32 k = j->n - from_; if (k > most_) most_ = k; if (k > said_) over_++; else if (said_ < 4096 && said_ - k < near_) near_ = said_ - k; } }
static void reserve(J *j, u32 more) {
    looked(j); whose_ = j; from_ = j->n; said_ = more; GROW(j->t, j->n, j->cap, more); }"""
LAST = "static int write_object(J *j) {"   # (after the last reservation)
FAULTS = {"fix": ("GROW(j->fix, j->nfix, j->cfix, 1); j->fix[j->nfix].at = j->n;", "Fix *kept = j->fix; GROW(j->fix, j->nfix, j->cfix, 1); (kept ? kept : j->fix)[j->nfix].at = j->n;"),
          "code": ("GROW(j->t, j->n, j->cap, more); }", "u8 *kept = j->t; GROW(j->t, j->n, j->cap, more); if (kept && j->n) j->t[j->n - 1] = kept[j->n - 1]; }"),
          "room": ("    reserve(j, 256);", "    reserve(j, 40);"),
          "stub": ("GROW(j->stub, j->nstub, j->cstub, 1);", "{ Stub *kept = j->stub; GROW(j->stub, j->nstub, j->cstub, 1); if (kept && j->nstub) j->stub[j->nstub - 1].target = kept[j->nstub - 1].target; }")}


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def source(work, plant):
    import occ_opt
    text = open(occ_opt.SOURCE, encoding="utf-8").read()
    if text.count(RESERVE) != 1 or (plant and FAULTS[plant][0] not in text):
        raise SystemExit("occgrow.py RESERVE, FAULTS: not in the compiler as it was")
    text = text.replace(RESERVE, WATCHED)
    if text.count(LAST) != 1:
        raise SystemExit("occgrow.py LAST: not in the compiler as it was")
    text = text.replace(LAST, LAST + " looked(j);")
    if plant:
        text = text.replace(*FAULTS[plant])
    text, n = re.subn(r"^#define GROW\(.*$", lambda _m: (MOVES + GROW).replace("\n", " ").replace(GROW, "\n" + GROW), text, flags=re.M)
    if n != 1:
        raise SystemExit("occgrow.py GROW: not in the compiler as it was")
    path = os.path.join(work, f"moves_{plant}.c" if plant else "moves.c")
    if not os.path.exists(path) or open(path, encoding="utf-8").read() != text:
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
    return path


_have = {}


def part(dump, name, k, of, other, work, sysv, elf, limit):
    """Every of-th object of a module, from the k-th on. (objects, functions, instructions, left to clang by both, [functions of objects that differ])"""
    import occ_opt
    import occuntested
    import cc
    if arg("--source"):
        occ_opt.SOURCE = os.path.abspath(arg("--source"))
    if name not in _have:
        _have.clear()
        _path, L, funcs = occuntested.module(dump, os.path.join(name, "state.npz"))
        m = occ_opt.Module(L, funcs, [a for a, _z in funcs])
        m.sysv, m.elf = sysv, elf
        _have[name] = m, funcs
    m, funcs = _have[name]
    groups, size, isas = [[]], 0, "--isas" in sys.argv
    other_code = set(occuntested.fused(m.L.img, funcs)) if isas else ()
    for f in funcs:
        if f in other_code:
            continue
        if groups[-1] and size + f[1] // 4 > limit:
            groups.append([])
            size = 0
        groups[-1].append(f)
        size += f[1] // 4
    n, usual, bad = collections.Counter(), occ_opt.SOURCE, []
    tmp = os.path.join(work, f"{name}_{k}_{os.getpid()}.o")
    digests = {}
    for g in groups[k::of]:
        out = []
        for s, cc.ISA in ((usual, "avx2"), (usual, "x86-64-v2")) if isas else ((usual, cc.ISA), (other, cc.ISA)):
            occ_opt.SOURCE = s
            if s not in digests:   # (occ_opt.digest reads the file each time)
                digests[s] = occ_opt.dll(os.path.join(work, "dll"))
            lib, occ_opt.dll = occ_opt.dll, lambda s=s: digests[s]
            try:
                _done, left, _missing, stats = m.compile(g, tmp)
                with open(tmp, "rb") as f:
                    out.append((left, stats, hashlib.sha256(f.read()).digest()))
            except OSError as e:   # (it read or wrote where no memory is: a difference too)
                out.append(((), str(e)))
            finally:
                occ_opt.dll, occ_opt.SOURCE = lib, usual
        n.update(objects=1, functions=len(g), insns=sum(z // 4 for _a, z in g), left=len(out[0][0]))
        if out[0] != out[1]:
            bad.append([f"{a:x}" for a, _z in g])
    if os.path.exists(tmp):
        os.remove(tmp)
    if other in digests and not isas:
        most = digests[other].occ_most
        most.restype = ctypes.c_uint64
        v = most()   # (of this process so far)
        n.update(over=v & 0xFFFFFFFF)
        return name, dict(n), bad, cc.ISA, v >> 32, digests[other].occ_near() & 0xFFFFFFFF
    return name, dict(n), bad, cc.ISA, 0, 0xFFFFFFFF


def main():
    dump, work, jobs, plant = sys.argv[1], os.path.abspath(arg("--work")), int(arg("--jobs", "6")), arg("--plant", "")
    os.makedirs(work, exist_ok=True)
    import occ_opt
    if arg("--source"):
        occ_opt.SOURCE = os.path.abspath(arg("--source"))
    other, t0 = source(work, plant), time.time()
    names = [n for n in ("main", "sdk", "subsdk0") if os.path.exists(os.path.join(dump, "exefs", n))] + sorted(n[:-4] for n in os.listdir(os.path.join(dump, "nro")) if n.endswith(".nro"))
    if arg("--modules"):
        names = [n for n in names if n in arg("--modules").split(",")]
    usual = occ_opt.SOURCE
    for s in (usual, other):   # (made once, before the processes)
        occ_opt.SOURCE = s
        occ_opt.dll(os.path.join(work, "dll"))
    occ_opt.SOURCE = usual
    n, bad, todo, top, near = collections.Counter(), [], [], 0, 0xFFFFFFFF
    for name in names:
        path = next(p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p))
        of = max(1, min(4 * jobs, os.path.getsize(path) // 3000000))
        todo += [(name, k, of) for k in range(of)]
    with ProcessPoolExecutor(jobs, initializer=sys.argv.extend, initargs=(["--isas"] * ("--isas" in sys.argv) + (["--source", arg("--source")] if arg("--source") else []),)) as pool:
        for name, m, b, isa, most, room in pool.map(part, *zip(*[(dump, a, k, of, other, work, arg("--sysv", "1") == "1", arg("--elf", "1") == "1", int(arg("--insns", "3000"))) for a, k, of in todo])):
            n.update(m)
            top, near = max(top, most), min(near, room)
            bad += [(name, x) for x in b]
            if b:
                print(f"DIFFERENT: {name}: {len(b)} objects, the first with {','.join(b[0][:6])}", flush=True)
    print(f"{'avx2 against x86-64-v2, all but those with a vector fmla or fmls' if '--isas' in sys.argv else isa}, sysv {arg('--sysv', '1')} elf {arg('--elf', '1')}: {len(names)} modules, {n['objects']:,} objects of {n['functions']:,} functions ({n['left']:,} of them left to clang by both), "
          f"{n['insns']:,} instructions: {len(bad)} objects DIFFERENT; at most {top:,} bytes of code after one reservation, {n['over']} times more than it asked for, at the closest {near:,} bytes under (reservations below 4,096); {time.time() - t0:.0f} s", flush=True)
    sys.exit(int(not n["over"] if plant == "room" else bool(bad) != bool(plant) or bool(n["over"])))


if __name__ == "__main__":
    main()
