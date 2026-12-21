"""Which functions the build sends through our own code compiler (tools/occ.py) instead of C and clang (SSBU_OCC).

A function's machine code can come from two places: the lifter's C compiled by clang at /O2 (what runs in fights,
rollback and online play), or tools/occ.py, which writes an x86-64 object straight from the guest instructions, about
fifty times faster to build and slower to run. Both keep the same calling convention and the same guest state in the
same Cpu context, and compute the same results bit for bit (tools/dev/occtest.py), so any function may be on either side.

Which side a function is on is only a matter of speed: the coverage list (tools/coverage, tools/coldcode.py: the
functions entered in play) says which ones run; the rest go to occ. A module the list does not hold, or whose file is
not the listed one, stays on clang whole.

SSBU_OCC: unset or 0: off. 1: the functions never executed in play. all: every function occ can take (for the tests:
the game must behave the same). SSBU_OCC_MODULES: the modules it applies to, a comma list with or without the lua2cpp_
prefix (unset or all: every one). Windows x64 builds only (the objects are COFF with Windows unwind data).

tools/recomp.py (_build) writes a module's occ objects (g####_occ.obj) with its C, names them in occ.tsv, and their
helper functions in C (g_occ.c: the statements occ does not write inline, and the calls with a landing pad) are
compiled with the rest."""
import functools
import hashlib
import os
import sys

import coldcode

TOOLS = os.path.dirname(os.path.abspath(__file__))
SOURCES = ("occ.py", "occ_native.py", "occ_x64.py", "occ_build.py")
LISTING = "occ.tsv"
HELPERS = "g_occ.c"
SUFFIX = "_occ.obj"
PER_FILE = 60000   # (guest instructions an object: about 2 s of one process)


def mode(env=None):
    """"" (off), "cold" or "all"."""
    text = (env or os.environ).get("SSBU_OCC", "").strip().lower()
    if text in ("", "0") or sys.platform != "win32":
        return ""
    return "all" if text == "all" else "cold"


def applies(name, env=None):
    want = (env or os.environ).get("SSBU_OCC_MODULES", "").strip() or "all"
    want = {w.strip() for w in want.split(",") if w.strip()}
    return "all" in want or name in want or name.removeprefix("lua2cpp_") in want


def _entry(name, env=None):
    return coldcode._load(coldcode.list_path(env)).get(name)


@functools.lru_cache(maxsize=None)
def _tools_digest():
    """The compiler's own sources, and the runtime headers whose layout it writes into code (Cpu, RtHook)."""
    import cc
    import objcache
    h = hashlib.sha256()
    for n in SOURCES:
        with open(os.path.join(TOOLS, n), "rb") as f:
            h.update(f.read().replace(b"\r\n", b"\n"))
    h.update(objcache.digest_files(objcache.header_files(cc.RUNTIME, "recomp.h", "hookable.h")).encode())
    return h.hexdigest()[:16]


def fingerprint_tag(name, env=None):
    """What the module's fingerprint gets ('' when occ takes nothing of it: as before)."""
    m = mode(env)
    if not m or not applies(name, env):
        return ""
    if m == "all":
        return f"\nocc all {_tools_digest()}"
    e = _entry(name, env)
    return f"\nocc {e[1]} {_tools_digest()}" if e else ""


def chosen(name, path, funcs, log=print, env=None):
    """The offsets of the module's functions that go to occ (a set; empty: none)."""
    m = mode(env)
    if not m or not applies(name, env):
        return set()
    starts = [a for a, _s in funcs]
    if m == "all":
        return set(starts)
    e = _entry(name, env)
    ran = coldcode.listed(name, path, starts, e, log) if e else None
    return set() if ran is None else set(starts) - ran


def keep_if_same(new, path):
    """Put the object just written in place, unless the one there is the same (its date stays: recomp.library_kept)."""
    with open(new, "rb") as f:
        data = f.read()
    try:
        with open(path, "rb") as f:
            if f.read() == data:
                os.remove(new)
                return
    except OSError:
        pass
    os.replace(new, path)


def write_listing(outdir, objects):
    """occ.tsv: each object's name and size (current() compares). No objects: no file."""
    path = os.path.join(outdir, LISTING)
    if not objects:
        if os.path.exists(path):
            os.remove(path)
        return
    with open(path + ".tmp", "w", encoding="ascii", newline="\n") as f:
        for n in sorted(objects):
            f.write(f"{n}\t{os.path.getsize(os.path.join(outdir, n))}\n")
    os.replace(path + ".tmp", path)


def current(outdir):
    """Whether every object the listing names is there, whole (they have no source to be compiled from again: a
    missing one has the module written again)."""
    try:
        with open(os.path.join(outdir, LISTING), encoding="ascii") as f:
            rows = [line.split("\t") for line in f.read().splitlines()]
    except FileNotFoundError:
        return True
    try:
        return all(os.path.getsize(os.path.join(outdir, n)) == int(size) for n, size in rows)
    except (OSError, ValueError):
        return False
