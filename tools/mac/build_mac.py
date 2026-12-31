#!/usr/bin/env python3
"""Build the game for macOS on Apple silicon (arm64, macOS 14 or newer; the toolchain:
tools/mac/toolchain.py).

Usage: build_mac.py [--port <tree>] [--out <dir>] [--jobs N] [--runtime-only] [--link-only] [--replace] [--game-dll]

The recompiled game is the C tools/recomp.py generates into <tree>/build/{main,subsdk0,sdk,nro/*}
(gen_mac.py all), and the objects our own compiler wrote beside it (occ.tsv names them); this
compiles and links it, with the runtime, into <out> (default <tree>/build-mac). <tree> is a game tree, a folder with dump/ and build/ at its top: the port's
own (the default), or another laid out the same way (tools/mac/boottest's made-up game). Files
with exception landing
sites (guest C++ try/catch) are compiled as C++ (see recomp.h). The runtime is runtime/*.c without
the Direct3D 11 renderer, the POSIX parts of the Linux platform layer (runtime/linux) and the
macOS one (runtime/macos: memory, fibers, window, the Metal renderer); it links against
SDL3.framework (deps/SDL3) and libopus and libvpx, built from third_party/ (tools/codec_libs.py).
The program is an app: <out>/OpenSmash.app, with SDL3.framework in it, signed (ad hoc) as a
whole; <out>/ssbu.syms names its functions for the profiler. With --game-dll the game's modules are
linked into a library of their own instead, the app's Contents/Frameworks/ssbu_game.dylib, which the
program loads at start (tools/game_dll.py): the program is then the runtime alone.
  <out>/obj/       the objects: rt/ (the runtime), main/, subsdk0/, sdk/, nro/<module>/
  <out>/gen/       the files made for the build: hle_table.c, wrap_missing.c, nro_table.c,
                   overlay_font.h (tools/mac/make_overlay_font.m), opensmash.icns
  <out>/codecs/    libopus.a, libvpx.a
Incremental: a file is compiled again when its source is newer than its object, and a game object
also when its C is not the file it was compiled from (obj/game_sources.tsv records each one's size
and time: a module dir can hold older C than its objects, as one an earlier OpenSmash filled
with another folder's did) or the
game's compile command changed (the runtime's: obj/rt/cflags.txt). <out> holds one tree's game
(port.txt; a tree's own build-mac goes with it when the tree is moved or copied): build another
tree's into another <out>, or give --replace to start this one over (also this tree's own).
A file the compiler crashes on, or a generated one that runs over its time limit, is compiled again
another way (tools/ladder.py: <out>/ladder_report.txt lists them, and its line in game_sources.tsv
says how); obj/compile_times.json keeps what each generated file took, for the next build's time
left and time limits (its order too, only with SSBU_LONGEST_FIRST=1)."""
import errno
import hashlib
import glob
import os
import plistlib
import re
import shutil
import struct
import subprocess
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)                          # (toolchain, also under a Python that keeps
sys.path.insert(1, os.path.dirname(HERE))         # a script's folder off sys.path; codec_libs)
from toolchain import (AR, CFLAGS, CLANG, CODESIGN, CXXFLAGS, MIN_MACOS, NM, REPO, RUNTIME, SDL3_DIR,  # noqa: E402
                       SDL3_FRAMEWORK, TARGET, compile_command, run, wrapped)
import build_commit  # noqa: E402
import game_dll  # noqa: E402
import icon  # noqa: E402
import localization  # noqa: E402
import marks  # noqa: E402
import disk_room  # noqa: E402
import ladder  # noqa: E402
import landing_tables  # noqa: E402
import mod_code  # noqa: E402
import progress  # noqa: E402
import signing  # noqa: E402
import tidy  # noqa: E402


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


PORT = os.path.abspath(arg("--port") or REPO)
OUT = os.path.abspath(arg("--out") or os.path.join(PORT, "build-mac"))
JOBS = int(arg("--jobs", str(max(4, (os.cpu_count() or 8) - 2))))
OBJ = os.path.join(OUT, "obj")
GAME_SOURCES = os.path.join(OBJ, "game_sources.tsv")
GEN = os.path.join(OUT, "gen")
APP = os.path.join(OUT, "OpenSmash.app")
OLD_APP = "WindowSmash.app"   # (the app's name before the rename: removed when this one is made)
EXE = os.path.join(APP, "Contents", "MacOS", "ssbu")
UNSIGNED = os.path.join(OUT, "ssbu.unsigned")   # (the program while its app is signed: signing.py's aside)
UNFINISHED = os.path.join(OUT, "ssbu.unfinished")   # (there from the program's change until the app is signed: left by a build that was
                                                    # killed, whose program is dated now and not whole. tools/skyline.py unfinished)
BUNDLE_ID = "io.github.sno2207.windowsmash"

RUNTIME_INCLUDES = ["-I", os.path.join(RUNTIME, "macos", "include"), "-I", os.path.join(RUNTIME, "linux", "include"),
                    "-I", RUNTIME, "-I", GEN, "-F", SDL3_DIR, "-I", os.path.join(REPO, "third_party", "libvpx")]
STORE_MARKS = marks.on()
STORE_MARKS_FLAGS = ["-DSSBU_STORE_MARKS"] if STORE_MARKS else []
CONST_KEPT = ["-Wno-everything", "-Werror=incompatible-pointer-types-discards-qualifiers"]
RUNTIME_DEFINES = ["-DSSBU_HAVE_OPUS", "-DSSBU_HAVE_VPX", "-DSSBU_HAVE_SDL3", *STORE_MARKS_FLAGS]
# runtime/*.c as on Linux, but for Direct3D 11 and its overlay: the Metal renderer (runtime/macos) instead
# (its overlay draws the settings menu, gpu_menu.c, too)
RUNTIME_PATTERN = r"(host|kernel|gpu\w*|hle\w*|ipc\w*|net\w*|debug_watchdog|debug_perf_session)\.c"
# The back ends' table, window and write watch stamps of Windows and Linux are left out too (gpu_metal.m
# and window.m have their own).
RUNTIME_LEFT_OUT = ("gpu_d3d11.c", "gpu_overlay.c", "gpu_backend.c", "gpu_window.c", "gpu_watch.c")
LINUX_PARTS = ("win32.c", "upnp.c", "eh.cpp")   # (runtime/linux: the Win32 calls on POSIX, UPnP, C++ landing sites)
MAC_SOURCES = (".c", ".m", ".cpp", ".S")
FRAMEWORKS = ("SDL3", "Metal", "QuartzCore", "AppKit", "Foundation", "CoreFoundation", "IOKit", "CoreGraphics")
# --game-dll (tools/game_dll.py): the game's modules in LIBRARY, which the program's runtime, compiled to
# (game_dll.DEFINE), loads. Then a guest C++ exception the runtime throws (linux/eh.cpp) is caught by a
# landing site in the library, and on arm64 the type_info of a type with hidden visibility is matched by
# its address, which each image has its own of: so both sides' C++ is compiled with the types' visibility
# default (GAME_DLL_CXX), which has them matched by name. The rest stays hidden, as it is.
GAME_DLL = "--game-dll" in sys.argv
GAME_DLL_CXX = ["-fvisibility-ms-compat"]
LIBRARY = os.path.join(APP, "Contents", "Frameworks", game_dll.DYLIB)
if GAME_DLL:
    RUNTIME_DEFINES = RUNTIME_DEFINES + ["-D" + game_dll.DEFINE]
# (how game_sources.tsv tells a C++ object of the library from one of the program: compiled with GAME_DLL_CXX)
CXX_LANG = "c++dll" if GAME_DLL else "c++"


def listing(folder, suffixes=None):
    """The names in a folder, sorted, without the ._* files macOS leaves beside each file on a
    volume that cannot hold its metadata (exFAT, SMB shares)."""
    if not os.path.isdir(folder):
        return []
    return sorted(n for n in os.listdir(folder) if not n.startswith("._") and (not suffixes or n.endswith(suffixes)))


def modules():
    """(name, generated C directory, object directory) for every module tools/recomp.py generated."""
    build = os.path.join(PORT, "build")
    found = [(n, os.path.join(build, n), os.path.join(OBJ, n)) for n in ("main", "subsdk0", "sdk")]
    nro = os.path.join(build, "nro")
    found += [(n, os.path.join(nro, n), os.path.join(OBJ, "nro", n)) for n in listing(nro) if n not in mod_code.left_out()
              and os.path.exists(os.path.join(nro, n, "manifest.tsv"))]
    return [m for m in found if os.path.exists(os.path.join(m[1], "manifest.tsv"))]


def same_path(a, b):
    return os.path.normcase(os.path.abspath(a)) == os.path.normcase(os.path.abspath(b))


def read_port_stamp(folder):
    try:
        with open(os.path.join(folder, "port.txt")) as f:
            return f.read().strip() or None
    except OSError:
        return None


def write_port_stamp(folder, port):
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, "port.txt"), "w", newline="\n") as f:
        f.write(port + "\n")


def use_tree():
    """<out>'s game objects must all be from one tree: of another tree's, one newer than this
    tree's source would be kept, and one this tree has no source for linked. So another tree's
    are only started over with --replace (which starts this tree's own over too). The tree's own
    build-mac (<tree>/build-mac) is its own wherever the tree was before: moved, renamed or
    copied, the tree took its C along with the objects compiled from it."""
    built = read_port_stamp(OUT)
    game = [os.path.join(OBJ, n) for n in ("main", "subsdk0", "sdk", "nro")]
    other = (built is None or not same_path(built, PORT)) and any(os.path.isdir(d) for d in game)
    if other and same_path(os.path.dirname(OUT), PORT):
        if built:
            print(f"{OUT}: this tree's own, built when it was at {built}")
        other = False
    if other and ("--replace" not in sys.argv or "--link-only" in sys.argv):
        raise SystemExit(f"{OUT} holds the game compiled from {built or 'another tree'}: build {PORT}'s into another "
                         f"--out, or give --replace (without --link-only) to start this one over")
    if (other or "--replace" in sys.argv) and "--link-only" not in sys.argv:
        print(f"{OUT} holds the game compiled from {built or 'another tree'}: compiling {PORT}'s from the start" if other
              else f"--replace: compiling {PORT}'s game from the start")
        for path in game + [APP]:
            shutil.rmtree(path, ignore_errors=True)
        for path in (os.path.join(OUT, "ssbu.syms"), os.path.join(OUT, "ssbu.filelist"), os.path.join(OUT, "ssbu_game.filelist"),
                     GAME_SOURCES):
            if os.path.exists(path):
                os.remove(path)
    write_port_stamp(OUT, PORT)


def needs(obj, *srcs):
    return not os.path.exists(obj) or os.path.getmtime(obj) < max(os.path.getmtime(s) for s in srcs)


def hook_slots_stale(obj, src, hookable_time):
    """Whether obj, of a generated file with hook slots (#include "hookable.h"), is older than
    hookable.h (hookable_time: its time, None without one). Asked only of an object older than
    hookable.h, but then at every build: the objects of files without slots stay older than it once
    it has changed. So only the head of the C is read, where tools/recomp.py puts its includes."""
    if hookable_time is None or os.path.getmtime(obj) >= hookable_time:
        return False
    with open(src, "rb") as f:
        return b'#include "hookable.h"' in f.read(256)


def has_landing_sites(path):
    with open(path, "rb") as f:
        return b"__try" in f.read()


def manifest_rows(src_dir):
    with open(os.path.join(src_dir, "manifest.tsv")) as f:
        rows = [line.split("\t") for line in f.read().splitlines() if line]
    return rows + [["g_module.c", "0", "0"]]


def own_objects(src_dir):
    """The objects of the functions our own compiler took (tools/mac/gen_mac.py): beside the module's C, named in occ.tsv."""
    try:
        with open(os.path.join(src_dir, "occ.tsv"), encoding="ascii") as f:
            return [os.path.join(src_dir, line.split("\t")[0]) for line in f if line.strip()]
    except FileNotFoundError:
        return []


def game_objects(src_dir, out_dir):
    return [os.path.join(out_dir, fname[:-2] + ".o") for fname, _i, _b in manifest_rows(src_dir)] + own_objects(src_dir)


def game_opt(fname, biggest, cxx):
    """The optimisation level a generated file is compiled at. Very large functions make the
    optimiser superlinear: those are built at a lower level (as on Windows). As C++ (cxx: a file
    with landing sites), a huge function full of them (lua2cpp item/fighter tables: up to 210k
    instructions, 41k sites) takes the optimiser hours even at -O1 - and seconds at -O0. Those are
    one-off set-up code; 38k-instruction ones still take 20 s at -O1."""
    if cxx and int(biggest) > 50000:
        return "-O0"
    return "-O1" if int(biggest) > 20000 or fname == "g_module.c" else "-O2"


def game_command():
    """What every game object is compiled with but its optimisation level (which its line in
    game_sources.tsv has): all of them again when it changes. Not the SDK's path, as the
    generated C hardly uses the SDK, and a switch between the Command Line Tools and an Xcode
    (another path) would compile hours of it again for nothing."""
    flags = list(CFLAGS)
    if "-isysroot" in flags[:-1]:
        flags[flags.index("-isysroot") + 1] = "<sdk>"
    return subprocess.list2cmdline([CLANG, *flags, *CXXFLAGS, *STORE_MARKS_FLAGS, "-I", RUNTIME])


def source_id(path):
    """What tells one version of a generated file from another: its size and time, to the second
    (as kept by a copy to a disk that keeps times to the second). A file of a module dir an earlier
    OpenSmash filled from another folder's (a hard link, or a copy with its times) can be older
    than the folder's objects, so being newer than the object is not enough."""
    st = os.stat(path)
    return f"{st.st_size}\t{int(st.st_mtime)}"


def read_game_sources():
    """{object (relative to obj/): (level, c or c++, source_id, how)} of the game objects compiled with
    today's command, from game_sources.tsv (the last line of an object counts), and why there
    are none when the file says nothing about today's command (else None). how (a sixth field, when
    there is one: game_way): the optnone header SSBU_OPTNONE_ABOVE gave it, and how the compile
    ladder compiled it when it did (tools/ladder.py)."""
    try:
        with open(GAME_SOURCES, encoding="utf-8") as f:
            lines = f.read().splitlines()
    except OSError:
        return {}, "no record of the C its objects were compiled from"
    if lines[:1] != ["# " + game_command()]:
        return {}, "the compile command changed since its objects were compiled"
    found = {}
    for line in lines[1:]:
        p = line.split("\t")
        if len(p) in (5, 6):
            found[p[0]] = (p[1], p[2], p[3] + "\t" + p[4], p[5] if len(p) == 6 else "")
    return found, None


def record_line(key, opt, lang, ident, how=""):
    return f"{key}\t{opt}\t{lang}\t{ident}" + (f"\t{how}" if how else "") + "\n"


def game_way(fname, src, biggest, cxx, above):
    """(level, how, SSBU_OPTNONE_ABOVE's ladder.Step or None) a generated file is compiled with by this
    build. how: "" (its line in game_sources.tsv has five fields), or that optnone header's level,
    threshold and digest."""
    own = ladder.eager(src, int(biggest), above) if fname != "g_module.c" else None
    opt = game_opt(fname, own.left if own else biggest, cxx)
    return opt, own._replace(level=opt).tag() if own else "", own and own._replace(level=opt)


def kept_way(was, fname, src, biggest, above):
    """Whether a game object's line (read_game_sources) says it was compiled the way this build compiles
    its file: its level and SSBU_OPTNONE_ABOVE's header, or one of the ladder's ways from there (with the
    header that way makes from the C as it is now; not with SSBU_COMPILE_LIMIT=0)."""
    opt, how, _own = game_way(fname, src, biggest, was[1] != "c", above)
    if was[0] != opt:
        return False
    if was[3] == how:
        return True
    tag = was[3][len(how + "|ladder "):] if was[3].startswith(how + "|ladder ") else None
    step = ladder.tagged_step(tag)
    if step is None or ladder.limit_setting() == 0:
        return False
    step = ladder.with_header(step, src)
    return step is not None and step.tag() == tag


compiled_from = {}   # object -> (key, level, c or c++, source_id, how) for its line in game_sources.tsv (game_jobs)
INFOS = {}           # object -> its ladder.Info, of each generated file to compile (game_jobs)
TIMES = None         # obj/compile_times.json (ladder.Times), once game_jobs has read it
FAILED = []          # (what did not compile: mod_code.again)
STEPS = None         # the build's ladder.Ladder (main): one pace, one report
CLEAN = None         # the build's tidy.Tidy (main): the objects stored compressed as they are recorded ("Save disk space")
_record_lock = threading.Lock()


def record_compiled(job, _level=None, step=None):
    """A game object compiled (step: the ladder's way, if it compiled it another way): its line added to
    game_sources.tsv (at once: a build stopped half-way keeps what it compiled)."""
    was = compiled_from.get(job[1])
    if was:
        key, opt, lang, ident, how = was
        with _record_lock, open(GAME_SOURCES, "a", encoding="utf-8", newline="\n") as f:
            f.write(record_line(key, opt, lang, ident, how + (f"|ladder {step.tag()}" if step else "")))
        if CLEAN:
            CLEAN.compiled(job[1])


def game_jobs():
    global TIMES
    recomp_h, module_h = os.path.join(RUNTIME, "recomp.h"), os.path.join(RUNTIME, "module.h")
    hookable_h = os.path.join(RUNTIME, "hookable.h")   # (what a file with hook slots includes too)
    hookable_time = os.path.getmtime(hookable_h) if os.path.exists(hookable_h) else None
    record, why = read_game_sources()
    TIMES, above = ladder.Times(OBJ), ladder.optnone_setting()
    kept = []
    jobs = []
    for _name, src_dir, out_dir in modules():
        rows = manifest_rows(src_dir)
        # objects (and C++ wrappers) of files the module no longer has: an older partitioning's
        keep = {fname[:-2] for fname, _i, _b in rows}
        for n in listing(out_dir, (".o", "_cxx.cpp")):
            if n.startswith("g") and re.sub(r"(_cxx\.cpp|\.o)$", "", n) not in keep:
                os.remove(os.path.join(out_dir, n))
        for fname, insns, biggest in rows:
            src = os.path.join(src_dir, fname)
            obj = os.path.join(out_dir, fname[:-2] + ".o")
            key = os.path.relpath(obj, OBJ)
            ident = source_id(src)
            was = record.get(key)
            if was and was[2] == ident and was[1] in ("c", CXX_LANG) and kept_way(was, fname, src, biggest, above) and \
                    not needs(obj, src, recomp_h, *([module_h] if fname == "g_module.c" else [])) and \
                    not hook_slots_stale(obj, src, hookable_time):
                kept.append(record_line(key, *was))
                continue
            cxx = fname != "g_module.c" and has_landing_sites(src)
            opt, how, own = game_way(fname, src, biggest, cxx, above)
            compiled_from[obj] = (key, opt, CXX_LANG if cxx else "c", ident, how)
            model = progress.TABLE if fname == "g_module.c" else progress.clang_cost(int(insns), own.left if own else int(biggest),
                                                                                     opt, cxx)
            name = key[:-2].replace(os.sep, "/") + ".c"
            measured = TIMES.measured(name, ident, opt)
            INFOS[obj] = ladder.Info(src, name, int(insns), int(biggest), cxx, model, model if measured is None else measured,
                                     ident, *((own.above, own.header, own.names, own.left) if own else ()),
                                     measured=measured is not None)
            if why and os.path.exists(obj):
                print(f"game: {why}: compiling all of it again")
                why = None
            if cxx:
                wrapper = os.path.join(out_dir, fname[:-2] + "_cxx.cpp")
                os.makedirs(out_dir, exist_ok=True)
                text = '#include "recomp.h"\nextern "C" {\n#include "%s"\n}\n' % src
                if not os.path.exists(wrapper) or read(wrapper) != text:
                    with open(wrapper, "w") as f:
                        f.write(text)
                jobs.append((wrapper, obj, opt, ["-I", RUNTIME, *STORE_MARKS_FLAGS] + (GAME_DLL_CXX if GAME_DLL else [])))
            else:
                jobs.append((src, obj, opt, ["-I", RUNTIME, *STORE_MARKS_FLAGS]))
    os.makedirs(OBJ, exist_ok=True)
    with open(GAME_SOURCES, "w", encoding="utf-8", newline="\n") as f:   # (what is up to date; record_compiled adds the rest)
        f.write("# " + game_command() + "\n" + "".join(kept))
    return jobs


def hle_names():
    names = set()
    for n in listing(RUNTIME, ".c"):
        with open(os.path.join(RUNTIME, n), encoding="utf-8") as f:
            names |= set(re.findall(r"^HLE\((\w+)\)", f.read(), re.M))
    return sorted(names)


def hle_wraps():
    """The guest functions the runtime wraps (HLE_WRAP(<address>), as tools/recomp.py finds them)."""
    found = set()
    for n in listing(RUNTIME, ".c"):
        with open(os.path.join(RUNTIME, n), encoding="utf-8") as f:
            found |= {int(a, 16) for a in re.findall(r"^HLE_WRAP\(([0-9a-fA-F]+)\)", f.read(), re.M)}
    return sorted(found)


def read(path, mode="r"):
    with open(path, mode, **({} if "b" in mode else {"encoding": "utf-8"})) as f:
        return f.read()


def write_if_changed(path, text):
    if os.path.exists(path) and read(path) == text:
        return False
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    return True


def hle_table_text(names):
    return ('#include "host.h"\n\n' + "".join(f"GuestFn hle_{n};\n" for n in names)
            + "const HleEntry hle_table[] = {\n" + "".join(f'    {{"{n}", hle_{n}}},\n' for n in names)
            + f"    {{0, 0}}\n}};\nconst u32 hle_count = {len(names)};\n")


def wrap_missing_text(addresses):
    """A wrapped function no module of this build has (a made-up game's): the original its wrapper names
    (f_<address>_orig, which nothing reaches) is rt_wrap_missing. The Windows link says so with
    /alternatename (tools/recomp.py); here it is a weak stub a module's own replaces. Hidden, as
    everything is: an exported weak definition would have dyld look for others at every start."""
    return ('#include "host.h"\n\nvoid rt_wrap_missing(Cpu *c);\n'
            + "".join(f'__attribute__((weak, visibility("hidden"))) void f_{a:x}_orig(Cpu *c) {{ rt_wrap_missing(c); }}\n'
                      for a in addresses))


def nro_table_text(nros):
    return ('#include "module.h"\n\n' + "".join(f"extern const RtModule rt_module_{n};\n" for n in nros)
            + "const RtModule *const rt_nro_modules[] = {" + "".join(f"&rt_module_{n}, " for n in nros) + "0};\n"
            + f"const u32 rt_nro_count = {len(nros)};\n")


# Same catalog-derived geometry as the native overlay and the build-time font generators.
_font_w, _font_h, _font_cols, _font_rows, _font_glyphs = localization.font_layout()
OVERLAY_FONT_SIZE = _font_w * _font_h * _font_cols * _font_rows

def overlay_font_sized(header):
    """Whether an existing gen/overlay_font.h holds the atlas of today's languages: a source
    update keeps file times that make an old header look newer than its inputs (#381)."""
    try:
        with open(header, "r", errors="replace") as f:
            return ("overlay_font[%d]" % OVERLAY_FONT_SIZE) in f.read(400)
    except OSError:
        return False


def overlay_font():
    """gen/overlay_font.h: the debug overlay's glyphs, drawn by Core Text (make_overlay_font.m)
    as the Windows build draws them with GDI."""
    os.makedirs(GEN, exist_ok=True)
    header = os.path.join(GEN, "overlay_font.h")
    tool_src = os.path.join(HERE, "make_overlay_font.m")
    if not needs(header, tool_src, os.path.join(REPO, "runtime", "ui_catalog.generated.h")) and overlay_font_sized(header):
        return
    tool = os.path.join(GEN, "make_overlay_font")
    code, out = run([CLANG, *TARGET, "-O1", "-fobjc-arc", "-w", tool_src, "-o", tool,
                     "-framework", "CoreText", "-framework", "CoreGraphics", "-framework", "Foundation"])
    if not code:
        r = subprocess.run([tool, header], capture_output=True, text=True)
        code, out = r.returncode, r.stdout + r.stderr
        print(out.strip())
    if code:   # (only the debug overlay's text needs it: not worth stopping the build for)
        print(f"could not draw the overlay font: the overlay (F1, F2) and the settings menu show no text\n{out.strip()[:2000]}")
        with open(header, "w", newline="\n") as f:
            f.write("static const unsigned char overlay_font[%d] = {0};\n" % OVERLAY_FONT_SIZE)


def app_icon():
    """gen/opensmash-<what it is made from>.icns, the app's icon (icon.py): made once, and again when its pictures change, whatever
    the files' dates (an update unpacks them with older ones). None without one (the app then has the system's icon)."""
    of = icon.pictures() if os.path.isfile(icon.ICO) else {}
    icns = os.path.join(GEN, f"opensmash-{hashlib.sha256(repr((icon.ICONSET, sorted(of.items()))).encode()).hexdigest()[:12]}.icns")
    if os.path.isfile(icns):
        return icns
    partial = f"{icns[:-5]}.{os.getpid()}.icns"
    why = icon.make(partial, of)
    if why:
        print(f"the app has no icon of its own: {why}")
        return None
    for old in glob.glob(os.path.join(glob.escape(GEN), "opensmash*.icns")):
        if old != partial:
            os.remove(old)
    os.replace(partial, icns)
    return icns


def object_names(sources, folder):
    """The object of each source in `folder`: <name>.o, or <name>_<extension>.o for sources of
    one name (fiber.S and fiber.c)."""
    stems = [os.path.splitext(os.path.basename(s))[0] for s in sources]
    out = []
    for src, stem in zip(sources, stems):
        ext = os.path.splitext(src)[1][1:]
        out.append(os.path.join(folder, (stem if stems.count(stem) == 1 else f"{stem}_{ext}") + ".o"))
    return out


def runtime_sources():
    """(source, object) of every runtime file the macOS program is made of."""
    rt_out = os.path.join(OBJ, "rt")
    own = [os.path.join(RUNTIME, n) for n in listing(RUNTIME)
           if re.fullmatch(RUNTIME_PATTERN, n) and n not in RUNTIME_LEFT_OUT]
    linux = [os.path.join(RUNTIME, "linux", n) for n in LINUX_PARTS]
    mac = [os.path.join(RUNTIME, "macos", n) for n in listing(os.path.join(RUNTIME, "macos"), MAC_SOURCES)]
    return list(zip(own + linux + mac, object_names(own, rt_out) + object_names(linux, os.path.join(rt_out, "linux"))
                    + object_names(mac, os.path.join(rt_out, "macos"))))


def runtime_headers():
    found = [os.path.join(RUNTIME, n) for n in listing(RUNTIME, ".h")]
    for folder in (os.path.join(RUNTIME, "linux", "include"), os.path.join(RUNTIME, "macos"),
                   os.path.join(RUNTIME, "macos", "include")):
        for dp, _dirs, files in os.walk(folder):
            found += [os.path.join(dp, n) for n in files if n.endswith(".h") and not n.startswith("._")]
    font = os.path.join(GEN, "overlay_font.h")
    return found + ([font] if os.path.exists(font) else [])


def nro_names():
    return [n for n, src, _o in modules() if os.path.basename(os.path.dirname(src)) == "nro"]


def generated_sources():
    """gen/hle_table.c, wrap_missing.c and nro_table.c, written when they change: (source, object, flags).
    With --game-dll the program's are hle_table.c and game_funcs.c (tools/game_dll.py): the originals of
    the wrapped functions and the NROs' list are the library's (library_sources)."""
    os.makedirs(GEN, exist_ok=True)
    made = (("hle_table", hle_table_text(hle_names()), RUNTIME_INCLUDES + RUNTIME_DEFINES),
            ("wrap_missing", wrap_missing_text(hle_wraps()), RUNTIME_INCLUDES + RUNTIME_DEFINES),
            ("nro_table", nro_table_text(nro_names()), ["-I", RUNTIME]))
    if GAME_DLL:
        made = (made[0], (game_dll.FUNCS[:-2], game_dll.funcs_text(RUNTIME), RUNTIME_INCLUDES + RUNTIME_DEFINES))
    out = []
    for name, text, flags in made:
        src = os.path.join(GEN, name + ".c")
        write_if_changed(src, text)
        out.append((src, os.path.join(OBJ, "rt", "gen", name + ".o"), flags))
    return out


def library_sources():
    """--game-dll: the library's own files, gen/game_tables.c (tools/game_dll.py) and nro_table.c, written when
    they change and compiled as the game is, into obj/game: (source, object, flags)."""
    os.makedirs(GEN, exist_ok=True)
    out = []
    for name, text in ((game_dll.TABLES[:-2], game_dll.tables_text(RUNTIME)), ("nro_table", nro_table_text(nro_names()))):
        src = os.path.join(GEN, name + ".c")
        write_if_changed(src, text)
        out.append((src, os.path.join(OBJ, "game", name + ".o"), ["-I", RUNTIME, *STORE_MARKS_FLAGS]))
    return out


def landing_source():
    """tools/mac/occ_landed.cpp, which our own compiler's code calls where a guest exception lands: (source, object, flags). It
    goes where that code goes, into the program or the library, and names the exception's type as that side's C++ does."""
    return (os.path.join(HERE, "occ_landed.cpp"), os.path.join(OBJ, "rt", "occ_landed.o"), ["-I", RUNTIME] + (GAME_DLL_CXX if GAME_DLL else []))


def runtime_command():
    """What the runtime's objects were compiled with: all of them again when it changes."""
    return subprocess.list2cmdline([CLANG, *CFLAGS, *RUNTIME_INCLUDES, *RUNTIME_DEFINES]) + "\n"


def runtime_jobs(ahead=False):
    """The runtime's files to compile; ahead: those alone that do not depend on the game's modules."""
    stamp = os.path.join(OBJ, "rt", "cflags.txt")
    try:
        with open(stamp, encoding="utf-8") as f:
            every = f.read() != runtime_command()
    except OSError:
        every = True
    headers = runtime_headers()
    jobs = []
    for src, obj in runtime_sources():
        if every or needs(obj, src, *headers):
            jobs.append((src, obj, "-O2", RUNTIME_INCLUDES + RUNTIME_DEFINES + CONST_KEPT
                         + (GAME_DLL_CXX if GAME_DLL and src.endswith(".cpp") else [])))
    for src, obj, flags in ([] if ahead else generated_sources() + (library_sources() if GAME_DLL else [])) + [landing_source()]:
        if every or needs(obj, src, *headers):
            jobs.append((src, obj, "-O1", flags))
    return jobs


def generator_tools():
    """What the writing of the game's C begins with compiling, made ahead of it: our own compiler, and the disk's (tools/tidy.py)."""
    import compact
    import gen_mac
    gen_mac.prepare(lambda line: None)
    try:
        compact.mac_tool()
    except (OSError, RuntimeError):   # (said by the one that needs it)
        pass


def runtime_objects():
    return [obj for _src, obj in runtime_sources()] + [obj for _src, obj, _f in generated_sources()]


def new_ladder():
    """A build's compile ladder (tools/ladder.py), its compilers at the priority run() gives them; its
    time limits go by the Linux build's cost model (progress.clang_cost) at this Mac's pace; no more at once
    than the Mac's memory holds, 3 GB left for the rest (ladder.memory_setting, SSBU_COMPILE_MEMORY_MB)."""
    return ladder.Ladder(progress.clang_cost, "clang", popen=wrapped([])[1], memory=ladder.memory_setting())


def compile_all(jobs, what, compiled=None):
    """Compile the jobs, biggest first (with SSBU_LONGEST_FIRST=1, once a build has measured them, the
    longest first by what they took: ladder.longest_first), a crash compiled again and a generated file
    over its time limit compiled another way (STEPS, else a ladder of its own, whose report is said at the end:
    tools/ladder.py); compiled(job, level, step) is called for each that compiled (step: the ladder's
    way, or None)."""
    if not jobs:
        print(f"{what}: up to date")
        return True
    t0 = time.time()

    def source_size(job):   # (a C++ wrapper's size is that of the generated file it includes)
        src = job[0]
        if src.endswith("_cxx.cpp"):
            src = re.findall(r'#include "([^"]+)"', read(src))[-1]
        return os.path.getsize(src)
    # a few files take minutes, and started last they would hold up the end
    jobs = ladder.longest_first(jobs, INFOS) or sorted(jobs, key=source_size, reverse=True)
    for job in jobs:
        os.makedirs(os.path.dirname(job[1]), exist_ok=True)
    done, lock = [0], threading.Lock()

    def finished(_job, _seconds):
        with lock:
            done[0] += 1
            if done[0] % 64 == 0 or done[0] == len(jobs):
                print(f"{what}: {done[0]}/{len(jobs)} compiled, {time.time() - t0:,.0f}s", flush=True)

    def argv(job, level, header):
        return wrapped(compile_command(job[0], job[1], level, job[3] if len(job) > 3 else [], header=header))[0]
    steps = STEPS or new_ladder()
    failures = steps.compile(jobs, JOBS, argv, INFOS, None, None, finished,
                             (lambda job, level, step=None: compiled(job, level, step)) if compiled else None, TIMES)
    objects = {job[0]: job[1] for job in jobs}
    for src, _err in failures:
        if os.path.exists(objects[src]):   # (an older object of it is not up to date)
            os.remove(objects[src])
    if STEPS is None:
        steps.end(OUT)
    for src, err in failures[:8]:
        print(f"FAILED {src}:\n{err[:3000]}")
    FAILED[:] = [src for src, _err in failures]
    if failures:
        print(f"{what}: {len(failures)} of {len(jobs)} files did not compile: "
              + ", ".join(os.path.relpath(src, REPO) if src.startswith(REPO) else os.path.basename(src) for src, _e in failures))
        return failed("\n".join(str(err) for _src, err in failures))
    return True


def codecs():
    import codec_libs
    missing = [n for n, ok in (("third_party/opus", codec_libs.have_opus()),
                               ("third_party/libvpx", codec_libs.have_vpx("config-arm64"))) if not ok]
    if missing:
        raise SystemExit(f"{' and '.join(missing)} not found: this checkout of OpenSmash is incomplete")
    return codec_libs.build_static(OUT, CLANG, CFLAGS, AR, jobs=JOBS, log=lambda m: print(m, flush=True))


def info_plist(version=None):
    """The app's Info.plist: what macOS knows it by (Game Mode, the network, the screen's resolution)."""
    return {
        "CFBundleDevelopmentRegion": "en",
        "CFBundleDisplayName": "OpenSmash",
        "CFBundleExecutable": "ssbu",
        "CFBundleIconFile": "opensmash",
        "CFBundleIdentifier": BUNDLE_ID,
        "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundleName": "OpenSmash",
        "CFBundlePackageType": "APPL",
        "CFBundleShortVersionString": version or "1.0",
        "CFBundleVersion": version or "1.0",
        "LSApplicationCategoryType": "public.app-category.action-games",
        "LSMinimumSystemVersion": MIN_MACOS,
        "LSSupportsGameMode": True,
        "NSHighResolutionCapable": True,
        "NSLocalNetworkUsageDescription": "OpenSmash finds the players of local and online matches on your network, "
                                          "and asks your router (UPnP) to let the other players reach you.",
    }


def tree_version():
    """The game version of the tree (version.txt's first line, e.g. 13.0.5), or None."""
    try:
        with open(os.path.join(PORT, "version.txt"), encoding="utf-8") as f:
            first = f.readline().strip()
    except OSError:
        return None
    return first if re.fullmatch(r"\d+(\.\d+){0,2}", first) else None


def copy_sdl3():
    """Contents/Frameworks/SDL3.framework: a copy of deps/SDL3's (ditto keeps its links), made
    again when that one changes."""
    dst = os.path.join(APP, "Contents", "Frameworks", "SDL3.framework")
    lib, copied = os.path.join(SDL3_FRAMEWORK, "SDL3"), os.path.join(dst, "SDL3")
    if os.path.isfile(copied) and os.path.getsize(copied) == os.path.getsize(lib) and \
            int(os.path.getmtime(copied)) == int(os.path.getmtime(lib)):
        return True
    shutil.rmtree(dst, ignore_errors=True)
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    r = subprocess.run(["ditto", SDL3_FRAMEWORK, dst], capture_output=True, text=True)
    if r.returncode:
        print(f"could not copy {SDL3_FRAMEWORK} into the app:\n{(r.stdout + r.stderr)[:2000]}")
        return failed(r.stdout + r.stderr)
    return True


def tables_apart(objs):
    """Whether the game just linked from objs finds where its exceptions land (landing_tables.py): a linker that mixed that up
    makes a game that starts and stops in the middle of a match, so there is none then."""
    try:
        why = landing_tables.mixed_up(LIBRARY if GAME_DLL else EXE, [o for o in objs if o.endswith("_occ.obj")])
    except (OSError, ValueError, IndexError, struct.error) as e:
        print(f"link failed: where the game's exceptions land could not be read in the linked game ({type(e).__name__}: {e})")
        return False
    if why:
        said = re.search(r"PROJECT:(\S+)", run([CLANG, "-Xlinker", "-v"])[1])
        print(f"link failed: Apple's linker{f' ({said[1]})' if said else ''} mixed up where the game's exceptions land, and the game would stop "
              f"in the middle of a match: {why}. Update Apple's Command Line Tools (System Settings > General > Software Update) and build again")
    return not why


def stamp_commit():
    """The sources' commit written into the program and the game library just linked (tools/build_commit.py: the log and the
    crash reports name it). Before the app is signed: a signature covers these bytes. No build_commit.txt here: the launcher
    reads one of build/ only. Written as a file, not by build_commit.stamp's writable mapping: macOS kills a program at its start
    when pages of its file were mapped so (signing.py signs in place), good as its signature is. A failure is said, never a reason
    to stop the build."""
    commit = build_commit.source_commit(REPO) if build_commit.on() else None
    if not commit:
        return
    for path in (EXE, LIBRARY):
        try:
            at = build_commit.read(path)[1]   # (None: no such file, or no place for it)
            if at is not None:
                with open(path, "r+b") as f:
                    f.seek(at)
                    f.write(commit.encode())
                build_commit.say(f"{os.path.basename(path)}: commit {commit}")
        except (OSError, ValueError) as e:
            build_commit.say(f"{os.path.basename(path)}: could not be written ({e})")


def bundle():
    """The rest of the app around the program: Info.plist, SDL3.framework, the icon; then the
    whole signed (ad hoc: no identity), as macOS runs nothing unsigned on Apple silicon."""
    contents = os.path.join(APP, "Contents")
    os.makedirs(os.path.join(contents, "Resources"), exist_ok=True)
    plist = plistlib.dumps(info_plist(tree_version()), fmt=plistlib.FMT_XML, sort_keys=True)
    path = os.path.join(contents, "Info.plist")
    if not os.path.exists(path) or read(path, "rb") != plist:
        with open(path, "wb") as f:
            f.write(plist)
    with open(os.path.join(contents, "PkgInfo"), "w", newline="") as f:
        f.write("APPL????")
    if not copy_sdl3():
        return False
    icns = app_icon()
    if icns:
        shutil.copyfile(icns, os.path.join(contents, "Resources", "opensmash.icns"))
    if not os.path.exists(LIBRARY):   # (a --game-dll build's own gigabyte is in the library)
        why = signing.sign_app(APP, EXE, CODESIGN, CLANG, TARGET, UNSIGNED)
        if not why:
            os.utime(APP)
            return True
        print(f"(signed by codesign alone: {why[:500]})")
    r = subprocess.run([CODESIGN, "--force", "--deep", "--sign", "-", APP], capture_output=True, text=True)
    if r.returncode:
        print(f"could not sign {APP}:\n{(r.stdout + r.stderr)[:2000]}")
        return failed(r.stdout + r.stderr)
    os.utime(APP)   # (Finder and Launch Services read the app again)
    return True


def link_errors(out):
    """The lines of a failed link that say why: those with an error, and each missing symbol with what
    refers to it (ld's indented lines under "Undefined symbols", which say neither); all of them when
    none does."""
    lines, kept, undefined = out.splitlines(), [], False
    for line in lines:
        low = line.lower()
        undefined = (undefined and line[:1] in (" ", "\t")) or low.startswith("undefined symbols")
        if undefined or "error" in low or "undefined" in low:
            kept.append(line)
    return kept or lines


def link():
    objs, library = runtime_objects(), [obj for _src, obj, _f in library_sources()] if GAME_DLL else None
    (objs if library is None else library).append(landing_source()[1])
    for _name, src_dir, out_dir in modules():
        (objs if library is None else library).extend(game_objects(src_dir, out_dir))
    absent = [o for o in objs + (library or []) if not os.path.isfile(o)]
    if absent:
        print(f"not compiled yet: {len(absent)} objects ({', '.join(os.path.relpath(o, OUT) for o in absent[:5])}"
              f"{', ...' if len(absent) > 5 else ''}): build without --link-only")
        return False
    try:
        libs = codecs()
    except RuntimeError as e:
        print(f"the codecs could not be built: {e}")
        return failed(str(e))
    filelist = os.path.join(OUT, "ssbu.filelist")   # (one path a line: the linker's own list, spaces and all)
    with open(filelist, "w", newline="\n") as f:
        f.write("".join(o + "\n" for o in objs))
    partial = os.path.join(OUT, "ssbu.partial")   # (moved into the app when linked: a running copy keeps its file)
    print(f"linking {len(objs)} objects into {APP}", flush=True)
    t0 = time.time()
    frameworks = [a for fw in FRAMEWORKS for a in ("-framework", fw)]
    code, out = run([CLANG, *TARGET, "-Xlinker", "-filelist", "-Xlinker", filelist, "-o", partial, *libs,
                     "-F", SDL3_DIR, *frameworks, "-lc++", "-Wl,-rpath,@executable_path/../Frameworks",
                     "-Wl,-no_deduplicate"])
    if code:
        print("link failed\n" + "\n".join(link_errors(out))[:6000])
        return failed(out)
    os.makedirs(os.path.dirname(EXE), exist_ok=True)
    with open(UNFINISHED, "w"):
        pass
    if os.path.exists(UNSIGNED):   # (such a build's: a gigabyte)
        os.remove(UNSIGNED)
    os.replace(partial, EXE)
    with open(os.path.join(OUT, "ssbu.syms"), "w", newline="\n") as f:
        r = subprocess.run([NM, "-n", "--defined-only", EXE], stdout=f, stderr=subprocess.PIPE, text=True)
    if r.returncode:
        print(f"(no ssbu.syms: the profiler names no functions)\n{r.stderr[:1000]}")
    if os.path.exists(LIBRARY):   # (a --game-dll build's: made again below, or not wanted)
        os.remove(LIBRARY)
    if library is not None and not link_library(library):
        os.remove(EXE)
        return False
    if not tables_apart(objs if library is None else library):
        os.remove(EXE)
        return False
    stamp_commit()
    if not bundle():
        os.remove(EXE)   # (not a finished app: the next build makes it again, and no launcher starts it)
        return False
    import build_commit   # (what it was built from, once the app is signed: signing changes the program)
    build_commit.record_inputs(EXE)
    os.remove(UNFINISHED)
    old = os.path.join(OUT, OLD_APP)
    if os.path.isdir(old):   # (the same game, made before the rename: this one replaces it)
        shutil.rmtree(old, ignore_errors=True)
    print(f"linked {len(objs)} objects into {EXE} ({os.path.getsize(EXE) / 1048576:,.0f} MB) in {time.time() - t0:,.0f}s")
    return True


def link_library(objs):
    """--game-dll: the game's modules (objs, with library_sources') linked into LIBRARY, a library that exports
    only game_dll.ENTRY, the function that hands the program its tables (tools/game_dll.py). As the program
    was linked with them: the C++ library, and no folding of identical functions (the hook slots' bodies)."""
    filelist = os.path.join(OUT, "ssbu_game.filelist")
    with open(filelist, "w", newline="\n") as f:
        f.write("".join(o + "\n" for o in objs))
    partial = os.path.join(OUT, "ssbu_game.partial")
    t0 = time.time()
    exports = ["-Wl,-exported_symbol,_" + game_dll.ENTRY]
    if STORE_MARKS:
        exports.append("-Wl,-exported_symbol,_ssbu_store_marks")
    code, out = run([CLANG, *TARGET, "-dynamiclib", "-Xlinker", "-filelist", "-Xlinker", filelist, "-o", partial, "-lc++",
                     "-Wl,-no_deduplicate", *exports, "-install_name", "@rpath/" + game_dll.DYLIB])
    if code:
        print("the game library's link failed\n" + "\n".join(link_errors(out))[:6000])
        return failed(out)
    os.makedirs(os.path.dirname(LIBRARY), exist_ok=True)
    os.replace(partial, LIBRARY)
    print(f"linked {len(objs)} objects into {LIBRARY} ({os.path.getsize(LIBRARY) / 1048576:,.0f} MB) in {time.time() - t0:,.0f}s")
    try:   # (which clang made its objects, for a desync's report, as tools/recomp.py's link_game keeps it on Windows)
        said = subprocess.run([CLANG, "--version"], capture_output=True, text=True, errors="replace").stdout.splitlines()
        with open(os.path.join(OUT, "clang.txt"), "w", encoding="utf-8") as f:
            f.write((said or ["not known"])[0][:70] + "\n")
    except OSError:
        pass
    return True


TOGETHER_GB = 4.0   # (the link writes 0.9 GB and the shaders' texts take 1.5 for a moment)


def shader_texts():
    """The shaders' Metal texts from the player's game files (tools/mac/shader_ahead.py: some 15 s, unless they are there), as a
    process of its own; None where there is no game to read. SSBU_SHADER_AHEAD=0: not made."""
    if os.environ.get("SSBU_SHADER_AHEAD") == "0" or not os.path.isfile(os.path.join(PORT, "dump", "modules", "romfs.cfg")):
        return None
    return subprocess.Popen([sys.executable, os.path.join(REPO, "tools", "mac", "shader_ahead.py"), "--tree", PORT, "--if-needed"])


def looked_over():
    """macOS looks a new program over before its first start (some 5 s for this one, on one processor). That start is this one, which
    does nothing, beside the shaders' texts: their preparation begins at once then. A process, or None; whatever comes of it, nothing depends on it."""
    try:
        return subprocess.Popen([EXE, "--warm-shaders", os.path.join(OUT, "no-cache"), "check"], stdin=subprocess.DEVNULL,
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    except OSError:
        return None


FULL = False   # (a step failed on a full disk: the program ends with disk_room.EXIT, and build_game.py says so)


def failed(words):
    """False, for a step that failed; whether the disk was full is noted now: what is taken away after it leaves room again."""
    global FULL
    FULL = FULL or disk_room.was_full(words, PORT)
    return False


def main():
    global STEPS, CLEAN
    ladder.settings()   # (SSBU_COMPILE_LIMIT, SSBU_OPTNONE_ABOVE, SSBU_LONGEST_FIRST: one that is not a number stops the build now)
    os.makedirs(OUT, exist_ok=True)
    if not os.path.isfile(os.path.join(SDL3_FRAMEWORK, "Headers", "SDL.h")):
        raise SystemExit(f"SDL3.framework is not in {SDL3_DIR}: Install OpenSmash.command downloads it "
                         "(SSBU_SDL3_DIR names another folder holding one)")
    ahead = "--ahead" in sys.argv   # (tools/build_game.py's, while the game's files are read: what the game does not change)
    if not modules() and "--runtime-only" not in sys.argv and not ahead:
        raise SystemExit(f"no recompiled game in {os.path.join(PORT, 'build')} (tools/mac/gen_mac.py all)")
    print(f"game tree: {PORT}")
    if "--runtime-only" not in sys.argv and not ahead:
        use_tree()
    if "--link-only" not in sys.argv:
        STEPS = new_ladder()
        try:
            if ahead:
                generator_tools()
            overlay_font()
            compiled = compile_all(runtime_jobs(ahead), "runtime")
            with open(os.path.join(OBJ, "rt", "cflags.txt"), "w", encoding="utf-8", newline="\n") as f:
                f.write(runtime_command())   # (a file that did not compile has no object: it is tried again)
            if not compiled:
                return False
            if ahead:
                return bool(codecs())
            if "--runtime-only" in sys.argv:
                return True
            CLEAN = tidy.from_env(PORT)
            stopped = not compile_all(game_jobs(), "game", record_compiled)
        finally:
            STEPS.end(OUT)
            if CLEAN:
                CLEAN.finish()   # (before the link, which reads them)
        if stopped:
            return mod_code.again(PORT, FAILED) == 0
    free = disk_room.free_gb(PORT)
    late = free is not None and free < TOGETHER_GB   # (each has the room to itself)
    texts, linked, first = None if late else shader_texts(), False, None   # (beside the link, which has one thread)
    try:
        linked = link()
    finally:
        if late and linked:
            texts = shader_texts()
        if texts and linked:
            first = looked_over()
        gone = texts.wait() if texts else 0
        if first:
            try:
                first.wait(30)
            except subprocess.TimeoutExpired:
                first.kill()
                first.wait()
    if gone:
        print("the shaders were not prepared: the game makes each at its first draw, and the next setup tries again", file=sys.stderr)
    return linked


def ended():
    """The program's exit code."""
    try:
        return 0 if main() else disk_room.EXIT if FULL else 1
    except OSError as e:
        if e.errno != errno.ENOSPC:
            raise
        print(e)
        return disk_room.EXIT


if __name__ == "__main__":
    sys.exit(ended())
