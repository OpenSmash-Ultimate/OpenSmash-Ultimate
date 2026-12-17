#!/usr/bin/env python3
"""(0.6.2, BFDDE6B5) dump/nro/bases.txt rows whose .nro is gone, found and mended before the game is built.

    python tools/nro_repair.py [check]   # what is missing; exit 1 when something is
    python tools/nro_repair.py fix       # mend it; exit 1 when a fighter is still missing

After an update two PCs had dump/nro holding bases.txt alone: every fighter's .nro was gone (an antivirus, a disk
cleaner - Windows' Storage Sense empties Downloads of files not opened for weeks -, a user's cleanup). tools/arc.py
skipped the fighters bases.txt lists, so nothing took them out again, and tools/recomp.py stopped on nso.py's
FileNotFoundError at every update and every "Verify files". Now:
  - a fighter (lua2cpp_*) is taken out of data.arc again under its listed name (tools/arc.py extract_nros): the same
    address as before, so the build reuses its C and objects;
  - a plugin's copy (a mod's, a standard plugin's) has its row removed: tools/skyline.py sync places the plugin
    again (a new address, its C written again: a minute) when it is still turned on, and a plugin no longer used
    simply leaves the build;
  - a fighter that cannot be taken out (no game data) is said in one sentence: Verify files / set-up again.
Not part of the generator's fingerprint (tools/modcache.py GENERATOR): changing this file writes no C again.
"""
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)
ROOT = os.path.dirname(HERE)


def rows(nro_dir):
    path = os.path.join(nro_dir, "bases.txt")
    if not os.path.isfile(path):
        return []
    with open(path, encoding="utf-8") as f:
        return [l.split() for l in f if len(l.split()) == 4]


def missing(nro_dir):
    """The names bases.txt lists whose .nro is not there (an empty file counts as gone)."""
    out = []
    for r in rows(nro_dir):
        p = os.path.join(nro_dir, r[0] + ".nro")
        if not os.path.isfile(p) or os.path.getsize(p) == 0:
            out.append(r[0])
    return out


def is_fighter(name):
    return name.startswith("lua2cpp_")


def fix(tree=ROOT, log=print):
    """Mend dump/nro (see the top). Returns the fighters still missing ([]: whole)."""
    nro_dir = os.path.join(tree, "dump", "nro")
    gone = missing(nro_dir)
    if not gone:
        return []
    log(f"  dump/nro: {len(gone)} listed module(s) have no file ({', '.join(gone[:4])}{', ...' if len(gone) > 4 else ''})")
    for n in gone:   # (an empty one: out of the way first, so it is taken out again)
        p = os.path.join(nro_dir, n + ".nro")
        if os.path.isfile(p) and os.path.getsize(p) == 0:
            os.remove(p)
    if any(is_fighter(n) for n in gone):
        cfg = os.path.join(tree, "dump", "modules", "romfs.cfg")
        try:
            import arc
            written = arc.extract_nros(arc.Arc(cfg), nro_dir)
            log(f"  {written} fighter(s) taken out of the game data again")
        except (SystemExit, Exception) as e:   # (arc.py says what it cannot read with SystemExit)
            log(f"  the fighters could not be taken out of the game data again: {e}")
    plugins = [n for n in missing(nro_dir) if not is_fighter(n)]
    if plugins:
        path = os.path.join(nro_dir, "bases.txt")
        with open(path, encoding="utf-8") as f:
            lines = f.read().splitlines()
        kept = [l for l in lines if not (len(l.split()) == 4 and l.split()[0] in plugins)]
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8", newline="\n") as f:
            f.writelines(l + "\n" for l in kept)
        os.replace(tmp, path)
        log(f"  plugin copies gone, their rows removed (placed again by the plugins' build if still turned on): {', '.join(plugins)}")
    return [n for n in missing(nro_dir) if is_fighter(n)]


def message(fighters):
    return (f"dump\\nro: {len(fighters)} fighter file(s) are missing ({', '.join(fighters[:4])}{', ...' if len(fighters) > 4 else ''}) "
            "and could not be taken out of the game data again. Press Verify files in OpenSmash (or run the setup again "
            "with your game files), then retry.")


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) > 1 else "check"
    if cmd == "fix":
        still = fix()
        if still:
            print(message(still))
            sys.exit(1)
    else:
        gone = missing(os.path.join(ROOT, "dump", "nro"))
        print("dump/nro: " + (", ".join(gone) + " missing" if gone else "every listed module is there"))
        sys.exit(1 if gone else 0)
