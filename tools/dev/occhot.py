"""The hot list (tools/coverage/13.0.5_hot.txt, tools/occ_build.py) from counters of the running game (occcount.py).

    python tools/dev/occhot.py <list> <share> <counts.tsv>...

Each counts file is one stretch of play; a function's weight in it is its part of the instructions the stretch ran
(outside the loops that only wait: --skip <address>,...). The hot functions are, for each stretch, the heaviest ones
that together make <share> of it (0.99: 99 %), so that a stretch of few instructions (a menu, one fighter) counts as
much as a busy one. Run in an install (dump/exefs, dump/nro) whose module addresses are those of the counted build."""
import hashlib
import os
import sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import recomp  # noqa: E402

HEAD = """# The functions that take the time of fights, rollback and online play in 13.0.5: compiled by clang at /O2, the
# others by our own compiler (tools/occ_build.py, SSBU_OCC=1). A line a module: its name, its file's SHA-256, the
# offsets (hex, from the module's start) of its hot functions; a module with none goes to our compiler whole.
# Counted in the running game (tools/dev/occcount.py) and chosen by tools/dev/occhot.py. Addresses only, no game
# content.
"""


def main():
    args, skip = sys.argv[1:], set()
    if "--skip" in args:
        k = args.index("--skip")
        skip = {int(a, 16) for a in args[k + 1].split(",")}
        del args[k:k + 2]
    out, share, files = args[0], float(args[1]), args[2:]
    hot = set()
    for path in files:
        with open(path) as f:
            rows = [(int(p[2]), int(p[0], 16)) for p in (line.split("\t") for line in f)]
        rows = sorted((r for r in rows if r[0] and r[1] not in skip), reverse=True)
        total, run, n = sum(r[0] for r in rows), 0, 0
        for insns, a in rows:
            if run >= share * total:
                break
            run, n = run + insns, n + 1
            hot.add(a)
        print(f"{os.path.basename(path)}: {len(rows):,} functions ran, {total:,} instructions; {n:,} make {share:.2%}")
    paths = recomp.module_paths(os.path.join(recomp.ROOT, "dump", "exefs"))
    of, bases = {n: [] for n in paths}, sorted((b, n) for n, b in recomp.MODULES.items() if n in paths)
    for a in hot:
        b, n = max(x for x in bases if x[0] <= a)
        of[n].append(a - b)
    with open(out, "w", encoding="ascii", newline="\n") as f:
        f.write(HEAD)
        for n in paths:
            with open(paths[n], "rb") as m:
                sha = hashlib.sha256(m.read()).hexdigest()
            f.write(" ".join([n, sha, *(f"{o:x}" for o in sorted(of[n]))]) + "\n")
    print(f"{len(hot):,} hot functions in {sum(bool(v) for v in of.values())} modules: "
          + ", ".join(f"{n} {len(v):,}" for n, v in sorted(of.items(), key=lambda x: -len(x[1]))[:8]))


if __name__ == "__main__":
    main()
