"""The hot list (tools/coverage/13.0.5_hot.txt, tools/occ_build.py) from counters of the running game (occcount.py).

    python tools/dev/occhot.py <list> <share> <counts.tsv>...
    python tools/dev/occhot.py <list> <share> --plugins <tree with dump/> <counts.tsv>...
    python tools/dev/occhot.py <list> <clang seconds> --cost <functions.tsv>

Each counts file is one stretch of play; a function's weight in it is its part of the instructions the stretch ran
(outside the loops that only wait: --skip <address>,...). The hot functions are, for each stretch, the heaviest ones
that together make <share> of it (0.99: 99 %), so that a stretch of few instructions (one fighter) counts as much as a
busy one. A script module none of whose functions was counted (a fighter the runs did not have) gets the functions that
are copies of another fighter's hot ones: the same instructions but for the addresses in them. Run in an install (dump/exefs, dump/nro) whose module addresses are those of the counted build.
--plugins: only the lines of the five standard plugins, the others kept as they are. Their counts are of fights in a build
with the plugins counted (SSBU_OCC=all SSBU_OCC_COUNT=1 for them), and hot is every function that ran in the time measured,
however little, and those that make <share> of what the plugins ran since the game started (its boot and menus).
--cost: the functions that save the most time of a frame for each second of clang, until <clang seconds> of work are full.
functions.tsv, a line a function that ran: its address, the most instructions a frame it ran in any half second of the
counted fights, clang's milliseconds for it, 1 if it stays on clang whatever it costs. A function's lines not in the file
stay as the list has them. This is how the list in the repo was made (its head)."""
import hashlib
import json
import os
import struct
import sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import recomp  # noqa: E402
from funcs import discover  # noqa: E402

def shape(words):
    """A function's instructions without the addresses in them (branches to other functions, adrp and the offsets that go
    with it, literals)."""
    out = []
    for w in words:
        if w & 0x7C000000 == 0x14000000:     # b, bl
            w &= 0xFC000000
        elif w & 0x1F000000 == 0x10000000:   # adr, adrp
            w &= 0x9F00001F
        elif w & 0x7F800000 == 0x11000000 or w & 0x3B000000 == 0x39000000:   # add immediate, load / store with an offset
            w &= ~0x3FFC00
        out.append(w)
    return hash(tuple(out))


def shapes(path):
    """{offset: shape} of a module's functions of 8 instructions or more."""
    mod = recomp.Module(path)
    found, sizes = discover(mod)
    return {a: shape(struct.unpack_from(f"<{sizes[a] // 4}I", mod.image, a)) for a in found if sizes.get(a, 0) >= 32}


HEAD = """# The functions that take the time of fights, rollback and online play in 13.0.5: compiled by clang at /O2, the
# others by our own compiler (tools/occ_build.py, SSBU_OCC=1). A line a module: its name, its file's SHA-256, the
# offsets (hex, from the module's start) of its hot functions; a module with none goes to our compiler whole.
# Counted half second by half second in 116 fights (every fighter, the three Miis, every normal and special the runs
# reached, items on; tools/dev/occcount.py) and chosen by tools/dev/occhot.py --cost 600: the most time of a frame
# saved for each second of clang. On clang whatever they cost: the functions that ran 10,000 instructions a frame, those
# of moves no run reached, copies of a hot function that no run counted, and two that occsweep.py did not finish.
# Addresses only, no game content. The five standard plugins (--plugins): every function that ran in a counted fight, and
# those that take their time from the boot to it. A plugin that is not here, or another version of one, stays on clang.
"""


def plugins(out, share, tree, files):
    import modcache
    dump = os.path.join(tree, "dump")
    bases = sorted((int(r[1], 16), r[0]) for r in modcache.read_bases(os.path.join(dump, "nro", "bases.txt")))
    with open(os.path.join(dump, "skyline", "plugins.json"), encoding="utf-8") as f:   # (recomp.standard_plugins, of this tree)
        of = {r["module"]: set() for r in json.load(f).values()}
    for path in files:
        with open(path) as f:
            rows = [(int(p[4]), int(p[2]), int(p[0], 16)) for p in (line.split("\t") for line in f)]
        rows = sorted((r for r in rows if max(x for x in bases if x[0] <= r[2])[1] in of), reverse=True)
        total, run, fight, boot = sum(r[0] for r in rows), 0, 0, 0
        for since, now, a in rows:
            early = run < share * total
            run += since
            if now or early:
                b, n = max(x for x in bases if x[0] <= a)
                of[n].add(a - b)
            fight, boot = fight + (now > 0), boot + early
        print(f"{os.path.basename(path)}: {len(rows):,} functions ran, {fight:,} in the time measured ({sum(r[1] for r in rows):,} instructions); "
              f"{boot:,} make {share:.2%} of the {total:,} instructions since the start")
    with open(out, encoding="ascii") as f:
        lines = [line for line in f if not line.startswith("#") and line.split()[0] not in of]
    with open(out, "w", encoding="ascii", newline="\n") as f:
        f.write(HEAD + "".join(lines))
        for n in sorted(of):
            with open(os.path.join(dump, "nro", n + ".nro"), "rb") as m:
                f.write(" ".join([n, hashlib.sha256(m.read()).hexdigest(), *(f"{o:x}" for o in sorted(of[n]))]) + "\n")
    print(", ".join(f"{n} {len(v):,}" for n, v in sorted(of.items())))


RATE = {True: 0.548, False: 0.2}   # cycles an instruction our compiler's code takes more than clang's (scripts; the rest: 0.067 measured, 0.2 to be safe)


def cost(out, budget, path):
    paths = recomp.module_paths(os.path.join(recomp.ROOT, "dump", "exefs"))
    order = sorted((b, n) for n, b in recomp.MODULES.items() if n in paths)
    rows, seen = [], {}
    with open(path) as f:
        for a, peak, ms, keep in (line.split() for line in f):
            b, n = max(x for x in order if x[0] <= int(a, 16))
            seen.setdefault(n, set()).add(int(a, 16) - b)
            gain = float("inf") if keep == "1" else float(peak) * RATE[n.startswith("lua2cpp_")] / float(ms)
            rows.append((-gain, len(rows), float(ms) / 1000, n, int(a, 16) - b))
    on, total = {}, 0.0
    for gain, _, seconds, n, o in sorted(rows):
        total += seconds
        if total <= budget or gain == -float("inf"):
            on.setdefault(n, set()).add(o)
    with open(out, encoding="ascii") as f:
        lines = [line.split() for line in f if not line.startswith("#")]
    of = {p[0]: on.get(p[0], set()) | ({int(o, 16) for o in p[2:]} - seen.get(p[0], set())) for p in lines}
    with open(out, "w", encoding="ascii", newline="\n") as f:
        f.write(HEAD + "".join(" ".join([p[0], p[1], *(f"{o:x}" for o in sorted(of[p[0]]))]) + "\n" for p in lines))
    print(f"{sum(map(len, of.values())):,} functions on clang, {sum(map(len, on.values())):,} chosen of {len(rows):,}")


def main():
    args, skip = sys.argv[1:], set()
    if "--skip" in args:
        k = args.index("--skip")
        skip = {int(a, 16) for a in args[k + 1].split(",")}
        del args[k:k + 2]
    if "--cost" in args:
        return cost(args[0], float(args[1]), args[3])
    if "--plugins" in args:
        return plugins(args[0], float(args[1]), args[3], args[4:])
    out, share, files = args[0], float(args[1]), args[2:]
    hot, ran = set(), set()
    for path in files:
        with open(path) as f:
            rows = [(int(p[2]), int(p[0], 16)) for p in (line.split("\t") for line in f)]
        rows = sorted((r for r in rows if r[0] and r[1] not in skip), reverse=True)
        ran.update(r[1] for r in rows)
        total, run, n = sum(r[0] for r in rows), 0, 0
        for insns, a in rows:
            if run >= share * total:
                break
            run, n = run + insns, n + 1
            hot.add(a)
        print(f"{os.path.basename(path)}: {len(rows):,} functions ran, {total:,} instructions; {n:,} make {share:.2%}")
    paths = recomp.module_paths(os.path.join(recomp.ROOT, "dump", "exefs"))
    of, bases = {n: [] for n in paths}, sorted((b, n) for n, b in recomp.MODULES.items() if n in paths)
    module = lambda a: max(x for x in bases if x[0] <= a)
    for a in hot:
        b, n = module(a)
        of[n].append(a - b)
    scripts = [n for n in paths if n.startswith("lua2cpp_")]
    unseen = set(scripts) - {n for n in {module(a)[1] for a in ran}}
    if unseen:
        known = set()
        for n in scripts:
            if of[n] and n not in unseen:
                by = shapes(paths[n])
                known |= {by[o] for o in of[n] if o in by}
        for n in sorted(unseen):
            by = shapes(paths[n])
            of[n] = [o for o, s in by.items() if s in known]
            print(f"{n}: not counted; {len(of[n])} of its {len(by):,} functions are another fighter's hot ones")
    with open(out, "w", encoding="ascii", newline="\n") as f:
        f.write(HEAD)
        for n in paths:
            if n not in ("main", "subsdk0", "sdk") and not n.startswith("lua2cpp_"):   # (a plugin: on clang until occsweep.py has been over it)
                continue
            with open(paths[n], "rb") as m:
                sha = hashlib.sha256(m.read()).hexdigest()
            f.write(" ".join([n, sha, *(f"{o:x}" for o in sorted(of[n]))]) + "\n")
    print(f"{sum(map(len, of.values())):,} hot functions in {sum(bool(v) for v in of.values())} modules: "
          + ", ".join(f"{n} {len(v):,}" for n, v in sorted(of.items(), key=lambda x: -len(x[1]))[:8]))


if __name__ == "__main__":
    main()
