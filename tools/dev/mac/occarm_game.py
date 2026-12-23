#!/usr/bin/env python3
"""occarm.py's comparison on the modules of a game dump (dump/exefs, dump/nro beside this tools/ folder): the functions the macOS
build gives our own compiler, set up as the build sets them up, a part at a time.

  occarm_game.py <module> [--part N] [--size N] [--states N] [--each N] [--only <file>] [--out <dir>] [--keep]
  occarm_game.py report [--out <dir>]

  --size   instructions a part (default 130,000); --part: which (default 0)
  --only   a JSON file {module: [function offsets]}: only these (the game's modules hold many copies of the same functions)
  --out    where each part's result goes, <module>-<part>.json: {functions, instructions, ended, stopped, runs, different,
           unreached}. It names addresses of the game's code: never into the repository.

A module with a function that differs, or an instruction that computes and no run reached: `report` lists them."""
import glob
import json
import os
import shutil
import struct
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import occarm as bench  # noqa: E402
import occarm_programs as programs  # noqa: E402
import gen_mac  # noqa: E402,F401  (the macOS split)
import occ  # noqa: E402
import occ_build  # noqa: E402
import recomp as rc  # noqa: E402

OUT = os.path.join(rc.ROOT, "build", "occ", "game")


def loaded(mod, base):
    """The module's memory as the loader leaves it, less what other modules are: a symbol's slot holds a pointer to made-up
    memory (occarm.c ARENA)."""
    img, bound = bytearray(mod.image), 0
    for off, kind, sym, addend in mod.relocs:
        if kind == 1027:
            struct.pack_into("<Q", img, off, base + addend)
        elif kind in (257, 1025, 1026):
            value = mod.symbols[sym][1]
            bound += 1
            struct.pack_into("<Q", img, off, base + value + addend if value else 0x2000000000 + 0x1000 * (bound % 60))
    return bytes(img)


class Caught(Exception):
    pass


def module_sample(name, only=None):
    """(the module's Sample, how many of its instructions go to our compiler): what recomp.py's _build hands its processes, caught there."""
    paths = rc.module_paths(os.path.join(rc.ROOT, "dump", "exefs"))
    path = paths[name]
    boot = {n: rc.boot_module(paths[n]) for n in rc.BOOT_MODULES}
    imports = rc.kept_imports(boot, rc.module_fingerprints(boot))
    mod = boot.get(name) or rc.Module(path)
    caught = []

    class Here:
        def __init__(self, _jobs, _init, args):
            caught.append(args)
            raise Caught
    was, rc._Here = rc._Here, Here
    scratch = os.path.join(rc.ROOT, "build", "occ", f"caught-{name}-{os.getpid()}")
    try:
        rc.build(path, scratch, 1, 40000, imports, mod)
    except Caught:
        pass
    finally:
        rc._Here = was
        shutil.rmtree(scratch, ignore_errors=True)
    image, entries, base, forward, setjmp, pads, callees, callers, slots, patches, inline = caught[0][:11]
    with open(image, "rb") as f:
        img = f.read()
    funcs = rc.functions(mod)[1]
    how = dict(forward=forward, setjmp=setjmp, pads=pads, exact_callees=callees, exact_callers=callers, hookable=slots, patches=patches, inline=inline)
    s = programs.Sample(img, funcs, base, entries, {a for a, _ in funcs}, loaded(mod, base), **how)
    s.every = funcs
    ours, L = occ_build.chosen(name, path, funcs, lambda *a: None), s.lifter()
    s.funcs = [(a, z) for a, z in funcs if a in ours and not occ.eligible(L, a, z)]
    whole = sum(z for _a, z in s.funcs) // 4
    if only is not None:
        s.funcs = [f for f in s.funcs if f[0] in only]
    return s, whole


def split(funcs, size):
    parts, count = [[]], 0
    for a, z in funcs:
        if parts[-1] and count + z // 4 > size:
            parts.append([])
            count = 0
        parts[-1].append((a, z))
        count += z // 4
    return parts


def report(out):
    totals, bad, missed = {}, [], {}
    for path in sorted(glob.glob(os.path.join(out, "*-*.json"))):
        with open(path, encoding="utf-8") as f:
            r = json.load(f)
        t = totals.setdefault(r["module"], [0] * 6)
        for i, k in enumerate(("functions", "instructions", "ended", "stopped", "same", "cut")):
            t[i] += r[k]
        bad += [(r["module"], x) for x in r["different"]]
        missed.setdefault(r["module"], {}).update(r["unreached"])
    for name, (n, insns, ended, stopped, same, cut) in totals.items():
        m = missed[name]
        print(f"{name}: {n:,} functions, {insns:,} instructions, {100 * ended / insns:.2f} % compared to the end, {100 * stopped / insns:.2f} % to an end "
              f"or a stop; {same:,} runs the same, {cut:,} cut short; {sum(m.values()):,} computing instructions not reached, in {len(m):,} functions")
    al = [sum(t[i] for t in totals.values()) for i in range(6)]
    print(f"{len(totals)} modules: {al[0]:,} functions, {al[1]:,} instructions, {100 * al[2] / max(1, al[1]):.2f} % / {100 * al[3] / max(1, al[1]):.2f} %; "
          f"{al[4]:,} runs the same; {len(bad)} functions differ; {sum(len(m) for m in missed.values()):,} functions with something not reached")
    for name, x in bad[:20]:
        print("  DIFFERENT", name, x)


def main():
    out = os.path.abspath(bench.option("--out", OUT))
    os.makedirs(out, exist_ok=True)
    if len(sys.argv) < 2 or sys.argv[1].startswith("-"):
        sys.exit(__doc__)
    if sys.argv[1] == "report":
        return report(out)
    os.environ.setdefault(gen_mac.VAR, "1")
    name, part, size = sys.argv[1], bench.option("--part", 0), bench.option("--size", 130000)
    only = None
    if "--only" in sys.argv:
        with open(bench.option("--only", "")) as f:
            only = set(json.load(f).get(name, []))
    t0 = time.time()
    s, whole = module_sample(name, only)
    parts = split(s.funcs, size)
    s.funcs = parts[part]
    work = os.path.join(out, f"work-{name}-{part}")
    t1 = time.time()
    b = bench.build(s, work)
    t2 = time.time()
    got = bench.run(b, bench.option("--states", 4), bench.option("--each", 2))
    got = bench.merge(got, bench.run(b, 24, 24, got[3]))
    got = bench.merge(got, bench.run(bench.build(s, work, stops=True), 6, 4))
    bench.report(f"{name} {part + 1}/{len(parts)}", b, got, time.time() - t2, lambda x: print(x, flush=True))
    marks, missed = got[3], bench.unreached(b, got[3])
    r = {"module": name, "part": part, "parts": len(parts), "functions": len(b["done"]), "instructions": len(marks), "whole": whole,
         "ended": sum(m & 1 for m in marks), "stopped": sum(m > 0 for m in marks), "same": got[0]["same"], "cut": got[0]["cut"],
         "different": got[2], "left": {f"{a:x}": why for a, why in b["left"].items()},
         "unreached": {f"{a:x}": n for a, m in missed.items() for n in [sum(not bench.moves(w) for _pc, w in m)] if n}}
    with open(os.path.join(out, f"{name}-{part}.json"), "w", encoding="utf-8") as f:
        json.dump(r, f)
    print(f"  set up {t1 - t0:.1f} s, built {t2 - t1:.1f} s, run {time.time() - t2:.1f} s", flush=True)
    if "--keep" not in sys.argv and not got[0]["wrong"]:
        shutil.rmtree(work)
    return not got[0]["wrong"]


if __name__ == "__main__":
    sys.exit(0 if main() in (True, None) else 1)
