#!/usr/bin/env python3
"""Whether a changed tools/occ_opt.c still writes the same Windows objects, and if so its line in tools/coverage/13.0.5_untested.txt.

Usage: occsamelist.py <dump folder> --old occ_opt.c [--results FILE] [--jobs 6] [--modules a,b] [--linux] [--write]

That list is one compiler's (tools/occ_build.py): with another occ_opt.c than the ones it names, every module goes to clang. A
change that is for another system only (System V, ELF) leaves the Windows code as it was, and then so are the ways through
the compiler that were tested. --old: the source the list was made with (git show <commit>:tools/occ_opt.c > file); its digest
must be in the list. Every module of the list, its file the listed one, is compiled whole by both: for both processors
the build knows (tools/isa.py), each without and with entries in the middle of functions (what the tests use). The objects are
compared byte for byte. --linux: the same for Linux's objects (System V, ELF) and 13.0.5_untested_linux.txt. --results: what is done, to go on from. --write: the new digest goes into the list, only when every module of it
was compared and is the same. Otherwise the functions that differ are named: those are to be swept (occsweep.py --only).
Exit code 0: all the same."""
import os
import struct
import sys
import time
from concurrent.futures import ProcessPoolExecutor, as_completed

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [os.path.join(HERE, ".."), HERE]
import coldcode
import occ_build
import occ_opt

LINUX = "--linux" in sys.argv   # (the processes get it too)
LIST = occ_build.UNTESTED_LINUX if LINUX else occ_build.UNTESTED
SAID = f"# The next one writes the same {'Linux' if LINUX else 'Windows'} objects, byte for byte, in all {{}} modules (tools/dev/occsamelist.py):\n"
NEW = occ_opt.SOURCE


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def digest(source):
    old, occ_opt.SOURCE = occ_opt.SOURCE, source
    try:
        return occ_opt.digest()
    finally:
        occ_opt.SOURCE = old


def find(dump, name):
    return next((p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p)), None)


def compiled(mod, source, funcs, obj):
    """(the object, the functions left to clang) by this occ_opt.c."""
    occ_opt.SOURCE = source
    _done, left, _missing, stats = mod.compile(funcs, obj)
    with open(obj, "rb") as f:
        data = f.read()
    os.remove(obj)
    return data, left, stats


def compare(dump, name, old, new, folder, linux):
    """(functions, bytes compared, [offsets of the functions that differ])."""
    if sys.platform == "win32":
        import ctypes
        ctypes.windll.kernel32.SetPriorityClass(ctypes.c_void_p(-1), 0x40)   # (idle)
    sys.argv[1:] = [dump]
    import cc
    import occuntested
    _path, L, funcs = occuntested.module(dump, os.path.join(folder, name, "state.npz"))
    funcs = [(a, z // 4 * 4) for a, z in funcs]
    mod = occ_opt.Module(L, funcs, [a for a, _z in funcs])
    mod.sysv = mod.elf = linux
    obj, size, bad = os.path.join(folder, f"same_{os.getpid()}.obj"), 0, set()

    def differ(some):
        if compiled(mod, old, some, obj) == compiled(mod, new, some, obj):
            return
        if len(some) == 1:
            bad.add(some[0][0])
        else:
            differ(some[:len(some) // 2])
            differ(some[len(some) // 2:])
    for cc.ISA in ("avx2", "x86-64-v2"):
        for enter in (b"", b"".join(struct.pack("<I", a + z // 8 * 4) for a, z in sorted(funcs) if z >= 32)):
            mod.enter, mod.open = enter, bool(enter)
            one, two = compiled(mod, old, funcs, obj), compiled(mod, new, funcs, obj)
            size += len(one[0])
            if one != two:
                differ(funcs)
                if not bad:
                    raise SystemExit(f"{name}: the module differs, and none of its functions alone")
    return len(funcs), size, sorted(bad)


def write(path, new, modules):
    """The new digest after the ones the list has."""
    with open(path, encoding="ascii", newline="") as f:
        lines = f.read().replace("\r\n", "\n").splitlines(keepends=True)
    if f"# compiler {new}\n" in lines:
        k = lines.index(f"# compiler {new}\n")
        del lines[k - (lines[k - 1].startswith("# The next one")):k + 1]
    k = max(i for i, ln in enumerate(lines) if ln.startswith("# compiler ")) + 1
    lines[k:k] = [SAID.format(modules), f"# compiler {new}\n"]
    with open(path, "w", encoding="ascii", newline="\n") as f:
        f.write("".join(lines))


def main():
    if len(sys.argv) < 2 or not arg("--old"):
        raise SystemExit(__doc__)
    dump, old, t0 = os.path.abspath(sys.argv[1]), os.path.abspath(arg("--old")), time.time()
    was, now = digest(old), digest(NEW)
    with open(LIST, encoding="ascii") as f:
        if f"# compiler {was}" not in f.read().splitlines():
            raise SystemExit(f"{old} ({was}) is not the compiler {LIST} was made with")
    listed = coldcode._load(LIST)
    results = os.path.abspath(arg("--results", os.path.join(os.path.dirname(occ_opt.TOOLS), "build", "occ", "same_linux.txt" if LINUX else "same.txt")))
    os.makedirs(os.path.dirname(results), exist_ok=True)
    have = {}
    if os.path.exists(results):
        with open(results, encoding="ascii") as f:
            for ln in f:
                p = ln.split()
                if len(p) >= 7 and p[:2] == [was, now]:
                    have[p[2], p[3]] = p[6]
    names = [n for n in (arg("--modules") or ",".join(listed)).split(",")]
    paths = {n: find(dump, n) for n in names}
    wrong = [n for n in names if not paths[n] or coldcode.file_sha256(paths[n]) != listed[n][0]]
    if wrong:
        raise SystemExit(f"not the listed files: {', '.join(wrong)}")
    todo = sorted((n for n in names if (n, listed[n][0]) not in have), key=lambda n: -os.path.getsize(paths[n]))
    print(f"{was} against {now}: {len(names)} modules, {len(names) - len(todo)} done before", flush=True)
    for source in (old, NEW):   # (made here, once)
        occ_opt.SOURCE = source
        occ_opt.dll()
    occ_opt.SOURCE = NEW
    with ProcessPoolExecutor(int(arg("--jobs", "6")), max_tasks_per_child=1) as pool:
        run = {pool.submit(compare, dump, n, old, NEW, os.path.dirname(results), LINUX): n for n in todo}
        for f in as_completed(run):
            n, (count, size, bad) = run[f], f.result()
            said = ",".join(f"{a:x}" for a in bad) or "same"
            with open(results, "a", encoding="ascii") as out:
                out.write(f"{was} {now} {n} {listed[n][0]} {count} {size} {said}\n")
            have[n, listed[n][0]] = said
            print(f"{n}: {count:,} functions, {size / 1e6:.1f} MB of objects: {'the same' if not bad else f'{len(bad)} functions DIFFER: {said[:300]}'}", flush=True)
    bad = [n for n in names if have[n, listed[n][0]] != "same"]
    print(f"{len(names) - len(bad)} of {len(names)} modules the same; {time.time() - t0:.0f} s")
    if "--write" in sys.argv and not bad:
        if set(names) != set(listed):
            raise SystemExit("--write: only with every module of the list")
        write(LIST, now, len(names))
        print(f"{LIST}: compiler {now} is in it")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
