#!/usr/bin/env python3
"""Is what our compiler (tools/occ_opt.c) writes the same wherever its tables grow?

Usage: occgrow.py <dump folder> --work DIR [--jobs 6] [--modules a,b] [--elf 0|1] [--insns 3000] [--plant]

Its tables (GROW) are enlarged when they are full, at whatever instruction that happens to be, and then lie somewhere else. A
pointer into one kept over that would be a fault that shows only there, and occcases.py does not count such places as ways of their
own. So every function is compiled twice, in small objects of some functions: as always, and by the same source with a GROW that moves
the table EVERY time it is asked for room (in a big one: some 1,000 times on the way), and fills the old one with 0xDD before it is
given back. The two objects must be the same byte for byte. --plant: a pointer kept over a GROW, which must be found."""
import collections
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
FAULT = ("GROW(j->fix, j->nfix, j->cfix, 1); j->fix[j->nfix].at = j->n;", "Fix *kept = j->fix; GROW(j->fix, j->nfix, j->cfix, 1); (kept ? kept : j->fix)[j->nfix].at = j->n;")


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def source(work, plant):
    import occ_opt
    text = open(occ_opt.SOURCE, encoding="utf-8").read()
    if plant:
        if text.count(FAULT[0]) < 1:
            raise SystemExit("occgrow.py FAULT: not in the compiler as it was")
        text = text.replace(*FAULT)
    text, n = re.subn(r"^#define GROW\(.*$", lambda _m: (MOVES + GROW).replace("\n", " ").replace(GROW, "\n" + GROW), text, flags=re.M)
    if n != 1:
        raise SystemExit("occgrow.py GROW: not in the compiler as it was")
    path = os.path.join(work, "moves_plant.c" if plant else "moves.c")
    if not os.path.exists(path) or open(path, encoding="utf-8").read() != text:
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
    return path


_have = {}


def part(dump, name, k, of, other, work, elf, limit):
    """Every of-th object of a module, from the k-th on. (objects, functions, instructions, left to clang by both, [functions of objects that differ])"""
    import occ_opt
    import occuntested
    import cc
    if name not in _have:
        _have.clear()
        _path, L, funcs = occuntested.module(dump, os.path.join(name, "state.npz"))
        m = occ_opt.Module(L, funcs, [a for a, _z in funcs])
        m.sysv, m.elf = True, elf
        _have[name] = m, funcs
    m, funcs = _have[name]
    groups, size = [[]], 0
    for f in funcs:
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
        for s in (usual, other):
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
    return name, dict(n), bad, cc.ISA


def main():
    dump, work, jobs, plant = sys.argv[1], os.path.abspath(arg("--work")), int(arg("--jobs", "6")), "--plant" in sys.argv
    os.makedirs(work, exist_ok=True)
    import occ_opt
    other, t0 = source(work, plant), time.time()
    names = [n for n in ("main", "sdk", "subsdk0") if os.path.exists(os.path.join(dump, "exefs", n))] + sorted(n[:-4] for n in os.listdir(os.path.join(dump, "nro")) if n.endswith(".nro"))
    if arg("--modules"):
        names = [n for n in names if n in arg("--modules").split(",")]
    usual = occ_opt.SOURCE
    for s in (usual, other):   # (made once, before the processes)
        occ_opt.SOURCE = s
        occ_opt.dll(os.path.join(work, "dll"))
    occ_opt.SOURCE = usual
    n, bad, todo = collections.Counter(), [], []
    for name in names:
        path = next(p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p))
        of = max(1, min(4 * jobs, os.path.getsize(path) // 3000000))
        todo += [(name, k, of) for k in range(of)]
    with ProcessPoolExecutor(jobs) as pool:
        for name, m, b, isa in pool.map(part, *zip(*[(dump, a, k, of, other, work, arg("--elf", "1") == "1", int(arg("--insns", "3000"))) for a, k, of in todo])):
            n.update(m)
            bad += [(name, x) for x in b]
            if b:
                print(f"DIFFERENT: {name}: {len(b)} objects, the first with {','.join(b[0][:6])}", flush=True)
    print(f"{isa}, elf {arg('--elf', '1')}: {len(names)} modules, {n['objects']:,} objects of {n['functions']:,} functions ({n['left']:,} of them left to clang by both), "
          f"{n['insns']:,} instructions: {len(bad)} objects DIFFERENT; {time.time() - t0:.0f} s", flush=True)
    sys.exit(int(bool(bad) != plant))


if __name__ == "__main__":
    main()
