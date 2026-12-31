#!/usr/bin/env python3
"""Where Windows' result of a floating-point or SIMD instruction is not the plain Arm instruction's, and which side a Mac is on.

Windows is the reference: a Mac plays against it, and one bit is a desync. The lifter's C for single instructions is built as
Windows builds it (x86-64, RT_EXACT_NAN 1; AVX2 and FMA, and the x86-64-v2 of older processors) and run here by Rosetta, on the
same made-up registers as the Mac's: the C as the Mac's clang builds it (-O2, the hot functions') and tools/mac/occ_arm.c's code.

  occx86.py [--seed N] [--count N] [--states N] [--work <dir>] [--o0] [--raw]
     --o0: the C of both at -O0 too
     --raw: x86's own NaNs as well, runtime/recomp.h's corrections off: every instruction the two processors do not agree on

Prints, an instruction a line, those where any two differ, with an example. (A Windows build's cold functions are made by
tools/occ_opt.c, which tools/dev/occcheck.py compares with the C.)"""
import json
import os
import re
import struct
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import occarm as bench  # noqa: E402
import occarm_programs as programs  # noqa: E402
import lift  # noqa: E402
import occ_arm  # noqa: E402
import toolchain as tc  # noqa: E402

COMMON = ["-isysroot", tc.SDK, "-w", "-I", tc.RUNTIME, "-fno-strict-aliasing", "-ffp-contract=off"]
X86 = ["-target", "x86_64-apple-macos14", *COMMON]
ARM = ["-target", "arm64-apple-macos14", *COMMON]
SIDES = {"windows": [*X86, "-O2", "-mavx2", "-mfma", "-mbmi", "-mbmi2", "-mlzcnt", "-mno-movbe", "-mno-f16c"],
         "windows-v2": [*X86, "-O2", "-march=x86-64-v2"],
         "mac": [*ARM, "-O2", "-mcpu=apple-m1", "-fno-stack-protector"]}
O0 = {"windows-O0": [*X86, "-O0", "-mavx2", "-mfma", "-mno-f16c"], "mac-O0": [*ARM, "-O0", "-mcpu=apple-m1"]}

RAW = {"x86-raw": [*SIDES["windows"], "-DRT_EXACT_NAN=0"]}


def simd(w):
    return (w >> 25 & 7) == 7


def build(sample, rows, work, sides):
    """{side: its program}."""
    bench.write(os.path.join(work, "rows.c"), '#include "recomp.h"\ntypedef struct { u32 w; GuestFn *g; } Row;\n'
                + "".join(f"GuestFn g_{programs.BASE + a:x};\n" for a, _w, _c in rows) + f"const u32 nrows = {len(rows)};\nconst Row rows[] = {{\n"
                + "".join(f"{{{w}u, g_{programs.BASE + a:x}}},\n" for a, w, _c in rows) + "};\n")
    with open(os.path.join(HERE, "occx86.c")) as f:
        bench.write(os.path.join(work, "main.c"), f.read())
    parts = [rows[i:i + 1000] for i in range(0, len(rows), 1000)]
    for i, part in enumerate(parts):
        bench.write(os.path.join(work, f"p{i}.c"), '#include "recomp.h"\n' + "\n".join(c for _a, _w, c in part) + "\n")
    jobs = {}
    for side, flags in sides.items():
        for name in ["main", "rows"] + [f"p{i}" for i in range(len(parts))]:
            some = flags if name[0] == "p" else [f for f in flags if f != "-O0"] + ["-O1"]
            jobs[side, name] = [tc.CLANG, "-c", *some, os.path.join(work, name + ".c"), "-o", os.path.join(work, f"{side}-{name}.o")]

    def one(cmd):
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode:
            raise SystemExit(r.stderr[:3000])
    with ThreadPoolExecutor(6) as pool:
        list(pool.map(one, jobs.values()))
    exes = {}
    for side, flags in sides.items():
        exes[side] = os.path.join(work, side)
        one([tc.CLANG, *flags[:4], *[c[-1] for (s, _n), c in jobs.items() if s == side], "-o", exes[side]])
    left = {}
    if "mac" in sides:
        some = {a for a, _w, _c in rows}
        done, left, _m, _s = occ_arm.Module(sample.lifter(), [f for f in sample.funcs if f[0] in some], some).compile(os.path.join(work, "ours.o"), "g_")
        # (what ours leaves is clang's on a Mac: the same C)
        rest = [c for a, _w, c in rows if a in left]
        bench.write(os.path.join(work, "left.c"), '#include "recomp.h"\n' + "\n".join(rest) + "\n")
        one([tc.CLANG, "-c", *SIDES["mac"], os.path.join(work, "left.c"), "-o", os.path.join(work, "left.o")])
        exes["ours"] = os.path.join(work, "ours")
        one([tc.CLANG, *ARM[:4], *[jobs["mac", n][-1] for n in ("main", "rows")], os.path.join(work, "left.o"), os.path.join(work, "ours.o"), "-o", exes["ours"]])
    return exes, left


def main():
    import capstone
    seed, count, states = bench.option("--seed", 1), bench.option("--count", 60), bench.option("--states", 400)
    work = os.path.join(os.path.abspath(bench.option("--work", bench.WORK)), f"x86-{seed}")
    os.makedirs(work, exist_ok=True)
    sample = programs.sample("words", seed, count)
    lift.REGCACHE = lift.VCACHE = lift.ICACHE = False
    L, rows = sample.lifter(), []
    for a, size in sample.funcs:
        w, = struct.unpack_from("<I", sample.img, a)
        if size == 8 and simd(w):
            code, why, callees = L.lift_function(a, size)
            if not why and not callees:
                rows.append((a, w, re.sub(r"(?m)^void f_", "void g_", code)))
    sides = {**SIDES, **(O0 if "--o0" in sys.argv else {}), **(RAW if "--raw" in sys.argv else {})}
    exes, left = build(sample, rows, work, sides)

    def go(side):
        path = os.path.join(work, side + ".bin")
        subprocess.run([exes[side], path, str(states)], check=True)
        with open(path, "rb") as f:
            return f.read()
    with ThreadPoolExecutor(3) as pool:
        got = dict(zip(exes, pool.map(go, exes)))
    md = capstone.Cs(capstone.CS_ARCH_ARM64, capstone.CS_MODE_ARM)
    found, runs = {}, len(rows) * states
    for i, (a, w, _c) in enumerate(rows):
        mine = {s: got[s][8 * states * i:8 * states * (i + 1)] for s in exes}
        for side in exes:
            if side != "windows" and mine[side] != mine["windows"]:
                n = [k for k in range(states) if mine[side][8 * k:8 * k + 8] != mine["windows"][8 * k:8 * k + 8]]
                ins = next(md.disasm(struct.pack("<I", w), 0), None)
                name = f"{ins.mnemonic} {re.sub(r'(?<![a-z0-9])([vsdhbqxw])[0-9]+', r'\1', ins.op_str)}" if ins else f"{w:08x}"
                e = found.setdefault(name, {})
                e.setdefault(side, []).append((i, n[0], len(n), w))
    print(f"{len(rows):,} instructions, {states} runs each ({runs:,} a side), {len(left)} of them left to clang by ours; "
          f"{len(found)} forms where a side is not as Windows")
    for side in exes:
        if side != "windows":
            print(f"  {side}: {sum(got[side][8 * k:8 * k + 8] != got['windows'][8 * k:8 * k + 8] for k in range(runs)):,} runs, "
                  f"{sum(side in e for e in found.values())} forms")
    if "--raw" in sys.argv:
        tried = {ins.mnemonic for _a, w, _c in rows for ins in md.disasm(struct.pack("<I", w), 0)}
        print(f"  {len(tried)} instructions tried: " + " ".join(sorted(tried)))
        raw = sorted({n.split()[0] for n, e in found.items() if "x86-raw" in e})
        print(f"  {len(raw)} of them make another NaN on x86 as it is: " + " ".join(raw))
        found = {n: {s: v for s, v in e.items() if s != "x86-raw"} for n, e in found.items() if set(e) != {"x86-raw"}}
    for name, e in sorted(found.items()):
        print(f"{name}: " + ", ".join(f"{s} {sum(x[2] for x in v)}/{len(v) * states}" for s, v in e.items()))
        i, s, _n, w = next(iter(e.values()))[0]
        for side in ["windows", *e]:
            r = subprocess.run([exes[side], "show", "0", str(i), str(s)], capture_output=True, text=True)
            print(f"      {w:08x} {side:>10}: {r.stdout.strip()}")
    with open(os.path.join(work, "found.json"), "w") as f:
        json.dump(found, f)
    return not found


if __name__ == "__main__":
    sys.exit(0 if main() else 1)
