#!/usr/bin/env python3
"""Where today's macOS build (clang -O2) gives another NaN than the guest: the hot functions of a dump's module that hold
floating-point arithmetic, against our compiler's code (exact), and the same with some instructions as themselves (nan_ops.py).

  occarm_nan.py [<module>] [--states N] [--hot 0|1] [--only <offset>] [--out <dir>] [--variants today,three,sign,all,checked] [--time]

today: as released. three, sign, all: nan_ops.SETS. checked: RT_EXACT_NAN=1, recomp.h's own. A run that differs counts as a
"value" when both came to the same end; else (one stops at a wild address in a load whose result nothing uses, which clang
drops) it is counted apart."""
import json
import math
import os
import re
import struct
import subprocess
import sys
import time
from collections import Counter, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import occarm as bench  # noqa: E402
import occarm_game as game  # noqa: E402
import nan_ops  # noqa: E402
import occ  # noqa: E402


def timed(s, out, name, states, variants, rounds=5):
    """How much longer the functions take, a variant after the other, `rounds` times over (it is a laptop without a fan);
    today twice, for what is noise."""
    variants = ["today", *variants]
    exes = [bench.build(s, os.path.join(out, f"{name}-{v}"), today=True, exact=None if v == "today" else v)["exe"] for v in variants]
    best = [{} for _ in exes]
    for r in range(rounds):
        for i in (range(len(exes)) if r % 2 else reversed(range(len(exes)))):
            path = f"{exes[i]}.time"
            subprocess.run([exes[i], str(states), "0", "0", "1", os.devnull], env={**os.environ, "TIME": path}, stdout=subprocess.DEVNULL, check=True)
            with open(path) as f:
                for a, st, ns in map(str.split, f):
                    k = a, int(st)
                    best[i][k] = min(best[i].get(k, 1e18), float(ns))
    keys = [k for k in best[0] if all(k in b for b in best)]
    each = defaultdict(list)
    for k in keys:
        each[k[0]].append(k)
    print(f"  {len(keys):,} runs that return, of {len(each):,} functions; {sum(best[0][k] for k in keys) / len(keys):.0f} ns each")
    for v, b in list(zip(variants, best))[1:]:
        ratio = {a: sum(b[k] for k in ks) / sum(best[0][k] for k in ks) for a, ks in each.items()}
        order = sorted(ratio.values())
        mean = math.exp(sum(map(math.log, order)) / len(order))
        worst = sorted(ratio.items(), key=lambda t: -t[1])[:4]
        print(f"  {v:8} total {sum(b[k] for k in keys) / sum(best[0][k] for k in keys):.4f}, a function {mean:.4f} (mean) {order[len(order) // 2]:.4f} (middle), "
              f"10 % {order[len(order) // 10]:.3f}, 90 % {order[len(order) * 9 // 10]:.3f}, worst " + ", ".join(f"{a} {x:.2f}" for a, x in worst))


def main():
    name = sys.argv[1] if len(sys.argv) > 1 and not sys.argv[1].startswith("-") else "main"
    out, states = os.path.abspath(bench.option("--out", os.path.join(game.OUT, "nan"))), bench.option("--states", 120)
    os.environ.setdefault("SSBU_OCC", "1")
    s, _whole = game.module_sample(name)
    ours, L = {a for a, _ in s.funcs}, s.lifter()
    every = s.every
    kinds = {}
    for a, z in every:
        c = Counter(g[0] for g in map(nan_ops.decode, struct.unpack_from(f"<{z // 4}I", s.img, a)) if g)
        if c:
            kinds[a] = c
    hot = bench.option("--hot", 1)
    s.funcs = [(a, z) for a, z in every if a in kinds and (a not in ours) == bool(hot) and not occ.eligible(L, a, z)]
    if "--only" in sys.argv:
        s.funcs = [f for f in s.funcs if f[0] == int(bench.option("--only", ""), 16)]
    if not hot:
        s.funcs = s.funcs[bench.option("--part", 0)::bench.option("--parts", 1)]
    three = [a for a, _ in s.funcs if nan_ops.THREE & kinds[a].keys()]
    print(f"{name}: {len(s.funcs):,} functions with such arithmetic, {sum(z for _, z in s.funcs) // 4:,} instructions; "
          f"{len(three):,} with fnmul, fmla or fmls", flush=True)
    if "--time" in sys.argv:
        return timed(s, out, f"{name}-{hot}", bench.option("--states", 6), bench.option("--variants", "today,three,sign,all,checked").split(","))
    os.environ["SHOW"], found = "1000000", {}
    for v in bench.option("--variants", "today,three,sign,all,checked").split(","):
        t0 = time.time()
        b = bench.build(s, os.path.join(out, f"{name}-{hot}-{v}"), today=True, exact=None if v == "today" else v)
        total, how, lines, _marks = bench.run(b, states, 0)
        value, other = defaultdict(int), defaultdict(int)
        for x in lines:
            m = re.match(r"DIFF ([0-9a-f]+) .*?: (\w+)/(\w+) ", x)
            (value if m[2] == m[3] else other)[int(m[1], 16) - s.base] += 1
        found[v] = {f"{a:x}": n for a, n in value.items()}
        inside = sum(a in three for a in value)
        print(f"  {v:8} {total['same']:,} runs the same, {total['cut']:,} cut short; another value: {sum(value.values()):,} runs in {len(value):,} functions "
              f"({inside:,} of them with one of the three); only an unused load: {sum(other.values()):,} in {len(other):,}; {time.time() - t0:.0f} s", flush=True)
    with open(os.path.join(out, f"{name}-{hot}.json"), "w") as f:
        json.dump({"found": found, "kinds": {f"{a:x}": dict(kinds[a]) for a, _ in s.funcs}}, f)


if __name__ == "__main__":
    main()
