#!/usr/bin/env python3
"""Differential test of tools/occ.py (OpenSmash's own code compiler) against the C path and a reference emulator.

Usage: occtest.py <nso or nro> <relocated image> --work DIR [--functions N] [--states R] [--jobs J] [--tier 1|2] [--native 0|1]
                  [--mode leaf|calls] [--seed S] [--show N]

leaf (default): functest.py's test - leaf functions (no calls out) run from random states under unicorn and natively -
  but natively twice: the functions as the C path compiles them (clang /O2, the game's flags) and as occ emits them.
  Each native run must match unicorn (registers, SP, vector registers, memory written; NaN payload/sign differences
  reported apart, as functest does), and the two native runs must match each other exactly.
calls: functions with calls, landing pads and indirect branches, no reference emulator: every function they call is a
  stub that mixes the registers into x0-x18 and v0-v7 deterministically (and rt_lookup gives a stub for any address),
  so the C path's exe and occ's must leave byte-identical states, memory included.
  --bench <rounds>: the cycles of both on the same runs, and the guest instructions of each run (a third program, with
  counters): what a million instructions cost on each side.
  --plugin 1: the module is a Skyline plugin, built the way recomp.build builds one (no register cache, the flags
  crossing calls in FPSR, jumps into the middle of a table of code); the stubs then see and change every register and the flags.
Exit code 0: no differences."""
import os
import random
import struct
import subprocess
import sys
import time
from collections import Counter
from multiprocessing import Pool

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
PLUGIN = "--plugin" in sys.argv and sys.argv[sys.argv.index("--plugin") + 1] == "1"
if PLUGIN:   # (before tools/lift.py is loaded, here and in the test's own processes)
    os.environ.update(SSBU_REGCACHE="0", SSBU_DYNAMIC_JUMPS="1", SSBU_FLAGS_XFER="1")
import cc
import occ
import functest as FT
from funcs import discover
from lift import BASE, Lifter
from nso import Module

STUBS_LEAF = r"""
#include "recomp.h"
#include <windows.h>
int rt_eh_filter(struct _EXCEPTION_POINTERS *e, u64 sp, u64 lp) { (void)e; (void)sp; (void)lp; return 0; }
void rt_svc(Cpu *c, u32 n) { (void)c; (void)n; RaiseException(0xE0000002, 0, 0, NULL); }
u64 rt_ticks(void) { return 0; }
"""


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def build(work, tag, sources, objs, jobs):
    """compile sources (paths) with the game's flags at /O2, link them with objs and the functest harness."""
    harness = os.path.join(work, "functest.obj")
    if not os.path.exists(harness):
        cc.compile_one(os.path.join(cc.RUNTIME, "functest.c"), harness)
    compiled = cc.compile_many(sources, jobs)
    return cc.link(compiled + objs + [harness], os.path.join(work, f"{tag}.exe"))


def write(path, text):
    with open(path, "w", newline="\n") as f:
        f.write(text)


HEAP, HEAP_SIZE = 0x7E00000000, 0x400000   # (occtest_calls.c)
ROUNDS = [arg("--bench", "")] if arg("--bench", "") else []   # (--bench <rounds>)
IN_FMT, OUT_FMT = "<II31QQ64Q", "<31QQ64QQQQQQQ"
AV, HANG, OVERFLOW = 0xC0000005, 0xE0000005, 0xC00000FD


def nro_base(path):
    """The guest address of a module: dump/nro/bases.txt's for a script module, main's else."""
    bases = os.path.join(os.path.dirname(path), "bases.txt")
    if path.endswith(".nro"):
        with open(bases) as f:
            for line in f:
                p = line.split()
                if p and p[0] == os.path.basename(path)[:-4]:
                    return int(p[1], 16)
    return BASE


_mods = {}


def as_built(dump, mod, name, base, found, funcs):
    """What the build tells the Lifter of this module beside its functions: where setjmp is, and the callees that see all of
    their caller's registers (tools/hooks.txt; recomp._build)."""
    import recomp
    from nso import Module
    if dump not in _mods:
        _mods[dump] = recomp.hook_imports({n: Module(os.path.join(dump, "exefs", n)) for n in ("main", "subsdk0", "sdk")})
    native = recomp.native_only(recomp.forwards(mod, base, found, funcs, name))
    callees, callers = recomp.resolve_hooks(mod, base, dict(funcs), name, set(found), _mods[dump], native)
    return {"setjmp": recomp.setjmp_targets(mod), "exact_callees": callees, "exact_callers": callers}


def rand_state(rng):
    import difftest
    def x():
        r = rng.random()
        if r < 0.6:
            return HEAP + (rng.getrandbits(22) & 0x3FFFF0)
        if r < 0.8:
            return rng.randrange(20)
        return difftest.rand_x(rng)
    how = difftest.rand_v
    if arg("--mode") == "words":   # (mostly special values and NaNs, one width a state)
        r = rng.random()
        how = difftest.rand_v_fp if r < 0.5 else (lambda g: difftest.rand_v_nan(g, 32)) if r < 0.75 else (lambda g: difftest.rand_v_nan(g, 64)) if r < 0.85 else how
    v = [h for _ in range(32) for h in how(rng)]
    return struct.pack("<31QQ64Q", *[x() for _ in range(31)], HEAP + HEAP_SIZE // 2, *v)


def run_pair(args):
    exes, image, base, records, work, tag = args[:6]
    alone = len(args) > 6 and args[6]   # (a run that differed, on its own in a fresh process)
    inp = os.path.join(work, f"in-{tag}.bin")
    with open(inp, "wb") as f:
        f.write(records)
    raws = []
    for k, exe in enumerate(exes):
        out = os.path.join(work, f"out-{tag}-{k}.bin")
        r = subprocess.run([exe, image, f"{base:x}", inp, out] + ([] if alone else ROUNDS), capture_output=True, text=True, timeout=900,
                           env={**os.environ, "OCCTEST_WAIT": "8000"} if alone else None)
        if r.returncode:
            raise RuntimeError(f"{exe}: {r.returncode:#x} {r.stderr[:500]}")
        with open(out, "rb") as f:
            raws.append(f.read())
        os.remove(out)
    os.remove(inp)
    size, isize = struct.calcsize(OUT_FMT), struct.calcsize(IN_FMT)
    kinds, bad, full, timed = Counter(), [], set(), []

    def differs(idx, why):
        # (a stray write of an earlier run may have reached this process's own memory: only a run that differs on its
        # own, twice, counts)
        rec = records[t * isize:(t + 1) * isize]
        if alone or all(run_pair((exes[:3], image, base, rec, work, f"{tag}-{t}", True))[1] for _ in range(2)):
            bad.append((idx, why))
        else:
            kinds["not different alone (or only slower)"] += 1

    for t in range(len(records) // isize):
        idx = struct.unpack_from("<I", records, t * isize)[0]
        c, o, again, *count = (struct.unpack_from(OUT_FMT, raw, t * size) for raw in raws)
        cyc = c[101], o[101], count[0][101] if count else 0
        c, o, again = c[:101], o[:101], again[:101]
        if c != again and c != o:   # (a stray pointer into this process's own memory: the C path differs from itself)
            kinds["reads the test's own memory"] += 1
            continue
        cf, of = c[96], o[96]
        if {cf, of} & {AV, HANG, OVERFLOW}:   # (a dead load the optimiser dropped, a stopped loop: where it stops differs)
            if {cf, of} <= {AV, HANG, OVERFLOW}:
                kinds["fault or endless on both"] += 1
            elif of == AV and cf == 0:
                kinds["a load nobody needs, which clang dropped"] += 1
            else:
                differs(idx, f"only one stopped ({cf:#x} / {of:#x})")
            continue
        if cf != of:
            differs(idx, f"ends differently: {cf:#x} / {of:#x}")
            continue
        if cf:   # left by an exception: the calls made, in order with their registers, and the memory
            kinds["left by an exception"] += 1
            if c[96:] != o[96:]:
                differs(idx, f"at the exception: C {c[96:]} occ {o[96:]}")
            continue
        kinds["complete"] += 1
        if cyc[0]:
            timed.append((idx, *cyc, c[97]))
        full.add(idx)
        if c != o:
            names = [f"x{i}" for i in range(31)] + ["sp"] + [f"v{i // 2}.d[{i & 1}]" for i in range(64)] + \
                ["fault", "calls", "trace", "writes", "written"]
            differs(idx, "; ".join(f"{n}: C {a:#x} occ {b:#x}" for n, a, b in zip(names, c, o) if a != b)[:300])
    return kinds, bad, full, timed


def emit(lifter, funcs, obj):
    """The object of funcs by the tier asked for (--tier 1: occ.py; 2: occ_opt): (done, {left: why}, helpers, stats)."""
    if arg("--tier", "1") == "2":
        import occ_opt
        m = occ_opt.Module(lifter, funcs, [a for a, _s in funcs])
        t0 = time.time()
        done, left, _missing, stats = m.compile(funcs, obj)
        stats["seconds"] = round(time.time() - t0, 3)
        return done, dict.fromkeys(left, "left by occ_opt"), m.helpers(), stats
    nat = None
    if arg("--native", "1") != "0":
        import occ_native
        nat = occ_native.Native()
    return occ.emit_object(lifter, funcs, obj, nat)


def made_of_words(mod, found, sizes, rng, count):
    """--mode words: functions made up of the module's own floating-point, vector and exclusive words, a few at a time in
    a random order, an fcmp often followed by an instruction that reads its flags. (image, found, sizes)"""
    words = set()
    for a in found & sizes.keys() if isinstance(found, set) else found.keys() & sizes.keys():
        words.update(struct.unpack_from(f"<{sizes[a] // 4}I", mod.image, a))
    fp = sorted(w for w in words if (w >> 25 & 7) == 7 and w >> 28 & 15 not in (12, 13, 14, 15) or w & 0xDE000000 == 0x1E000000)
    ex = sorted(w for w in words if w & 0x3F000000 == 0x08000000)
    cmps, sels = [w for w in fp if w & 0xFF20FC07 == 0x1E202000], [w for w in fp if w & 0xFF200C00 == 0x1E200C00]
    kinds = {}
    for w in fp:   # (one of each operation as often as another, however often the game has it)
        kinds.setdefault(w & (0xFFE0FC00 if w & 0x9F200000 == 0x0E200000 or w & 0xFF200000 == 0x1E200000 else 0xFF80F400), []).append(w)
    kinds, code, funcs = list(kinds.values()), [], {}
    while len(funcs) < count:
        start, body = len(code), []
        for _ in range(rng.randrange(1, 8)):
            x = rng.random()
            if x < 0.3 and cmps:
                body.append(rng.choice(cmps))
                if rng.random() < 0.3:
                    body.append(0x91000400 | rng.randrange(8) << 5 | rng.randrange(8))         # add x, x, #1
                cond, y = rng.randrange(14), rng.random()
                if y < 0.35:
                    body.append(0x54000040 | cond)                                              # b.cond over the next one
                    body.append(rng.choice(rng.choice(kinds)))
                elif y < 0.6:
                    body.append(0x9A800000 | rng.randrange(1, 9) << 16 | cond << 12 | rng.randrange(2) << 10 | rng.randrange(9) << 5 | rng.randrange(9))
                elif y < 0.9 and sels:
                    body.append(rng.choice(sels) & ~0xF000 | cond << 12)
                else:                                                                           # two that read them
                    body += [0x9A9F07E0 | cond << 12 | 9, 0x9A9F07E0 | rng.randrange(14) << 12 | 10]
            elif x < 0.36 and ex:
                body.append(rng.choice(ex))
            else:
                body.append(rng.choice(rng.choice(kinds)))
        funcs[4 * start] = 4 * (len(body) + 1)
        code += body + [0xD65F03C0]
    return struct.pack(f"<{len(code)}I", *code).ljust(len(code) * 4 + 65536, b"\0"), {a: "eh" for a in funcs}, funcs


def calls_mode():
    """--mode calls."""
    from eh import landing_pads
    import lift
    # (the C path's register cache leaves x19-x28 stale in the context at a call, where a callee that saves them
    # stores the stale value: allowed by the ABI, but no byte-for-byte reference. Without it every register is there.)
    lift.REGCACHE = arg("--regcache", "0") != "0"
    nso, image_path, work = sys.argv[1], sys.argv[2], arg("--work")
    os.makedirs(work, exist_ok=True)
    want, states, jobs = int(arg("--functions", "1000")), int(arg("--states", "16")), int(arg("--jobs", "8"))
    rng = random.Random(int(arg("--seed", "5")))
    mod, base = Module(nso), nro_base(nso)
    found, sizes = discover(mod)
    pads = landing_pads(mod)
    if arg("--mode") == "words":
        image, found, sizes = made_of_words(mod, found, sizes, rng, want)
        mod, pads, base = type("Made", (), {"image": image}), {}, 0x7300000000
        image_path = os.path.join(work, "words.bin")
        with open(image_path, "wb") as f:
            f.write(image)
    top = 4 * int(arg("--max-size", "3000"))
    funcs = sorted((a, sizes[a]) for a, s in found.items() if "eh" in s and 8 <= sizes[a] <= top)
    if PLUGIN:
        import recomp
        found, funcs = recomp.functions(mod)
        for f, sites in recomp.adr_landing_pads(mod, funcs).items():
            pads.setdefault(f, []).extend(sites)
        funcs = [f for f in funcs if f[1] <= top]
    rng.shuffle(funcs)
    lifter = Lifter(mod.image, set(found), base, pads=pads)
    if arg("--ran", "0") == "1":   # (only the functions the coverage list has: the ones that run in play)
        import coldcode
        ran = coldcode._load(coldcode.LIST)[os.path.basename(nso)[:-4]][2]
        funcs = [f for f in funcs if f[0] in ran]
    only = {int(a, 16) - base for a in arg("--only", "").split(",") if a}
    chosen, taken, called = [], set(), set()
    for start, size in funcs:
        if len(chosen) >= want:
            break
        if only and start not in only:
            continue
        if arg("--tables", "0") == "1" and not any(w & 0xFFFFFC1F == 0xD61F0000 for w in struct.unpack_from(f"<{size // 4}I", mod.image, start)):
            continue   # (only functions with a jump table)
        code, _why, callees = lifter.lift_function(start, size)
        # (no chosen function calls another: a difference is then the function's own, and every callee is the stub)
        if "RT_SETJMP" in code or start in called or start in callees or taken & set(callees):
            continue
        chosen.append((start, size, code, set(callees)))
        taken.add(start)
        called |= set(callees)
    chosen.sort()
    own = {a for a, _s, _c, _k in chosen}
    ext = set().union(*(k for _a, _s, _c, k in chosen)) - own
    decl = '#include "recomp.h"\n' + "".join(f"GuestFn f_{base + a:x};\n" for a in sorted(own | ext)) + "\n"
    table, harness = os.path.join(work, "table.c"), os.path.join(work, "calls.obj")
    write(table, decl + "void occt_stub(Cpu *c, u64 addr);\n"
          + "".join(f"void f_{base + a:x}(Cpu *c) {{ occt_stub(c, 0x{base + a:X}ull); }}\n" for a in sorted(ext))
          + "const struct RtFunc { u64 addr; GuestFn *fn; } rt_funcs[] = {\n"
          + "".join(f"    {{0x{base + a:X}ull, f_{base + a:x}}},\n" for a, _s, _c, _k in chosen)
          + f"}};\nconst u32 rt_func_count = {len(chosen)}, occt_plugin = {int(PLUGIN)};\n")
    cc.compile_one(os.path.join(os.path.dirname(os.path.abspath(__file__)), "occtest_calls.c"), harness)
    cc.compile_one(table, table[:-2] + ".obj")
    csrc, per = [], max(1, len(chosen) // (jobs * 3))
    for k in range(0, len(chosen), per):
        csrc.append(os.path.join(work, f"cc_{k // per:03d}.c"))
        write(csrc[-1], decl + "\n\n".join(c for _a, _s, c, _k in chosen[k:k + per]) + "\n")
    c_objs = cc.compile_many(csrc, jobs) + [table[:-2] + ".obj", harness]
    c_exe = cc.link(c_objs, os.path.join(work, "calls_c.exe"))
    c_again = cc.link(c_objs[::-1], os.path.join(work, "calls_c2.exe"))   # (the same code, laid out differently)
    obj = os.path.join(work, "calls_occ.obj")
    done, left, helpers, stats = emit(lifter, [(a, s) for a, s, _c, _k in chosen], obj)
    hfile, rest = os.path.join(work, "calls_helpers.c"), os.path.join(work, "calls_rest.c")
    write(hfile, occ.helpers_c(occ.module_tag(base), helpers))
    write(rest, decl + "\n\n".join(c for a, _s, c, _k in chosen if a in left) + "\n")
    o_exe = cc.link(cc.compile_many([hfile, rest], jobs) + [obj, table[:-2] + ".obj", harness], os.path.join(work, "calls_occ.exe"))
    print(f"{len(chosen):,} functions ({sum(1 for a in own if a in pads):,} with landing pads, {len(ext):,} stubbed callees), "
          f"{sum(s for _a, s, _c, _k in chosen) // 4:,} instructions; occ {len(done):,}, left {Counter(left.values()).most_common(4)}, "
          f"{len(helpers):,} helpers, {stats}")
    exes = [c_exe, o_exe, c_again]
    if ROUNDS:
        os.environ["SSBU_OCC_COUNT"] = "1"
        counting = os.path.join(work, "calls_cnt.obj")
        emit(lifter, [(a, s) for a, s, _c, _k in chosen], counting)
        del os.environ["SSBU_OCC_COUNT"]
        exes.append(cc.link([hfile[:-2] + ".obj", rest[:-2] + ".obj", counting, table[:-2] + ".obj", harness], os.path.join(work, "calls_cnt.exe")))
    isize = struct.calcsize(IN_FMT)
    recs = [struct.pack("<II", i, rng.choice((0, 0, 7, 40))) + rand_state(rng) for i in range(len(chosen)) for _ in range(states)]
    step = max(1, len(recs) // (jobs * 4))
    jobs_ = [(exes, image_path, base, b"".join(recs[k:k + step]), work, k) for k in range(0, len(recs), step)]
    assert all(len(r) == isize for r in recs[:1])
    kinds, bad, full, timed = Counter(), [], set(), []
    with Pool(jobs) as pool:
        for k, b, fu, ti in pool.imap_unordered(run_pair, jobs_):
            kinds.update(k)
            bad += b
            full |= fu
            timed += ti
    print(f"{len(recs):,} runs: " + ", ".join(f"{k} {v:,}" for k, v in kinds.most_common())
          + f"; functions with a complete run {len(full):,}")
    if timed:   # (--bench: cycles at best, the same runs; the callees' copies and the timer itself are in both)
        same = [t for t in timed if t[2]]
        tc, to = sum(t[1] for t in same), sum(t[2] for t in same)
        print(f"cycles: {len(same):,} runs, C {tc:,} occ {to:,} ({to / tc:.3f}x); calls {sum(t[4] for t in same):,}; instructions {sum(t[3] for t in same):,}; "
              f"occ slower in {sum(t[2] > t[1] * 1.05 + 5 for t in same):,}, faster in {sum(t[1] > t[2] * 1.05 + 5 for t in same):,}")
        with open(os.path.join(work, "bench.tsv"), "w") as f:
            f.writelines(f"{base + chosen[i][0]:x}\t{chosen[i][1] // 4}\t{a}\t{b}\t{k}\t{n}\n" for i, a, b, k, n in same)
    failing = Counter(i for i, _w in bad)
    print(f"DIFFERENT: {len(bad):,} runs in {len(failing):,} functions")
    for i, n in failing.most_common(int(arg("--show", "8"))):
        print(f"   f_{base + chosen[i][0]:x} ({chosen[i][1] // 4} insns, {n} runs): " + next(w for j, w in bad if j == i))
    return 1 if bad else 0


def main():
    if arg("--mode", "leaf") in ("calls", "words"):
        return calls_mode()
    nso, image_path = sys.argv[1], sys.argv[2]
    work = arg("--work")
    os.makedirs(work, exist_ok=True)
    want, states = int(arg("--functions", "1000")), int(arg("--states", "8"))
    jobs, max_insns = int(arg("--jobs", "8")), int(arg("--max-insns", "4000"))
    seed = int(arg("--seed", "5"))

    mod = Module(nso)
    found, sizes = discover(mod)
    funcs = [(a, sizes[a]) for a, s in found.items() if "eh" in s and 8 <= sizes[a] <= 4 * 1500]
    random.Random(seed).shuffle(funcs)
    lifter = Lifter(mod.image, set(found))
    chosen, with_tables = [], 0
    for start, size in funcs:
        if len(chosen) >= want:
            break
        words = struct.unpack_from(f"<{size // 4}I", mod.image, start)
        if not FT.is_leaf(words, start, size):
            continue
        has_br = any(w & 0xFFFFFC1F == 0xD61F0000 for w in words)
        if not has_br and len(chosen) - with_tables >= want * 2 // 3:
            continue
        code, why, callees = lifter.lift_function(start, size)
        if why or callees or "rt_lookup" in code or "could not be resolved" in code:
            continue
        with_tables += "switch (" in code
        chosen.append((start, size, code))
    print(f"{len(chosen):,} leaf functions selected ({with_tables:,} with jump tables) x {states} states")

    # the C path
    csrc = []
    for f0 in range(0, len(chosen), 400):
        p = os.path.join(work, f"c_{f0 // 400:03d}.c")
        write(p, '#include "recomp.h"\n\n' + "\n\n".join(code for _a, _s, code in chosen[f0:f0 + 400]) + "\n")
        csrc.append(p)
    table = os.path.join(work, "table.c")
    write(table, '#include "recomp.h"\n' + "".join(f"GuestFn f_{BASE + a:x};\n" for a, _s, _c in chosen)
          + "const struct RtFunc { u64 addr; GuestFn *fn; } rt_funcs[] = {\n"
          + "".join(f"    {{0x{BASE + a:X}ull, f_{BASE + a:x}}},\n" for a, _s, _c in chosen)
          + f"}};\nconst u32 rt_func_count = {len(chosen)};\n")
    stubs = os.path.join(work, "stubs.c")
    write(stubs, STUBS_LEAF)
    c_exe = build(work, "cpath", csrc + [table, stubs], [], jobs)

    # occ
    lifter2 = Lifter(mod.image, set(found))
    obj = os.path.join(work, "occ_000.obj")
    done, left, helpers, stats = emit(lifter2, [(a, s) for a, s, _c in chosen], obj)
    if left:
        print(f"left to the C path: {len(left)}: {Counter(left.values()).most_common(5)}")
    hfile = os.path.join(work, "occ_helpers.c")
    write(hfile, occ.helpers_c(occ.module_tag(lifter2.base), helpers))
    rest = [(a, s, c) for a, s, c in chosen if a in left]
    extra = []
    if rest:
        p = os.path.join(work, "occ_rest.c")
        write(p, '#include "recomp.h"\n\n' + "\n\n".join(c for _a, _s, c in rest) + "\n")
        extra.append(p)
    print(f"occ: {len(done):,} functions, {len(helpers):,} helpers, {os.path.getsize(obj):,} bytes object; {stats}")
    o_exe = build(work, "occpath", [hfile, table, stubs] + extra, [obj], jobs)

    scratch_path = os.path.join(work, "scratch.bin")
    with open(scratch_path, "wb") as f:
        f.write(FT.make_scratch())
    indexed = [(i, a) for i, (a, _s, _c) in enumerate(chosen)]
    step = max(1, len(indexed) // (jobs * 3))
    bad_any = False
    outs = {}
    for name, exe in (("C path", c_exe), ("occ", o_exe)):
        slices = [(indexed[i:i + step], states, 2000 + i, exe, scratch_path, work, max_insns)
                  for i in range(0, len(indexed), step)]
        ran, skipped, bad, nan_runs = Counter(), Counter(), [], Counter()
        with Pool(jobs, FT._init, (image_path,)) as pool:
            for r, s, b, nr in pool.imap_unordered(FT._run, slices):
                ran.update(r)
                skipped.update(s)
                bad += b
                nan_runs.update(nr)
        failing = sorted({i for i, _w in bad})
        outs[name] = (ran, bad)
        print(f"{name}: compared {sum(ran.values()):,} runs across {len(ran):,} functions; skipped "
              + (", ".join(f"{k} x{v:,}" for k, v in skipped.items()) or "none")
              + f"; functions with mismatches vs unicorn: {len(failing):,} (NaN-only runs {sum(nan_runs.values())})")
        for i in failing[:int(arg("--show", "5"))]:
            reasons = [w for j, w in bad if j == i]
            print(f"   f_{BASE + chosen[i][0]:x} ({chosen[i][1] // 4} insns): {reasons[0]}")
    cfail = {i for i, _w in outs["C path"][1]}
    ofail = {i for i, _w in outs["occ"][1]}
    only_occ = sorted(ofail - cfail)
    print(f"functions failing with occ but not with the C path: {len(only_occ)}")
    for i in only_occ[:int(arg("--show", "5"))]:
        reasons = [w for j, w in outs["occ"][1] if j == i]
        print(f"   f_{BASE + chosen[i][0]:x}: {reasons[0]}")
    return 1 if only_occ else 0


if __name__ == "__main__":
    sys.exit(main())
