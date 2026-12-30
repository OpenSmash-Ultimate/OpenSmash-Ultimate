"""Which functions the build sends through our own code compiler (tools/occ_opt.c) instead of C and clang (SSBU_OCC).

A function's machine code can come from two places: the lifter's C compiled by clang at /O2 (what runs in fights,
rollback and online play), or our own compiler, which writes an x86-64 object straight from the guest instructions,
thousands of times faster to build. Both keep the same calling convention and the same guest state in the
same Cpu context, and compute the same results bit for bit (tools/dev/occtest.py), so any function may be on either side.

Which side a function is on is only a matter of speed: tools/coverage/13.0.5_hot.txt (a line a module: its name, its
file's SHA-256, the offsets of its hot functions) lists the functions that take the time of a fight, a rollback and
online play, as counted in the running game (tools/dev/occcount.py, occhot.py); those stay on clang, the rest go to occ.
A module the list does not hold (a mod's, another game version's), or whose file is not the listed one, stays on
clang whole. So do the functions of tools/coverage/13.0.5_untested.txt: those with a way through our compiler that no test
has been over (tools/dev/occuntested.py makes it). That list is one compiler's: with another tools/occ_opt.c than it was made
with, every module stays on clang until it is made again.

SSBU_OCC: unset or 1: all but the hot functions (SSBU_OCC_HOT=<file> reads another list). 0: off, clang makes everything,
as it does when this compiler cannot be built or loaded on a PC (prepare): that is written down (BLOCKED) and the next
build tries again. Unset, another build folder that clang made whole stays so while its C is current (stay_on_clang):
nothing is built again for the setting alone. cold: only the
functions the coverage list (tools/coldcode.py) never saw run. all: every function occ can take (for the tests: the
game must behave the same). SSBU_OCC_MODULES: the modules it applies to, a comma list with or without the lua2cpp_
prefix (unset or all: every one). x64 only: Windows (COFF objects with its unwind data) and Linux (System V code in ELF
objects, tools/linux/build_linux.py links them; with a list of untested functions of its own, 13.0.5_untested_linux.txt).
SSBU_OCC_SYSTEM=linux writes Linux's on Windows, for a Linux build made there.

tools/recomp.py (_build) writes a module's occ objects (g####_occ.obj) with its C, names them in occ.tsv, and their
helper functions in C (g_occ.c: the statements it does not write inline) are compiled with the rest.

SSBU_OCC_TIER=1 takes tools/occ.py instead: the plain emitter the optimising one was checked against (every register
in the context at every instruction; slower code)."""
import functools
import glob
import hashlib
import os
import sys

import coldcode
import marks

TOOLS = os.path.dirname(os.path.abspath(__file__))
SOURCES = ("occ.py", "occ_native.py", "occ_x64.py", "occ_opt.py", "occ_opt.c", "occ_build.py")
HOT = os.path.join(TOOLS, "coverage", "13.0.5_hot.txt")
UNTESTED = os.path.join(TOOLS, "coverage", "13.0.5_untested.txt")
UNTESTED_LINUX = os.path.join(TOOLS, "coverage", "13.0.5_untested_linux.txt")   # (System V code: other registers, other ways through the compiler)
UNPLAYED = os.path.join(TOOLS, "coverage", "13.0.5_unplayed.txt")   # (listed functions no counted fight ran: clang makes them unoptimised)
UNPLAYED_PER_FILE = 12000   # (guest instructions a C file of them)
LISTING = "occ.tsv"
HELPERS, HELPERS_PER_FILE = "g_occ.c", 1500   # (g_occ.c, g_occ1.c, ...)
SYSTEM = os.environ.get("SSBU_OCC_SYSTEM", "")   # (whose objects: this system's unless set)
LINUX_DEFAULT = "1"   # (SSBU_OCC where it is not set, on Linux: "0" and clang makes the whole game there again)
PER_FILE = {1: 60000, 2: 400000}   # (guest instructions an object, by tier)
BLOCKED = os.path.join(os.path.dirname(TOOLS), "build", "occ", "blocked.txt")   # (why our compiler did not run at the last build)
DURING = "during the build: "   # (... it began to, and was stopped later)
HOT_PER_FILE = 12000   # (... and a C file of the hot functions: few enough that the longest file does not end alone)
# Hot functions whose loops cost clang far more than their size says: {module: {offset: (instructions, seconds with 12
# compilers at work)}}. Each gets a file of its own, begun by those seconds: with the first one begun by its size, among
# 34 longer ones, the whole build waited 11 s for it.
SLOW = {"main": {0x36924b0: (5891, 72.0), 0x368d6e0: (2605, 25.0)}}


def mode(env=None):
    """"" (off), "hot" (all but the hot functions), "cold" or "all"."""
    text = (env or os.environ).get("SSBU_OCC", "").strip().lower() or (LINUX_DEFAULT if linux() else "1")
    if text == "0" or not linux() and sys.platform != "win32":
        return ""
    if text not in ("all", "cold"):
        return "hot" if set_tested() and _compiler_listed() else ""   # (else all of it is clang's: the time and the room said go by this)
    return text


@functools.lru_cache(maxsize=None)
def _sets(path):
    """The instruction sets (tools/isa.py) the list of untested functions was made for; one that names none: avx2, all sweeps' until 24/12/2026."""
    try:
        with open(path, encoding="ascii", errors="replace") as f:
            return next((tuple(line.split()[3:]) for line in f if line.startswith("# instruction sets ")), ("avx2",))
    except OSError:
        return ("avx2",)


def set_tested():
    """Whether our compiler's code was tested for the instruction set this build is for (cc.ISA: by the processor, or SSBU_ISA).
    When not, the whole build is clang's, as with SSBU_OCC=0: the room asked for and the time shown go by mode() too."""
    import cc
    return cc.ISA in _sets(untested_list())


def first_build(env=None):
    """How long the first build takes, for the log."""
    if mode(env):
        if sys.platform.startswith("linux"):   # (measured: an i5-7400, everything from the first question to the last shader)
            return "about 12 minutes on a PC with 4 cores, with the shaders"
        return "from a few minutes to an hour"
    if (env or os.environ).get("SSBU_OCC", "").strip() != "0" and not set_tested():
        return "one to a few hours, because this processor has no AVX2: OpenSmash's own fast compiler is not tested for it yet, so clang makes the whole game"
    if (env or os.environ).get("SSBU_OCC", "").strip() != "0" and not _compiler_listed():
        return f"one to a few hours, because {os.path.basename(untested_list())} was made with another tools/occ_opt.c: clang makes the whole game"
    return "one to a few hours, with clang alone"


def linux():
    """Whether the objects are for the Linux build."""
    return (SYSTEM or sys.platform).startswith("linux")


def suffix():
    return "_occ.o" if linux() else "_occ.obj"


def untested_list():
    return UNTESTED_LINUX if linux() else UNTESTED


def slow_file(module, insns, biggest):
    """The seconds of a file that holds one of SLOW's functions and nothing else, or None."""
    return next((s for n, s in SLOW.get(module, {}).values() if n == insns == biggest), None)


def tier(env=None):
    return 1 if (env or os.environ).get("SSBU_OCC_TIER", "").strip() == "1" and not linux() else 2   # (tools/occ.py writes Windows' alone)


def made_in(out):
    """Whether a module of the build folder `out` has objects of ours."""
    return bool(glob.glob(os.path.join(glob.escape(out), "*", LISTING)) or glob.glob(os.path.join(glob.escape(out), "nro", "*", LISTING)))


def stay_on_clang(names, current, log=print, out=None):
    """SSBU_OCC not set, and a folder whose C clang was given whole, by these same tools (current(names): is that of any of
    these modules, asked with SSBU_OCC=0; a build this version made before): off for this process and those it starts, so
    the folder is neither built again nor half of each kind. True when that was decided here. Not a folder that is
    clang's because ours was blocked (BLOCKED): prepare() tries again, and only if it works is the game built again.
    Nor one (`out`) with objects of ours: a module clang has there whole was not in the lists then. An update that listed
    the five plugins took the whole folder for clang's and had it compile the game, 1,567 files for 511."""
    if not mode() or os.environ.get("SSBU_OCC", "").strip() or os.path.exists(BLOCKED) or out and made_in(out):
        return False
    names = [n for n in names if fingerprint_tag(n)]
    os.environ["SSBU_OCC"] = "0"
    if names and current(names):
        log("  this folder's program was compiled by clang alone and stays so (SSBU_OCC=1: again with our own compiler)")
        return True
    del os.environ["SSBU_OCC"]
    return False


def _reason(e):
    return (str(e).splitlines() or [type(e).__name__])[0]


def _note_blocked(why):
    try:
        os.makedirs(os.path.dirname(BLOCKED), exist_ok=True)
        with open(BLOCKED, "w", encoding="utf-8", newline="\n") as f:
            f.write(why + "\n")
    except OSError:
        pass


def prepare(log=print):
    """Before a build's fingerprints are asked for: our compiler itself compiled (tools/occ_opt.c, 2 s, once), not by each
    of the generator's processes at the same time. When it cannot be made or loaded here (Smart App Control, an
    antivirus), SSBU_OCC is off for this process and those it starts: the whole game through clang, as before. The reason
    is kept in BLOCKED, and the next build tries again, with the compiler made anew. One stopped half way through a build
    (emit) is not tried by the build right after, which would end the same way, but by the one after that."""
    if not mode() or tier() == 1:
        return
    try:
        with open(BLOCKED, encoding="utf-8") as f:
            before = f.read().strip()
    except (OSError, ValueError):
        before = None
    why = None
    if before and before.startswith(DURING):
        why = before[len(DURING):]
    else:
        try:
            import occ_opt
            occ_opt.dll(anew=before is not None)
        except (OSError, RuntimeError, AttributeError) as e:
            import patient
            if isinstance(e, OSError) and patient.compiler_gone(e):   # (not ours that is stopped: clang, which makes it, is no longer there)
                raise
            why = _reason(e)
    if why is not None:
        log("  OpenSmash's own fast compiler could not run on this PC, so this build uses the slower one and takes longer; "
            "the next build will try the fast one again.")
        log(f"  (the reason: {why})")
        _note_blocked(why)
        os.environ["SSBU_OCC"] = "0"
    elif before is not None:
        log("  OpenSmash's own fast compiler works on this PC now: the game is built with it once, and later updates are quicker.")
        try:
            os.remove(BLOCKED)
        except OSError:
            pass


def emit(lifter, funcs, defined, path):
    """The object of funcs ([(start, size)]) by the tier asked for: (done, {left: why}, {helper: statement}, stats: insns,
    traps, callees)."""
    import occ
    if tier() == 1:
        import occ_native
        return occ.emit_object(lifter, funcs, path, occ_native.Native())
    import occ_opt
    try:
        occ_opt.dll()
    except (OSError, RuntimeError, AttributeError) as e:
        _note_blocked(DURING + _reason(e))
        raise RuntimeError("OpenSmash's own fast compiler was stopped during the build. Start the build again: it goes on "
                           f"with the slower one. ({_reason(e)})") from e
    left = {a: why for a, z in funcs for why in [occ.eligible(lifter, a, z, plugins=True)] if why}
    some = [f for f in funcs if f[0] not in left]
    if not some:
        return [], left, {}, {"insns": 0, "traps": 0, "callees": set()}
    module = occ_opt.Module(lifter, some, defined)
    done, more, missing, stats = module.compile(some, path)
    left.update(dict.fromkeys(more, "left by occ_opt"))
    return done, left, module.helpers(), {**stats, "callees": missing}


def applies(name, env=None):
    want = (env or os.environ).get("SSBU_OCC_MODULES", "").strip() or "all"
    want = {w.strip() for w in want.split(",") if w.strip()}
    return "all" in want or name in want or name.removeprefix("lua2cpp_") in want


def _entry(name, env=None):
    path = coldcode.list_path(env) if mode(env) == "cold" else (env or os.environ).get("SSBU_OCC_HOT", "").strip() or HOT
    return coldcode._load(path).get(name)


@functools.lru_cache(maxsize=None)
def _listed(path):
    """Whether the list of untested functions was made with this tools/occ_opt.c."""
    import occ_opt
    try:
        with open(path, encoding="ascii", errors="replace") as f:
            return any(line.split() == ["#", "compiler", occ_opt.digest()] for line in f if line.startswith("#"))
    except OSError:
        return False


def _compiler_listed():
    return _listed(untested_list())


def _untested(name):
    """The module's entry in that list, None without one (occ takes nothing of it then)."""
    return coldcode._load(untested_list()).get(name) if _compiler_listed() else None


@functools.lru_cache(maxsize=None)
def _tools_digest():
    """The compiler's own sources, and the runtime headers whose layout it writes into code (Cpu, RtHook)."""
    import cc
    import objcache
    h = hashlib.sha256()
    for n in SOURCES:
        with open(os.path.join(TOOLS, n), "rb") as f:
            h.update(f.read().replace(b"\r\n", b"\n"))
    h.update(cc.ISA.encode())
    h.update(objcache.digest_files(objcache.header_files(cc.RUNTIME, "recomp.h", "hookable.h")).encode())
    return h.hexdigest()[:16]


def fingerprint_tag(name, env=None):
    """What the module's fingerprint gets ('' when occ takes nothing of it: as before)."""
    m = mode(env)
    if not m or not applies(name, env):
        return ""
    counted = " counted" * ((env or os.environ).get("SSBU_OCC_COUNT") == "1") + " marks" * marks.on(env or None)
    if m == "all":
        return f"\nocc all {tier(env)}{counted} {_tools_digest()}"
    e = _entry(name, env)
    if m == "hot" and e:
        u = _untested(name)
        p = coldcode._load(UNPLAYED).get(name)
        return f"\nocc {m} {e[1]} {u[1]} {tier(env)}{counted} {_tools_digest()}" + (f" unplayed {p[1]}" if p else "") if u else ""
    return f"\nocc {m} {e[1]} {tier(env)}{counted} {_tools_digest()}" if e else ""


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
    if ran is None:
        return set()
    if m == "hot":
        if not _compiler_listed():
            log(f"{name}: tools/occ_opt.c is not the one {os.path.basename(untested_list())} was made with (tools/dev/occuntested.py): all of it by clang")
            return set()
        untested = coldcode.listed(name, path, starts, _untested(name), log)
        if untested is None:
            return set()
    else:
        untested = set()
    # (a script function clang would only get unoptimised, coldcode.big_threshold: ours is the faster code)
    big = coldcode.big_threshold(env) if m == "hot" and coldcode.big_scope(name, env) else 0
    return (set(starts) - ran | ({a for a, size in funcs if size // 4 > big} if big else set())) - untested


def unplayed(name, path, funcs, log=print):
    """The offsets of the module's functions that never ran in a counted fight and are clang's only for the list of untested
    functions (a set): recomp.py gives those chosen() did not take files of their own, compiled unoptimised (recomp.COLD_SUFFIX)."""
    e = coldcode._load(UNPLAYED).get(name)
    return (coldcode.listed(name, path, [a for a, _s in funcs], e, log) or set()) if e else set()


def helper_files(tag, helpers):
    """[(file name, its C, helpers in it)]: the module's helper functions, a file for each HELPERS_PER_FILE of them."""
    import occ
    names = sorted(helpers)
    parts = [names[i:i + HELPERS_PER_FILE] for i in range(0, len(names), HELPERS_PER_FILE)] or [[]]
    return [(HELPERS if not n else HELPERS.replace(".c", f"{n}.c"),
             occ.helpers_c(tag, {k: helpers[k] for k in part}, support=not n), len(part)) for n, part in enumerate(parts)]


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
    """occ.tsv: each object's name and size (current() compares), and for Linux the instruction set it is made for
    (build_linux.py's link compares: linux_objects). No objects: no file."""
    path = os.path.join(outdir, LISTING)
    if not objects:
        if os.path.exists(path):
            os.remove(path)
        return
    more = ""
    if linux():
        import cc
        more = "\t" + cc.ISA
    with open(path + ".tmp", "w", encoding="ascii", newline="\n") as f:
        for n in sorted(objects):
            f.write(f"{n}\t{os.path.getsize(os.path.join(outdir, n))}{more}\n")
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
        return all(os.path.getsize(os.path.join(outdir, n)) == int(size) for n, size, *_isa in rows)
    except (OSError, ValueError):
        return False


def linux_objects(outdir, isa):
    """(the module folder's objects of ours for build_linux.py's link, why they cannot be linked or None)."""
    try:
        with open(os.path.join(outdir, LISTING), encoding="ascii") as f:
            rows = [line.split("\t") for line in f.read().splitlines()]
    except FileNotFoundError:
        return [], None
    if any(len(row) != 3 or not row[0].endswith("_occ.o") for row in rows):
        return [], "its C leaves out the functions OpenSmash's own compiler made for Windows: generate it again with SSBU_OCC=0 or SSBU_OCC_SYSTEM=linux"
    if any(row[2] != isa for row in rows):
        return [], f"OpenSmash's own compiler made its part for {rows[0][2]}, this build is for {isa}: generate it again (tools/recomp.py) with the same SSBU_ISA"
    if not current(outdir):
        return [], "an object of OpenSmash's own compiler is missing or cut short: generate it again (tools/recomp.py)"
    return [os.path.join(outdir, row[0]) for row in rows], None
