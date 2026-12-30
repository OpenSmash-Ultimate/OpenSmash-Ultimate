"""Toolchain for the Linux build: clang, targeting x86_64-linux-gnu.

On Windows it cross-compiles, with the Visual Studio clang and an Ubuntu 22.04 sysroot. On Linux
it builds natively, with the system's clang and lld and its headers and libraries
(install-opensmash.sh installs them), or with the build kit's where the system can't be given them
(deps/linux-kit: kit.py).

Everything third-party lives outside the repository: in this checkout's deps/linux-toolchain
(where install-opensmash.sh puts it), else in linux-toolchain/ next to the checkout
(SSBU_LINUX_TOOLCHAIN overrides; docs/LINUX.md says where each part comes from):
  sysroot/        (cross-compiling only) Ubuntu 22.04 packages (glibc 2.35, libgcc, libstdc++,
                  SDL2, libopus, libvpx)
  dxvk-native/    DXVK's native Linux libraries (Direct3D 11 on Vulkan)
  dxvk-headers/   their headers (DXVK's include/native and mingw-directx-headers)
  src/vkd3d-*/    vkd3d source; build-vkd3d/ holds its generated parsers and libraries
Cross-compiled, linking against glibc 2.35 keeps the program runnable on Ubuntu 22.04 and
anything newer."""
import glob
import os
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(REPO, "tools"))   # (isa.py)
sys.path.append(HERE)   # (kit.py, also when this file is loaded by its path, as the tests do)
import isa  # noqa: E402
import kit  # noqa: E402  (beside this file)
import marks  # noqa: E402

RUNTIME = os.path.join(REPO, "runtime")
HOST_LINUX = sys.platform.startswith("linux")   # building on Linux itself, not cross-compiling on Windows
KIT = kit.here()
EXE = "" if HOST_LINUX else ".exe"
OWN_TOOLCHAIN = os.path.join(REPO, "deps", "linux-toolchain")
TOOLCHAIN = os.environ.get("SSBU_LINUX_TOOLCHAIN") or (
    OWN_TOOLCHAIN if os.path.isdir(OWN_TOOLCHAIN) else os.path.join(os.path.dirname(REPO), "linux-toolchain"))
SYSROOT = kit.SYSROOT if KIT else "/" if HOST_LINUX else os.path.join(TOOLCHAIN, "sysroot")
DXVK_LIBS = os.path.join(TOOLCHAIN, "dxvk-native", "usr", "lib")
DXVK_INCLUDE = os.path.join(TOOLCHAIN, "dxvk-headers", "include", "native")
VKD3D_SRC = sorted(glob.glob(os.path.join(glob.escape(TOOLCHAIN), "src", "vkd3d-*")))[-1:] or [""]
VKD3D_SRC = VKD3D_SRC[0]
VKD3D_BUILD = os.path.join(TOOLCHAIN, "build-vkd3d")
VKD3D_LIBC = "glibc.txt"   # in VKD3D_BUILD/linux: the C library's version whose headers it was compiled with


def libc(sysroot=None):
    """The glibc whose headers the compiler reads ("2.35"), or "" when it cannot be told. What is compiled with 2.38's or newer
    names functions an older one has not (__isoc23_strtol), so it cannot be linked where the headers are older: a SteamOS
    update took the system's compiler away, the build kit (glibc 2.35) took over, and the library kept from before stopped
    every build with "undefined symbol: __isoc23_strtol" (0.6.5)."""
    try:
        with open(os.path.join(sysroot or SYSROOT, "usr", "include", "features.h"), encoding="utf-8", errors="replace") as f:
            found = dict(re.findall(r"^[ \t]*#[ \t]*define[ \t]+(__GLIBC(?:_MINOR)?__)[ \t]+(\d+)", f.read(), re.M))
    except OSError:
        return ""
    return f"{found['__GLIBC__']}.{found['__GLIBC_MINOR__']}" if len(found) == 2 else ""


def vkd3d_current():
    """Whether vkd3d-shader is built, for this instruction set and with these C headers. (Without a record of them, as before
    0.6.6: built once more.)"""
    folder = os.path.join(VKD3D_BUILD, "linux")
    if not os.path.isfile(os.path.join(folder, "libvkd3d-shader.a")) or (isa.recorded(folder) or (None,))[0] != ISA:
        return False
    try:
        with open(os.path.join(folder, VKD3D_LIBC), encoding="utf-8") as f:
            return f.read().strip() == libc()
    except (OSError, ValueError):
        return False

# The game tree (dump/, build/, save/) a Linux build is made from unless --port names another:
# this checkout when it has game data of its own (dump/), otherwise a
# native-port checkout next to it (the Linux work in a worktree of its own). The build's folder
# and the package's dump/ record theirs in port.txt, so the two never mix trees.
PORT_DIR = REPO if os.path.isdir(os.path.join(REPO, "dump")) else os.path.join(os.path.dirname(REPO), "native-port")


def default_port():
    return PORT_DIR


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


def moved_tree(built, port, out):
    """Whether the game in `out`, stamped `built`, is this tree's own from before its folder was moved, renamed or copied: `out`
    is this tree's build-linux, and the folder of the stamp is gone, was emptied (only what is in it was moved: neither the
    game's code nor a compiled game there), or has a build-linux of its own (this is a copy)."""
    if not built or not same_path(out, os.path.join(port, "build-linux")):
        return False
    if not any(os.path.isdir(os.path.join(built, name)) for name in ("build", "build-linux")):
        return True
    return same_path(read_port_stamp(os.path.join(built, "build-linux")) or os.sep, built)


LLVM_TOOLS = ("clang", "ld.lld", "llvm-ar", "llvm-nm")


def llvm_version(folder):
    """The LLVM major version in a folder's name (/usr/lib/llvm-18/bin: 18), else 0."""
    m = re.search(r"llvm-?(\d+)", folder)
    return int(m.group(1)) if m else 0


def pick_llvm_bin(candidates, has, version_of=llvm_version):
    """Of the folders that have every tool LLVM_TOOLS names (has(folder, tool)), the one with the
    newest LLVM (version_of(folder); the first of equals), or None. (Debian's newest is a
    /usr/lib/llvm-<n>; Arch's and Fedora's is /usr/bin, their numbered ones older copies.)"""
    best, best_version = None, -1
    for d in candidates:
        if d and all(has(d, t) for t in LLVM_TOOLS):
            v = version_of(d)
            if v > best_version:
                best, best_version = d, v
    return best


def clang_major(folder):
    """The clang major version of a folder's clang (its name says it, or clang -dumpversion), else 0."""
    v = llvm_version(folder)
    if v:
        return v
    try:
        out = subprocess.run([os.path.join(folder, "clang"), "-dumpversion"], capture_output=True, text=True, timeout=30).stdout
        return int(out.strip().split(".")[0])
    except (OSError, ValueError, subprocess.TimeoutExpired):
        return 0


def _find_llvm():
    if os.environ.get("SSBU_LLVM_BIN"):
        return os.environ["SSBU_LLVM_BIN"]
    if KIT:
        return kit.LLVM
    if HOST_LINUX:
        # the newest of the distribution's versioned LLVMs (Debian, Ubuntu: /usr/lib/llvm-<n>/bin;
        # Fedora, Arch: older ones in /usr/lib64/llvm<n>/bin, /usr/lib/llvm<n>/bin) and the folders on PATH
        versioned = sorted(set(glob.glob("/usr/lib/llvm-*/bin") + glob.glob("/usr/lib/llvm[0-9]*/bin") +
                               glob.glob("/usr/lib64/llvm*/bin")), key=llvm_version, reverse=True)
        found = pick_llvm_bin(versioned + os.environ.get("PATH", "").split(os.pathsep),
                              lambda d, t: os.access(os.path.join(d, t), os.X_OK), clang_major)
        if not found:
            raise SystemExit("clang, ld.lld, llvm-ar and llvm-nm were not found: install clang, lld and llvm "
                             "(install-opensmash.sh does), or name their folder in SSBU_LLVM_BIN")
        return found
    roots = [os.environ.get("ProgramFiles", r"C:\Program Files"), os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")]
    found = []
    for root in roots:
        found += sorted(glob.glob(os.path.join(root, "Microsoft Visual Studio", "*", "*", "VC", "Tools", "Llvm", "x64", "bin")), reverse=True)
    found += [os.path.join(roots[0], "LLVM", "bin")]
    for d in found:
        if os.path.exists(os.path.join(d, "clang.exe")) and os.path.exists(os.path.join(d, "ld.lld.exe")):
            return d
    raise SystemExit("no clang + ld.lld found (set SSBU_LLVM_BIN)")


LLVM = _find_llvm()
CLANG = os.path.join(LLVM, "clang" + EXE)
LLVM_AR = os.path.join(LLVM, "llvm-ar" + EXE)
LLVM_NM = os.path.join(LLVM, "llvm-nm" + EXE)
# (on Linux, the system's own target and headers, but for the kit's)
TARGET = [] if HOST_LINUX and not KIT else ["--target=x86_64-linux-gnu", "--sysroot=" + SYSROOT]
# The instruction set (tools/isa.py): avx2, or x86-64-v2 for older processors; whether SSBU_ISA chose
# it (build-linux/isa.txt keeps that for the next build); why, in words.
ISA, ISA_TOLD, ISA_WHY = isa.target(os.path.join(REPO, "build-linux"))
# Guest FP semantics need IEEE-exact arithmetic: no contraction, no fast-math (as on Windows).
# -fno-pic: the program is linked at a fixed address (non-PIE); its code is far over the size
# where PIC's extra indirections are free.
def cflags(target):
    """CFLAGS for an instruction set (tools/isa.py)."""
    return TARGET + list(isa.CLANG[target]) + ["-fno-strict-aliasing", "-ffp-contract=off", "-fno-pic", "-fno-plt", "-w",
                                               "-fasynchronous-unwind-tables", "-I", RUNTIME]


ARCH = list(isa.CLANG[ISA])
CFLAGS = cflags(ISA)
# runtime/cpu_check.c's (a job's "baseline"): for any x86-64 processor, as it checks the processor
# before anything else runs
CHECK_CFLAGS = cflags(isa.ANY)
# (the game's stores mark what they write: runtime/recomp.h rt_mark; tools/marks.py decides. For the game's and the runtime's files; vkd3d and the codecs write their own memory)
MARKS = ["-DSSBU_STORE_MARKS"] if marks.on() else []


# (below normal priority: a build here should not get in the way of anything else on the machine)
_PRIORITY = getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)


def wrapped(cmd):
    """(what runs a command at that priority, what subprocess is given for it): on Linux nice, when
    cross-compiling on Windows the process's priority class (tools/ladder.py starts the compilers so)."""
    if HOST_LINUX:
        return ["nice", "-n", "10", *cmd], {}
    return list(cmd), {"creationflags": _PRIORITY}


def run(cmd):
    argv, priority = wrapped(cmd)
    r = subprocess.run(argv, capture_output=True, text=True, **priority)
    return r.returncode, r.stdout + r.stderr


def compile_command(src, obj, opt, flags=(), extra=(), header=None):
    """The command compile_each compiles src into obj with (and what objcache.py keys the object on).
    flags: the job's own, where "c++" compiles it as C++ and "baseline" with CHECK_CFLAGS for CFLAGS;
    header: the compile ladder's optnone header, given before the file (-include), when it has one."""
    lang = ["-x", "c++", "-std=gnu++20", "-fexceptions"] if src.endswith((".cpp", ".cc")) or "c++" in flags else []
    base = CHECK_CFLAGS if "baseline" in flags else CFLAGS
    if "-Wno-everything" in flags:   # (build_linux.py's CONST_KEPT: with -w clang says nothing even of a warning made an error)
        base = [f for f in base if f != "-w"]
    return [CLANG, "-c", opt, *base, *lang, *extra, *[f for f in flags if f not in ("c++", "baseline")],
            *(["-include", header] if header else []), src, "-o", obj]


def compile_each(jobs_list, jobs=16, extra=()):
    """Compile (src, obj, opt[, flags]) jobs in parallel; returns [(src, error text)] for failures."""
    def one(job):
        src, obj, opt = job[:3]
        os.makedirs(os.path.dirname(obj), exist_ok=True)
        code, out = run(compile_command(src, obj, opt, job[3] if len(job) > 3 else [], extra))
        return (src, out) if code else None
    with ThreadPoolExecutor(jobs) as pool:
        return [f for f in pool.map(one, jobs_list) if f]
