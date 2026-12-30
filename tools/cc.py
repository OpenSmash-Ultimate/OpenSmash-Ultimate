"""Host toolchain wrapper: compiles generated C with clang-cl."""
import glob
import json
import os
import re
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

import codec_libs   # (this folder, which every importer of cc puts on sys.path)
import vkd3d_lib
import isa
import ladder
import marks
import progress
from ladder import CRASH_SIGNS, RETRY, crash_cause, crash_report, crashed  # noqa: F401 (the crash retry's, here before)

# The folder as Windows spells it on disk (realpath there): the compile commands name it (runtime/, deps/), and
# objcache.py keys each object on its command, so a build started from a folder typed in other capitals
# (C:\users\... for C:\Users\..., as a WSL shell or a typed cd gives) compiled the whole game again.
ROOT = os.path.dirname(os.path.dirname((os.path.realpath if os.name == "nt" else os.path.abspath)(__file__)))
RUNTIME = os.path.join(ROOT, "runtime")
DEPS_LLVM = os.path.join(ROOT, "deps", "llvm")   # tools/msvc_deps.py sets these two up
DEPS_MSVC = os.path.join(ROOT, "deps", "msvc")


def _deps_record(folder):
    """A deps folder's windowsmash.json (msvc_deps.py writes it last: no record, not finished)."""
    try:
        with open(os.path.join(folder, "windowsmash.json"), encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def _find_toolchain():
    """(clang-cl, the /winsysroot folder or None, which toolchain that is, in words):
    SSBU_CLANG if set; else deps\\llvm's with deps\\msvc as the system root, when tools/msvc_deps.py
    has set both up (no Visual Studio needed); else Visual Studio's own (the "C++ Clang tools"
    component), newest edition first; else deps\\llvm with Visual Studio's installed C runtime
    and SDK; else a standalone LLVM install, else whatever is on PATH. Without deps\\msvc,
    clang-cl finds the system C runtime and Windows SDK through Visual Studio."""
    if os.environ.get("SSBU_CLANG"):
        return os.environ["SSBU_CLANG"], None, "SSBU_CLANG"
    llvm, msvc = _deps_record(DEPS_LLVM), _deps_record(DEPS_MSVC)
    clang = os.path.join(DEPS_LLVM, "bin", "clang-cl.exe")
    if llvm is not None and msvc is not None and os.path.isfile(clang):
        return clang, DEPS_MSVC, (f"deps\\llvm (LLVM {llvm.get('version')}) with deps\\msvc (MSVC {msvc.get('msvc')}, "
                                  f"Windows SDK {msvc.get('sdk')}): no Visual Studio")
    def vs_major(path):   # the folder is a year up to 2022 (2022 = 17), a major version since (18)
        name = path.split(os.sep + "Microsoft Visual Studio" + os.sep)[1].split(os.sep)[0]
        return {"2017": 15, "2019": 16, "2022": 17}.get(name, int(name) if name.isdigit() else 0)
    for root in (os.environ.get("ProgramFiles", r"C:\Program Files"), os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")):
        found = sorted(glob.glob(os.path.join(root, "Microsoft Visual Studio", "*", "*", "VC", "Tools", "Llvm", "x64", "bin", "clang-cl.exe")),
                       key=vs_major, reverse=True)
        if found:
            return found[0], None, "Visual Studio's C++ Clang tools"
    # LLVM and the MSVC/SDK packages can be installed independently. A PC with
    # Visual Studio's C++ runtime but no VS Clang component can use our bundled
    # compiler without a deps\msvc record (as an SSBU_CLANG override already can).
    bundled_clang = os.path.join(DEPS_LLVM, "bin", "clang-cl.exe")
    roots = (os.environ.get("ProgramFiles", r"C:\Program Files"),
             os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"))
    if os.path.isfile(bundled_clang):
        crt = any(glob.glob(os.path.join(root, "Microsoft Visual Studio", "*", "*", "VC", "Tools", "MSVC", "*", "lib", "x64", "libcmt.lib"))
                  for root in roots)
        sdk = any(glob.glob(os.path.join(root, "Windows Kits", "10", "Lib", "*", "um", "x64", "kernel32.lib"))
                  for root in roots)
        if crt and sdk:
            return bundled_clang, None, "deps\\llvm with Visual Studio's C++ runtime and Windows SDK"
    for root in (os.environ.get("ProgramFiles", r"C:\Program Files"),):
        for clang in glob.glob(os.path.join(root, "LLVM", "bin", "clang-cl.exe")):
            return clang, None, "LLVM's installer (Program Files), with Visual Studio's C runtime and Windows SDK"
    return "clang-cl", None, "clang-cl on the PATH"


CLANG, WINSYSROOT, TOOLCHAIN = _find_toolchain()
# The oldest clang that builds the game: __builtin_roundeven, which the generated C uses, came with 17. An older one lost
# every plugin that rounds (ARCropolis, and with it the mods). Before 13 musttail was unknown as well, and -w hides the
# warning: the game's tail calls would become plain calls that use up the stack. lld-link knows /MAP: since 11.
MIN_CLANG = 17


def clang_version(clang):
    """(major, what --version says: "clang version 23.1.3") of a clang; (None, "") when it can't be read."""
    try:
        said = subprocess.run([clang, "--version"], capture_output=True, text=True, errors="replace").stdout
    except OSError:
        return None, ""
    m = re.search(r"clang version (\d+)[.\w]*", said)
    return (int(m.group(1)), m.group(0)) if m else (None, " ".join(said.split()[:3]))


def too_old():
    """What to tell the player when the compiler is older than MIN_CLANG, or None: for a build that compiles without
    build_game.py's check of it (tools/skyline.py build: the mods' plugins)."""
    clang = CLANG if os.path.isfile(CLANG) else shutil.which(CLANG)
    major, version = clang_version(clang) if clang else (None, "")
    if not major or major >= MIN_CLANG:
        return None
    return (f"the compiler on this PC is {version}, older than the clang {MIN_CLANG} OpenSmash needs. A mod's plugin may not "
            "compile with it, and then that mod does not run. To mend it, " +
            ("remove the setting SSBU_CLANG, which names it, or name a newer one." if os.environ.get("SSBU_CLANG") else
             "open Setup and press Set up and build again: OpenSmash gets a compiler of its own."))


COMPILER_OLD = 30   # (recomp.py's exit code for want_newer)


def want_newer():
    """Called before anything is compiled or an old object removed. In an update that goes on with a compiler older than
    MIN_CLANG (build_game.py's SSBU_COMPILER_OLD=1) it ends the program: build_game.py gets a newer one, then runs it
    again. An update that compiles nothing never comes here."""
    if os.environ.get("SSBU_COMPILER_OLD") == "1":
        print("something is to be compiled, and the compiler on this PC is too old for it", flush=True)
        raise SystemExit(COMPILER_OLD)


COMPILER_CRASHED = 31   # (recomp.py's exit code when a compiler that is not OpenSmash's own crashed on a file each time)


def others():
    """The compiler in use when it is not OpenSmash's own (deps\\llvm) and nobody asked for it (SSBU_CLANG): Visual Studio's, LLVM's
    installer's or one on the PATH, in words; else None. One of those can stop at what ours compiles: Swift's (a build with the
    compiler's own checks on) stopped at a function of Corrin's each time (0.6.5)."""
    if os.environ.get("SSBU_CLANG") or os.path.normcase(os.path.abspath(CLANG)).startswith(os.path.normcase(DEPS_LLVM) + os.sep):
        return None
    clang = CLANG if os.path.isfile(CLANG) else shutil.which(CLANG)
    return f"{clang_version(clang)[1] if clang else 'clang-cl'}, {TOOLCHAIN}"


# The instruction set (tools/isa.py): avx2, or x86-64-v2 for older processors; why, in words; and
# whether SSBU_ISA chose it (build/isa.txt keeps that for the next build; on Linux build-linux/isa.txt, tools/linux/toolchain.py).
ISA, ISA_TOLD, ISA_WHY = isa.target(os.path.join(ROOT, "build-linux" if sys.platform.startswith("linux") else "build"))
# Guest FP semantics need IEEE-exact arithmetic: no contraction, no fast-math. (BASE_CFLAGS is
# also what the codec libraries are compiled with: same instruction set, same C runtime.) With
# deps\msvc, /winsysroot is where the C runtime's and the Windows SDK's headers and libraries are.
def base_cflags(target):
    """BASE_CFLAGS for an instruction set (tools/isa.py)."""
    return ["/nologo", *isa.CLANG_CL[target], "-fno-strict-aliasing", "/clang:-ffp-contract=off", "-w",
            *(["/winsysroot", WINSYSROOT] if WINSYSROOT else [])]


BASE_CFLAGS = base_cflags(ISA)
# The game's stores mark what they write (tools/marks.py): in GAME_CFLAGS, and recomp.py's link adds it to CFLAGS for the runtime. Not in
# CFLAGS itself: a small program of a few of the runtime's files (the tests') has no table for the marks.
STORE_MARKS = ["/DSSBU_STORE_MARKS"] if marks.on() else []
# Windows: no 32-byte moves in the game's and the runtime's code (runtime/upper_halves.h: a page fault can lose the upper
# halves of the registers there). The second one: pairs and constants it joined into 32 bytes all the same. Not the codec
# libraries', which write their own memory. SSBU_UPPER_HALVES=1: as before.
NARROW = [] if sys.platform != "win32" or os.environ.get("SSBU_UPPER_HALVES", "0").strip() not in ("", "0") else ["/clang:-mprefer-vector-width=128", "/clang:-fno-slp-vectorize"]
# The runtime's own: P and G2H (runtime/rt_marks.h) give pointers to const, and one handed to what writes is an error. With -w clang says
# nothing even of a warning made an error; -Wno-everything turns off the others alone. Not in the game's flags, which would compile it again.
CONST_KEPT = ["-Wno-everything", "-Werror=incompatible-pointer-types-discards-qualifiers"]
CFLAGS = [*(x for f in BASE_CFLAGS for x in (CONST_KEPT if f == "-w" else [f])), *NARROW, "/I", RUNTIME, "/I", os.path.join(ROOT, "third_party", "enet", "include")]
# runtime/cpu_check.c's: for any x64 processor, as it checks the processor before anything else runs
CHECK_CFLAGS = [*base_cflags(isa.ANY), "/I", RUNTIME]
# The generated C's flags: it includes recomp.h or module.h, which read none of the runtime's defines and
# include folders added to CFLAGS below (SDL3, libopus, libvpx). So their coming and going compiles the
# runtime again (minutes), not the game (hours: tools/objcache.py keys each object on its command).
# And no loops made into vector ones by clang: the width above is a wish only, and its loops over the game's tables kept 32-byte
# values over a write to the game's memory all the same (main+0x523a80: which slots are in use). With this none of the game's
# functions has a 32-byte register (tools/upper_halves_check.py looks, before a release). It changes no result: nothing here
# lets clang reorder floats, in a loop or out of one.
GAME_NARROW = [*NARROW, "/clang:-fno-vectorize"] if NARROW else []
GAME_CFLAGS = [*BASE_CFLAGS, *STORE_MARKS, *GAME_NARROW, "/I", RUNTIME]
# Linking through clang-cl: with lld-link when it is next to clang-cl (else Visual Studio's link.exe),
# and LINK_OPTIONS after /link. With deps\msvc both are given the system root. clang-cl, given
# /winsysroot, hands lld-link the root's library folders (-libpath:). lld-link, given /winsysroot:,
# does not add the folders of a Visual Studio it finds on its own. Without the root, clang-cl hands
# lld-link no library folders on a PC without Visual Studio. lld-link would then add the root's
# folders only once an object file has told it the machine type, and clang-cl puts the libraries
# named after /link before the objects. So none of SYSTEM_LIBS was found (players' builds stopped
# at the link; on a PC with Visual Studio, clang-cl hands lld-link VS's folders instead, which
# hides this).
def link_flags(root):
    """(LINK_FLAGS, LINK_OPTIONS) for a system root, or for None."""
    lld = ["-fuse-ld=lld"] if os.path.exists(os.path.join(os.path.dirname(CLANG), "lld-link.exe")) else []
    return (lld + (["/winsysroot", root] if root else []), ["/winsysroot:" + root] if root else [])


LINK_FLAGS, LINK_OPTIONS = link_flags(WINSYSROOT)
# the Windows libraries the game links (all from the Windows SDK)
SYSTEM_LIBS = ("winmm.lib", "user32.lib", "gdi32.lib", "d3d11.lib", "dxgi.lib", "d3dcompiler.lib", "dxguid.lib",
               "ws2_32.lib", "ole32.lib", "oleaut32.lib")

# The audio and video codecs: libopus for the hwopus service (music) and libvpx for the video
# decode engine's VP9 (movies). Normally built from the sources under third_party/ by
# tools/codec_libs.py when link() runs. A developer can supply libraries instead: SSBU_OPUS_LIBS
# is a semicolon-separated list of Windows x64 .lib files, SSBU_VPX_DIR a folder with include/
# and lib/Win64/Release/libvpx.lib.
OPUS_LIBS = [p for p in os.environ.get("SSBU_OPUS_LIBS", "").split(";") if p]
if not all(os.path.exists(p) for p in OPUS_LIBS):
    OPUS_LIBS = []
VPX_DIR = os.environ.get("SSBU_VPX_DIR", "")
VPX_INCLUDE = os.path.join(VPX_DIR, "include")
VPX_LIBS = [os.path.join(VPX_DIR, r"lib\Win64\Release\libvpx.lib")] if VPX_DIR else []
if not all(os.path.exists(p) for p in VPX_LIBS) or not os.path.exists(os.path.join(VPX_INCLUDE, "vpx", "vpx_decoder.h")):
    VPX_LIBS = []
# (supplied libraries were built against the DLL C runtime; this program uses the static one)
EXTERNAL_LIBS = OPUS_LIBS + VPX_LIBS
BUILT_CODECS = []   # the libraries codec_libs builds for this link, from third_party/
if not OPUS_LIBS and codec_libs.have_opus():
    OPUS_LIBS, BUILT_CODECS = [codec_libs.OPUS_LIB], BUILT_CODECS + ["opus"]
if not VPX_LIBS and codec_libs.have_vpx():
    VPX_LIBS, VPX_INCLUDE, BUILT_CODECS = [codec_libs.VPX_LIB], codec_libs.VPX, BUILT_CODECS + ["libvpx"]
if OPUS_LIBS:
    CFLAGS.append("/DSSBU_HAVE_OPUS")
if VPX_LIBS:
    CFLAGS += ["/DSSBU_HAVE_VPX", "/I", VPX_INCLUDE]
# SDL3 for controllers (zlib licence): the runtime loads SDL3.dll at run time, so the build needs only the headers,
# and the link step copies the DLL beside the exe. SSBU_SDL3_DIR overrides where (include/, lib/x64/SDL3.dll).
SDL3_DIR = os.environ.get("SSBU_SDL3_DIR", os.path.join(ROOT, "deps", "SDL3"))
SDL3_DLL = os.path.join(SDL3_DIR, r"lib\x64\SDL3.dll")
if os.path.exists(os.path.join(SDL3_DIR, "include", "SDL3", "SDL_gamepad.h")) and os.path.exists(SDL3_DLL):
    CFLAGS += ["/DSSBU_HAVE_SDL3", "/I", os.path.join(SDL3_DIR, "include")]
else:
    SDL3_DLL = None
EXTRA_LIBS = OPUS_LIBS + VPX_LIBS + (["/NODEFAULTLIB:msvcrt.lib"] if EXTERNAL_LIBS else [])
# The Vulkan headers (Khronos', third_party/vulkan-headers) for the Vulkan back end in development
# (runtime/gpu_vulkan.c; docs/TECHNICAL.md, "A second back end: Vulkan"). Headers only: the program
# links no Vulkan library and loads the system's loader (vulkan-1.dll) at run time, so no Vulkan SDK
# is needed to build and none to play. Without the folder, gpu_vulkan.c says it has no Vulkan.
VULKAN_INCLUDE = os.path.join(ROOT, "third_party", "vulkan-headers", "include")
HAVE_VULKAN = os.path.exists(os.path.join(VULKAN_INCLUDE, "vulkan", "vulkan.h"))
if HAVE_VULKAN:
    CFLAGS += ["/DSSBU_HAVE_VULKAN", "/I", VULKAN_INCLUDE]
# vkd3d-shader (Wine's, LGPL-2.1), which turns the shaders' DXBC into SPIR-V for that back end
# (runtime/gpu_spirv.c): linked when tools/vkd3d_lib.py has built it into deps/vkd3d (from the
# Linux build's pinned source). Without it the program is the same as before, its Vulkan back end
# without a shader translator. (Runtime flags only: the game's C is not compiled again.)
HAVE_VKD3D = vkd3d_lib.have()
if HAVE_VKD3D:
    CFLAGS += ["/DSSBU_HAVE_VKD3D", "/I", vkd3d_lib.INCLUDE]
    EXTRA_LIBS += [vkd3d_lib.LIB]

# Compiler crashes, and compiles that run too long (tools/ladder.py). A player's build stopped on two files
# that clang-cl crashed on (access violations, one in the parser, one in the optimiser) where the very same
# clang-cl compiles them here: a PC short of memory, or one not quite stable, does that, and it rarely
# happens twice to the same file. So compile_each compiles a file the compiler crashed on again, on its own
# once the others are done, at its own level, then /O1 (RETRY: fewer optimiser passes; the giant functions
# are built at /O1 anyway). A crash is never retried at /Od: that, after the longest functions unoptimised,
# is for a generated file that runs over its time limit. Compiled without a bug report's files: after a
# crash clang would preprocess the file again, into %TEMP%.
NO_CRASH_FILES = "-fno-crash-diagnostics"


def compiler_key():
    """What compiles the game and the runtime, for their objects' keys (objcache.compiler_id): clang-cl, and with
    deps\\msvc which C runtime and Windows SDK that holds (TOOLCHAIN says their versions; Microsoft's channel gives
    the newest on the day). The keys do not say where the install stands, so an object moved to an install with
    another C runtime's headers is told by this."""
    import objcache
    return objcache.compiler_id(CLANG) + ("\n" + TOOLCHAIN if WINSYSROOT else "")


def compile_one(src, obj, opt="/O2"):
    r = subprocess.run([CLANG, "/c", opt, *CFLAGS, src, "/Fo" + obj], capture_output=True, text=True)
    if r.returncode:
        raise RuntimeError(f"compile failed: {src}\n{(r.stdout + r.stderr)[:4000]}")
    return obj


def compile_many(sources, jobs=16, opt="/O2"):
    """Compile each source next to itself; returns the object paths."""
    with ThreadPoolExecutor(jobs) as pool:
        return list(pool.map(lambda s: compile_one(s, os.path.splitext(s)[0] + ".obj", opt), sources))


def compile_command(src, obj, opt, flags=None, header=None):
    """The command compile_each compiles a file with (and what objcache.py keys its object on);
    flags: CFLAGS unless given (GAME_CFLAGS for the generated C); header: the ladder's optnone header,
    given before the file (/FI), when it has one."""
    return [CLANG, "/c", opt, *(CFLAGS if flags is None else flags), NO_CRASH_FILES, *(["/FI" + header] if header else []),
            src, "/Fo" + obj]


def compile_each(jobs_list, jobs=16, started=None, finished=None, log=print, compiled=None, flags=None, shown=None,
                 infos=None, steps=None, times=None, failed=None, skip=None):
    """Compile (src, obj, opt) triples in parallel, in order, with flags (CFLAGS unless given); returns
    [(src, error text)] for failures. started(job) and finished(job, seconds), if given, are called
    (from the worker threads) as each one starts and ends (shown: a progress.Build, which also hears
    of a file compiled again), and compiled(job, level[, step]) as each one compiles, with the level
    it compiled at. A file the compiler crashed on is compiled again once the others are done, on its
    own (RETRY); log() says so. infos {obj: ladder.Info}: the generated files, which have a time limit
    and the rest of the ladder (steps: the build's ladder.Ladder, else one of its own); times: the
    build folder's ladder.Times. failed(job) and skip(job): ladder.Ladder.compile's."""
    steps = steps or ladder.Ladder(progress.level_cost, "clang-cl", log)
    return steps.compile(jobs_list, jobs, lambda job, level, header: compile_command(job[0], job[1], level, flags, header),
                         infos, shown, started, finished, compiled, times, failed, skip)


def link_map(out):
    """The linker's option for the program's map (build/ssbu.map, 0.8 GB: only runtime/debug_profile.c's profiler
    reads it, for names). SSBU_LINK_MAP=0: none written, and one left by an earlier link removed (it would name
    another program's addresses)."""
    path = out[:-4] + ".map"
    if os.environ.get("SSBU_LINK_MAP", "1").strip() != "0":
        return ["/MAP:" + path]
    try:
        os.remove(path)
    except OSError:
        pass
    return []


LINK_FAILED = 29   # (recomp.py's exit code for LinkFailed: build_game.py then does not blame the PC's memory)


LINK_AGAIN = 32   # (the same, and what it stopped at was removed: another run makes it again)


class LinkFailed(RuntimeError):
    """The linker stopped; its errors are the text."""


def _run_link(command, out):
    """command(the map's options) run: the link of `out`. Only the profiler reads the map, so a link that stops over it
    is done again without it, and never fails a build for it."""
    options = link_map(out)
    r = subprocess.run(command(options), capture_output=True, text=True)
    name = os.path.basename(out[:-4] + ".map")
    if r.returncode and options and any(name in l and "error" in l.lower() for l in (r.stdout + r.stderr).splitlines()):
        print(f"the linker could not write {name} (only the profiler reads it): linking again without it", flush=True)
        try:   # (one left by an earlier link: another program's addresses)
            os.remove(out[:-4] + ".map")
        except OSError:
            pass
        r = subprocess.run(command([]), capture_output=True, text=True)
    return r


def _held_note(output, out):
    """The line that names the program or library the linker could not write because it is in use, or ""."""
    name = os.path.basename(out)
    for line in output.splitlines():
        if name in line and re.search(r"permission denied|access is denied|used by another process|user-mapped section", line, re.I):
            return (f"\n{name} is in use: close the game, and any other program that has it open (an antivirus scanning it, a "
                    "debugger, a mod tool), then build again")
    return ""


def write_response_file(rsp, paths, encoding="utf-8"):
    """The response file clang-cl (and llvm-lib) reads its object list from: one quoted path a line, in UTF-8,
    which is how LLVM reads a response file without a byte order mark. (F2B74FAB: written in the ANSI code page,
    a folder with a German or Japanese letter - cp1252's or cp932's bytes, not UTF-8 - made clang-cl stop with
    "unable to execute command: No mapping for the Unicode character exists in the target multi-byte code page";
    with a letter that code page lacks, Python itself stopped with UnicodeEncodeError.)"""
    with open(rsp, "w", encoding=encoding) as f:
        f.write("\n".join(f'"{p}"' for p in paths))


def link_command(rsp, exe, options=(), libs=()):
    """clang-cl's command that links the objects listed in the response file `rsp` into `exe`, with
    SYSTEM_LIBS and `libs`; `options` go to the linker. (build_game.py's compiler check links its
    test program with it too, so that the check tries what the build does.)"""
    return [CLANG, "/nologo", *LINK_FLAGS, "@" + rsp, "/Fe" + exe, "/link", *LINK_OPTIONS, *options, *SYSTEM_LIBS, *libs]


# The program's manifest: file names are UTF-8 (the "A" file calls - fopen, FindFirstFileA - take
# mods.txt's and the mods' names as they are: an accented or Japanese mod name opens) and paths may
# pass 260 characters (when Windows' LongPathsEnabled is on). Windows 10 1903 and newer.
MANIFEST = b"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
  <application xmlns="urn:schemas-microsoft-com:asm.v3">
    <windowsSettings>
      <activeCodePage xmlns="http://schemas.microsoft.com/SMI/2019/WindowsSettings">UTF-8</activeCodePage>
      <longPathAware xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">true</longPathAware>
    </windowsSettings>
  </application>
</assembly>
"""


def _icon_resources(path):
    """RT_ICON images plus RT_GROUP_ICON id 1, from an .ico file, so the exe carries the launcher's icon."""
    import struct
    try:
        data = open(path, "rb").read()
    except OSError:
        return b""
    if len(data) < 6:
        return b""
    reserved, kind, count = struct.unpack_from("<HHH", data, 0)
    if reserved or kind != 1 or not count or 6 + count * 16 > len(data):
        return b""

    def entry(type_id, name_id, blob):
        head = struct.pack("<IIHHHHIHHII", len(blob), 32, 0xFFFF, type_id, 0xFFFF, name_id, 0, 0x1010, 0, 0, 0)
        return head + blob + b"\0" * (-len(blob) % 4)

    icons = b""
    group = bytearray(struct.pack("<HHH", 0, 1, count))
    for i in range(count):
        w, h, colors, _reserved, planes, bits, nbytes, offset = struct.unpack_from("<BBBBHHII", data, 6 + i * 16)
        if offset + nbytes > len(data):
            return b""
        icons += entry(3, i + 1, data[offset:offset + nbytes])
        group += struct.pack("<BBBBHHIH", w, h, colors, 0, planes, bits, nbytes, i + 1)
    return icons + entry(14, 1, bytes(group))


def manifest_res(path):
    """MANIFEST as a compiled resource file (.res: RT_MANIFEST 24, id 1), which the linker takes as an
    input like an object - no rc.exe or mt.exe needed. The launcher's icon is resource 1 when the
    file is next to the rest of the media."""
    import struct
    def entry(type_id, name_id, data, flags, lang):
        head = struct.pack("<IIHHHHIHHII", len(data), 32, 0xFFFF, type_id, 0xFFFF, name_id, 0, flags, lang, 0, 0)
        return head + data + b"\0" * (-len(data) % 4)
    with open(path, "wb") as f:
        f.write(entry(0, 0, b"", 0, 0) + entry(24, 1, MANIFEST, 0x1030, 0x0409)
                + _icon_resources(os.path.join(ROOT, "media", "opensmash.ico")))
    return path


def link(objs, exe, options=()):
    """Link objects into an executable; `options` go to the linker. The codec libraries built
    from third_party/ are made first if they are missing or stale (a few seconds)."""
    if BUILT_CODECS:
        codec_libs.build(BUILT_CODECS, log=lambda m: print(m, flush=True), target=ISA)
    rsp = exe + ".rsp"
    res = manifest_res(exe[:-4] + ".res")
    for inputs in ([*objs, res], objs):   # (a linker that takes no .res still links: without the manifest)
        write_response_file(rsp, inputs)
        r = _run_link(lambda map_options: link_command(rsp, exe, ["/HIGHENTROPYVA:NO", "/MANIFEST:NO", "/OPT:REF", "/OPT:NOICF",
                                                                  *map_options, *options], EXTRA_LIBS), exe)
        if not r.returncode:
            break
        if inputs is objs or ".res" not in r.stdout + r.stderr:
            break
        print("the link didn't take the manifest (" + exe[:-4] + ".res): linking without it", flush=True)
    if r.returncode:
        lines = (r.stdout + r.stderr).splitlines()
        errors = [l for l in lines if "error" in l.lower()] or lines   # (the third-party libraries' CRT warnings drown them)
        raise LinkFailed("link failed\n" + "\n".join(errors)[:4000] + _held_note(r.stdout + r.stderr, exe) + _damaged_note(r.stdout + r.stderr, objs))
    return exe


def _damaged_note(output, objs):
    """After a failed link: the damaged objects removed (tools/objcheck.py), so the next build compiles them again;
    the line that says so, or ""."""
    import objcheck
    try:
        note = objcheck.remove(objcheck.damaged(output, objs))
    except Exception as e:   # (never in the way of the link's own error)
        return f"\n(the objects could not be checked for damage: {e})"
    return "\n" + note if note else ""


def library_command(rsp, dll, map_options=None):
    """clang-cl's command that links the objects listed in `rsp` into the DLL `dll`: the game's modules
    (--game-dll: tools/game_dll.py), as link() links the program but with none of its libraries, which only
    the runtime calls (the game's C reaches the runtime through the tables the library hands it). Placed as
    the program is (/HIGHENTROPYVA:NO); its one export is the function that hands over those tables.
    map_options: link_map's unless given."""
    return [CLANG, "/nologo", "/LD", *LINK_FLAGS, "@" + rsp, "/Fe" + dll, "/link", *LINK_OPTIONS, "/HIGHENTROPYVA:NO",
            *(link_map(dll) if map_options is None else map_options)]


def link_library(objs, dll):
    """Link objects into a DLL (library_command)."""
    rsp = dll + ".rsp"
    write_response_file(rsp, objs)
    r = _run_link(lambda map_options: library_command(rsp, dll, map_options), dll)
    if r.returncode:
        lines = (r.stdout + r.stderr).splitlines()
        errors = [l for l in lines if "error" in l.lower()] or lines
        raise LinkFailed("the game library's link failed\n" + "\n".join(errors)[:4000] + _held_note(r.stdout + r.stderr, dll) +
                         _damaged_note(r.stdout + r.stderr, objs))
    return dll
