#!/usr/bin/env python3
"""tools/vcache.py's work proved over every path: usage vcachecheck.py <dump folder> [--modules main,...|all] [--all 1] [--jobs 12] [--fault N]

For each function the pass changes (the hot list's: the ones clang makes; --all 1: every one), its statements are walked
from the entry over every way to a fixed point, with what may be true of each vector register there: its local and the
context are the same, only the local is right (written since), or only the context is (a call ran since). Reported:
a local read when the context is the right one; a call, exit, trap or setjmp reached with a local the context does not have;
one stored over the context's newer value, or read back over a newer local. And with the stores and reads back taken out
and the locals named as the context again, each statement must be the one the lifter wrote (rt_tbl and rt_ldst_*, which the
pass writes anew, only by the registers they name: tests/test_vcache.py runs those).
So this does not depend on what a run reaches; what clang makes of the C is tools/dev/occsweep.py --clang's to check.
--fault N: the pass's output spoilt first (1: a store left out, 2: a read back left out, 3: a register's store before an exit
left out), one place a function (which one goes by its address): how many are caught. Those not caught go to clang, with and
without the fault: the same machine code, and what was left out was for nothing (a register nobody uses again, a store of what
the context has); another, and the proof MISSED a fault. Exit code 0: nothing found (--fault: nothing missed)."""
import collections
import os
import re
import sys
from concurrent.futures import ProcessPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [os.path.join(HERE, ".."), HERE]


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


SAME, LOCAL, CONTEXT = 1, 2, 4   # (sets of them: what may be)
STORE, LOAD = r"c->v\[(\d+)\] = v_\1; ", r"v_(\d+) = c->v\[\1\]; "
TOKEN = re.compile(r"(?P<store>c->v\[(?P<s>\d+)\] = v_(?P=s); )|(?P<load>v_(?P<l>\d+) = c->v\[(?P=l)\]; )|(?P<ctx>c->v\[)"
                   r"|(?P<whole>\bv_(?P<w>\d+) = (?!=))|(?P<helper>\b(?:w[SD]l|ldv\d+l)\(&v_(?P<h>\d+))|(?P<local>\bv_(?P<r>\d+)\b)"
                   r"|(?P<pad>if \(lp_\) \{)|(?P<jmp>if \(!RT_SETJMP\(\*rt_setjmp\(c\)\)\) X\(0\) = 0; else \{)"
                   r"|(?P<gone>TAIL\(|\breturn\b|rt_trap\(c, )|(?P<call>\(c\);|rt_svc\(c, )|goto L_(?P<goto>[0-9a-f]+);")


def walk(name, body, out, used):
    """Every fault found in the pass's output `out` [(pc, statement, falls)], its marks still in it."""
    index, n = {pc: i for i, (pc, _s, _f) in enumerate(out)}, len(out)
    state = [None] * (n + 1)
    state[0] = {r: SAME for r in used}
    tokens = [list(TOKEN.finditer(s)) for _pc, s, _f in out]
    # (a call's right side is worked out before the register on its left is written: v_3 = f(v_3))
    faults, work = {}, [0]

    def reach(i, st):
        if i > n:
            return
        if state[i] is None:
            state[i] = dict(st)
            work.append(i)
            return
        new = {r: state[i][r] | st[r] for r in used}
        if new != state[i]:
            state[i] = new
            work.append(i)
    while work:
        i = work.pop()
        if i == n:
            continue
        pc, s, falls = out[i]
        st, wrote, alive = dict(state[i]), None, True

        def bad(what, r=None):
            faults.setdefault((i, what), f"{name} at {pc if pc is None else hex(pc)}: {what}{'' if r is None else f' v{r}'}: {s[:160]}")

        def end(m):   # (a write done: at the statement's end or its ';')
            nonlocal wrote
            if wrote is not None and (m is None or ";" in s[wrote[1]:m.start()]):
                st[wrote[0]] = LOCAL
                wrote = None
        skip = 0
        for m in tokens[i]:
            if m.start() < skip:
                continue
            end(m)
            k = m.lastgroup
            if m["store"]:
                r = int(m["s"])
                if st[r] & CONTEXT:
                    bad("stored over a newer context", r)
                st[r] = SAME
            elif m["load"]:
                r = int(m["l"])
                if st[r] & LOCAL:
                    bad("read back over a newer local", r)
                st[r] = SAME
            elif m["ctx"]:
                bad("the context's register named")
            elif m["whole"]:
                wrote = int(m["w"]), m.end()
            elif m["helper"]:
                wrote = int(m["h"]), m.end()   # (its arguments are read first: wSl(&v_0, v_0.f[0] + ...))
            elif m["local"]:
                r = int(m["r"])
                if st[r] & CONTEXT:
                    bad("read when a call may have changed it", r)
                if re.match(r"\.\w+\[[^\]]*\] *(?:[-+*/%&|^]|<<|>>)?=(?!=)", s[m.end():m.end() + 40]) or re.search(r"memcpy\((?:&)?$", s[max(0, m.start() - 8):m.start()]):
                    st[r] = LOCAL
            elif m["jmp"] or m["gone"] or m["call"]:
                for r in used:
                    if st[r] & LOCAL:
                        bad("a call or exit with a value the context lacks", r)
                if m["gone"]:
                    if "if (" not in s[:m.start()] and m["gone"] != "rt_trap(c, ":
                        alive = False
                elif m["call"]:
                    st = {r: CONTEXT for r in used}
                elif m["jmp"]:   # (the first return: nothing changed; the second: anything, read back in the else)
                    rest = s[m.end():]
                    back = {int(x[1]) for x in re.finditer(LOAD, rest[:rest.index("}")])}
                    st = {r: st[r] | (SAME if r in back else CONTEXT) for r in used}
                    skip = m.end() + rest.index("}")
            elif m["pad"]:   # (the exception's way: whatever the callee did; then the way on without it)
                kept, st = st, {r: CONTEXT for r in used}
                rest = s[m.end():]
                inner = rest[:rest.index("goto L_")]
                for x in re.finditer(LOAD, inner):
                    st[int(x[1])] = SAME
                t = re.search(r"goto L_([0-9a-f]+);", rest)
                reach(index[int(t[1], 16)], st)
                st = kept
                end(None)
                break
            elif m["goto"]:
                t = int(m["goto"], 16)
                if t in index:
                    reach(index[t], st)
            del k
        end(None)
        if falls and alive:
            reach(i + 1, st)
    return list(faults.values())


def undone(s):
    """The statement with the pass's stores and reads back taken out and the context named again."""
    s = re.sub(STORE, "", s)
    s = re.sub(LOAD, "", s)
    s = re.sub(r"\bw([SD])l\(&v_(\d+), ", r"w\1(c, \2, ", s)
    s = re.sub(r"\b(ldv|stv)(\d+)l\(&v_(\d+), ", r"\1\2(c, \3, ", s)
    return re.sub(r"\bv_(\d+)\b", r"c->v[\1]", s)


def spoil(out, kind, which):
    places = []
    for i, (pc, s, falls) in enumerate(out):
        if kind == 1 and "@S@" in s or kind == 3 and "@X@" in s:
            t = re.sub(STORE, "", s, count=1)
        elif kind == 2:
            t = re.sub(LOAD, "", s, count=1)
        else:
            continue
        if t != s:
            places.append((i, (pc, t, falls)))
    if not places:
        return None
    i, new = places[which * 0x9E3779B1 % 2**32 % len(places)]
    return out[:i] + [new] + out[i + 1:]


def by_clang(some, folder, n):
    """Of functions [(where, C, C with the fault, callees)], those clang makes other machine code of with the fault."""
    import subprocess
    import cc
    import vcache
    names, made = sorted({c for s in some for c in s[3]}), []
    for k in (1, 2):
        path = os.path.join(folder, f"f{n:04d}_{k}")
        with open(path + ".c", "w", encoding="utf-8") as f:
            f.write('#include "recomp.h"\n' + vcache.PRELUDE + "".join(f"GuestFn {c};\n" for c in names) + "\n".join(s[k] for s in some))
        r = subprocess.run([cc.CLANG, "/c", "/O2", *cc.CFLAGS, *cc.STORE_MARKS, "/FA", "/Fa" + path + ".asm", path + ".c", "/Fo" + path + ".obj"], capture_output=True, text=True)
        if r.returncode:
            raise SystemExit(r.stdout + r.stderr)
        text = open(path + ".asm", encoding="utf-8", errors="replace").read()
        made.append({m[1]: m[0] for m in re.finditer(r"^(f_[0-9a-f]+):.*?^\s*\.seh_endproc", text, re.M | re.S)})
    out = []
    for s in some:
        name = re.search(r"void (f_[0-9a-f]+)\(Cpu \*c\) \{", s[1])[1]
        if made[0][name] != made[1][name]:
            out.append(s[0])
    return out


def part(job):
    """One lot of functions. (A process does several: the generator is put back as it was, or the next lot's functions would
    have this lot's last fault in them too.)"""
    import lift
    import vcache
    was = lift.VCACHE, lift.ICACHE, vcache.apply
    try:
        return lot(job)
    finally:
        lift.VCACHE, lift.ICACHE, vcache.apply = was


def lot(job):
    path, name, base, dump, offsets, fault = job
    sys.argv = ["vcachecheck.py", dump, "--work", os.path.join(os.environ["TEMP"], "vcachecheck")]
    import lift
    import occsweep
    import vcache

    class Every(set):
        def __contains__(self, _):
            return False
    s = occsweep.Sweep(path, None, base, os.path.join(os.environ["TEMP"], "vcachecheck", str(os.getpid())), Every(), 1)
    lift.VCACHE, lift.ICACHE = 1, True
    seen, size, unseen = {}, dict(s.funcs), []
    real = vcache.apply

    def watch(body, *a, **k):
        r = real(body, *a, **k)
        seen["it"] = body, r
        if seen.get("spoil") and r is not None:
            seen["it"] = body, (r[0], spoil(r[1], fault, seen["spoil"]))
            return seen["it"][1] if seen["it"][1][1] is not None else r
        return r
    vcache.apply = watch
    c = collections.Counter()
    said = []
    for a in offsets:
        if a not in size:
            continue
        seen.clear()
        s.lifter.lift_function(a, size[a])
        c["functions"] += 1
        c["instructions"] += size[a] // 4
        if not seen or seen["it"][1] is None:
            continue
        body, (decl, out) = seen["it"]
        used = {int(x) for x in re.findall(r"v_(\d+) = c->v\[\1\]", " ".join(decl))}
        c["with vector locals"] += 1
        c["their instructions"] += size[a] // 4
        where = f"{name} {base + a:x}"
        if fault:
            good = s.lifter.lift_function(a, size[a])
            seen["spoil"] = base + a
            bad = s.lifter.lift_function(a, size[a])
            out = seen["it"][1][1]
            if out is None:
                continue
            c["spoilt"] += 1
            if walk(where, body, out, used):
                c["caught"] += 1
            else:
                unseen.append((where, good[0], bad[0], [f"f_{base + x:x}" for x in good[2] | {a}]))
            continue
        found = walk(where, body, out, used)
        for (pc, was, _f), (_pc, now, _g) in zip(body, out):
            if "rt_tbl(" in was or "rt_ldst_" in was:
                c["structure statements"] += 1
            elif undone(now).split() != re.sub(r"\bR([SD])\((\d+)\)", lambda m: f"c->v[{m[2]}].{'f' if m[1] == 'S' else 'g'}[0]", was).split():
                found.append(f"{where} at {pc}: another statement: {was[:120]} -> {now[:160]}")
        c["wrong"] += bool(found)
        c["statements"] += len(out)
        said += found[:3]
    return name, c, said, unseen


def main():
    dump, fault, jobs = sys.argv[1], int(arg("--fault", "0")), int(arg("--jobs", "12"))
    import coldcode
    import modcache
    import occ_build
    import recomp
    bases = {r[0]: int(r[1], 16) for r in modcache.read_bases(os.path.join(dump, "nro", "bases.txt"))}
    hot, want, todo = coldcode._load(occ_build.HOT), arg("--modules", "all").split(","), []
    for name, e in hot.items():
        path = os.path.join(dump, "exefs", name)
        plugin = not os.path.exists(path) and not name.startswith("lua2cpp_")
        path = path if os.path.exists(path) else os.path.join(dump, "nro", name + ".nro")
        if plugin or ("all" not in want and name not in want):   # (a plugin: no register cache, so not this one either)
            continue
        offsets = sorted(e[2])
        if arg("--all") == "1":
            from nso import Module
            offsets = [a for a, _z in recomp.functions(Module(path))[1]]
        base = recomp.MODULES.get(name) or bases[name]
        for k in range(0, len(offsets), 700 if arg("--all") != "1" else 6000):
            todo.append((path, name, base, dump, offsets[k:k + (700 if arg("--all") != "1" else 6000)], fault))
    total, said, unseen = collections.Counter(), [], []
    with ProcessPoolExecutor(jobs) as pool:
        for _name, c, s, u in pool.map(part, sorted(todo, key=lambda t: -len(t[4]))):
            total += c
            said += s
            unseen += u
    print("\n".join(said[:20]))
    print(", ".join(f"{k} {v:,}" for k, v in total.items()) + f"; WRONG {total['wrong']:,} functions")
    if fault:
        import tempfile
        from concurrent.futures import ThreadPoolExecutor
        folder = tempfile.mkdtemp(prefix="vcachecheck")
        parts = [unseen[k::max(1, len(unseen) // 12)] for k in range(max(1, len(unseen) // 12))] if unseen else []
        with ThreadPoolExecutor(jobs) as pool:
            missed = [w for r in pool.map(lambda p: by_clang(p[1], folder, p[0]), enumerate(parts)) for w in r]
        print(f"not caught: {len(unseen):,}; clang makes the same machine code with and without the fault in {len(unseen) - len(missed):,}; MISSED {len(missed):,} {missed[:8]}")
        return 1 if missed else 0
    return 1 if total["wrong"] else 0


if __name__ == "__main__":
    sys.exit(main())
