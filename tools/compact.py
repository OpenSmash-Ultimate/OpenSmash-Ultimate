#!/usr/bin/env python3
"""Store an install's read-mostly files compressed by Windows (NTFS / WOF, as `compact /EXE:LZX`).

Usage:
  compact.py [--tree <dir>] [--dry] [--algo lzx|xpress8k|xpress16k] <what>...    what: obj, c, shaders, deps, nro, images, dll, or all
  compact.py [--tree <dir>] --setting      what SSBU_COMPACT or "Save disk space" names (obj, c, deps, nro, images, dll of it)
  compact.py --setting --beside            the same beside the shaders' preparation of a first install (tools/install_opensmash.ps1):
                                           at idle priority, nothing new started while a game runs
  compact.py --setting --later             what a slow disk's build or preparation left (LATER, below; the shaders too), the same careful way; without --later
                                           --setting leaves it alone

  obj      the build's objects (build\\**\\*.obj, about 2.3 GB): only the link reads them, after an update
  c        the generated C, where it is kept (build\\**\\*.c, about 6 GB; SSBU_TRIM=c removes it instead)
  shaders  the prepared shaders (dump\\shadercache\\*.spv, *.dxbc and dump\\aot\\programs.pack, 5-9 GB)
  deps     the compiler (deps\\llvm, deps\\msvc): read only while a build runs
  nro      the fighters' modules taken out of the game data (dump\\nro\\*.nro, about 0.2 GB): read while a build runs, never in play
  images   the game's modules as they lie in memory (dump\\modules\\*.reloc.bin, about 0.3 GB): read at each start and when a
           fighter is first loaded. Measured with nothing cached, a SATA SSD, five times each: those of a start 235 ms against
           361 plain, two fighters 19 ms against 26
  dll      the game library and plugins (build\\*.dll, build\\plugins\\*.dll): left out of "all"; with "Save disk
           space" (0.6.4, measured: no cost at a cold start, the game's memory the same)

The files keep their content, size, dates and names: every program reads them as before, Windows decompresses
what is read. A file written again (an update's new object, a shader made again) is written plain, and the next
run compresses it; files already compressed are skipped, so a run after an update only does the new ones.
Nothing is ever removed. Windows only (NTFS; on a drive of another file system, exFAT say, nothing is done). tools/build_game.py runs this after a
build that worked (obj, c, deps, nro, images, dll) and tools/shader_aot.py after a preparation that finished (shaders), with what
SSBU_COMPACT names (SSBU_COMPACT=obj,deps,shaders,nro,images,dll); with "Save disk space" on and SSBU_COMPACT not set, those six
(0.6.4: dll too - measured with the standby list emptied, a Ryzen 5 3600 with a SATA SSD: the first frame 10.3 s
against 10.1-10.2 s plain, the first match the same, the game's memory the same; 0.73 GB less).
Otherwise nothing is compressed, as before. SSBU_COMPACT_ALGO: xpress16k (default), lzx (smaller, 5 to 30 times the processor time), xpress8k, xpress4k.
SSBU_COMPACT_JOBS: how many compact.exe processes run at once (default half the processors, at most 8).
"Save disk space" is on by default in a new install since 0.6.4 (tools/save_disk.py).

macOS (APFS) has the same: the build's own tidying (tools/tidy.py) hands its files to compress() there too, which runs
tools/mac/fscomp.c in place of compact.exe. After a build that worked, build_game.py stores nro and images there (its objects are by
then). Measured on a MacBook Air, nothing cached: images 165 -> 49 MB of a sample, a start some 35 ms longer. The rest is Windows' alone."""
import fnmatch
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)   # (tools/save_disk.py, under any Python: the installer's embeddable one keeps this folder off)
import bigdir   # noqa: E402

# A build whose disk was too slow to store its objects beside the compiling leaves this note (tools/tidy.py finish). While it is there
# and the disk has room, nothing is stored before the game can be played, nor beside the shaders: the installer does it after them, or
# the launcher at its next start (--setting --later), which takes the note away once it is through. Killed on the way, the note
# stays and the next go does what is left: files already stored are skipped. The shaders' preparation leaves it too, when its
# two minutes for the storing were not enough (tools/shader_aot.py store_shaders).
LATER = os.path.join("build", "compact_later.txt")


FILE_COMPRESSION = 0x10   # (GetVolumeInformation's FILE_FILE_COMPRESSION)


def can_store(path):
    """Whether the disk path is on can store files compressed. exFAT and FAT cannot, and compact.exe says nothing of it: it opened
    each of a tester's 27,220 shaders for nothing, 11 minutes on a slow disk. NTFS always counts, whatever its flags say, and
    so does a disk Windows tells nothing about: tried, as before."""
    if sys.platform != "win32":
        return True
    import disk_room
    v = disk_room.volume(path)
    return v is None or bool(v[1] & FILE_COMPRESSION) or v[0].upper() == "NTFS"


def leave_for_later(tree):
    try:
        with open(os.path.join(tree, LATER), "w", encoding="utf-8") as f:
            f.write("this disk is slow: the rest is stored compressed once the game can be played (tools/compact.py --setting --later)\n")
    except OSError:
        pass


def put_off(tree):
    """Whether what the setting names is left for later: the note is there, and still room to wait."""
    import disk_room
    import tidy
    free = disk_room.free_gb(tree)
    return os.path.isfile(os.path.join(tree, LATER)) and free is not None and free >= tidy.ROOMY_GB


WHAT = ("obj", "c", "shaders", "deps", "nro", "images", "dll")
ALL = ("obj", "c", "shaders", "deps", "nro", "images")     # ("all": not dll, which costs at each start)
ALGOS = ("lzx", "xpress8k", "xpress16k", "xpress4k")
DEFAULT_ALGO = "xpress16k"
# (lzx until 0.6.4.) Ryzen 5 3600, SATA SSD, processor seconds in brackets: the objects, 2.14 GB, in 2.4 s (19) against
# lzx's 53 (637), 0.58 GB on the disk against 0.42; the compiler, 0.52 GB, 1.4 s against 12.5, 0.19 GB against 0.14; the
# game library, 0.92 GB, 12.5 s (32) against 42 (276), 0.32 GB against 0.20, read back with nothing cached in 0.9 s
# against 1.3; a sample of the shaders, 0.72 GB, 8 s (51) against 27 (244), 0.24 GB against 0.18, read back in 4.7 s
# against 4.8 to 5.2. The files are the same to whoever reads them.
MIN_SIZE = 8192                                   # (smaller files save at most a cluster or two)


def targets(tree, what):
    """[(folder, [patterns], recursive)] of `what` in a tree."""
    b = os.path.join(tree, "build")
    return {
        "obj": [(b, ["*.obj"], True)],
        "c": [(b, ["*.c"], True)],
        "shaders": [(os.path.join(tree, "dump", "shadercache"), ["*.spv", "*.dxbc"], False),
                    (os.path.join(tree, "dump", "aot"), ["programs.pack"], False)],
        "deps": [(os.path.join(tree, "deps", "llvm"), ["*"], True), (os.path.join(tree, "deps", "msvc"), ["*"], True)],
        "nro": [(os.path.join(tree, "dump", "nro"), ["*.nro"], False)],
        "images": [(os.path.join(tree, "dump", "modules"), ["*.reloc.bin"], False)],
        "dll": [(b, ["*.dll"], False), (os.path.join(b, "plugins"), ["*.dll"], False)],
    }[what]


def mac_tool():
    """tools/mac/fscomp.c compiled (once for each version of it, into build/fscomp): what stores files compressed on macOS."""
    import hashlib
    src = os.path.join(HERE, "mac", "fscomp.c")
    with open(src, "rb") as f:
        exe = os.path.join(ROOT, "build", "fscomp", hashlib.sha256(f.read()).hexdigest()[:16])
    if not os.path.exists(exe):
        sys.path.insert(0, os.path.join(HERE, "mac"))
        import toolchain
        os.makedirs(os.path.dirname(exe), exist_ok=True)
        tmp = f"{exe}.{os.getpid()}"
        code, out = toolchain.run([toolchain.CLANG, "-O2", *toolchain.TARGET, "-w", src, "-lcompression", "-o", tmp])
        if code:
            raise OSError(f"tools/mac/fscomp.c did not compile: {out.strip()[:300]}")
        os.replace(tmp, exe)
    return exe


def allocated(path):
    """The bytes a file takes on the disk (compressed or not), as Windows and macOS count them; the size elsewhere."""
    if sys.platform == "darwin":
        try:
            return os.stat(path).st_blocks * 512
        except OSError:
            return 0
    if sys.platform == "win32":
        import ctypes
        from ctypes import wintypes
        f = ctypes.windll.kernel32.GetCompressedFileSizeW
        f.argtypes = [wintypes.LPCWSTR, ctypes.POINTER(wintypes.DWORD)]
        f.restype = wintypes.DWORD
        high = wintypes.DWORD(0)
        low = f(path, ctypes.byref(high))
        if low != 0xFFFFFFFF or ctypes.GetLastError() == 0:
            return (high.value << 32) + low
    try:
        return os.path.getsize(path)
    except OSError:
        return 0


def stored(path):
    """Whether a file is compressed already (the shaders are, as they are made): it takes less than its size on the disk.
    compact.exe finds that out itself, but opens each to do so: 6 s for 65,000 shaders."""
    try:
        if sys.platform == "darwin":   # (a file with holes takes less than its size too)
            return bool(os.stat(path).st_flags & 0x20)   # (UF_COMPRESSED)
        return allocated(path) < os.path.getsize(path)
    except OSError:
        return False


def files_of(folder, patterns, recursive):
    if not os.path.isdir(folder):
        return []
    out = []
    for dp, dn, fn in bigdir.walk(folder):
        dn[:] = [d for d in dn if not os.path.islink(os.path.join(dp, d)) and not is_junction(os.path.join(dp, d))]
        for n in fn:
            if any(fnmatch.fnmatch(n.lower(), p) for p in patterns):
                p = os.path.join(dp, n)
                if not os.path.islink(p):
                    out.append(p)
        if not recursive:
            break
    return out


def is_junction(path):
    """A junction or other reparse point (a folder shared with another install): never followed."""
    try:
        return bool(getattr(os.lstat(path), "st_file_attributes", 0) & 0x400)
    except OSError:
        return False


def asked(files, busy):
    """files, one by one; busy() asked now and then, for what it raises: on a slow disk the look at 65,000 files takes minutes."""
    for k, p in enumerate(files):
        if busy and k % 256 == 255:
            busy()
        yield p


def sizes(files):
    """(logical bytes, bytes on disk) of files."""
    logical = disk = 0
    for p in files:
        try:
            logical += os.path.getsize(p)
        except OSError:
            continue
        disk += allocated(p)
    return logical, disk


BATCH_CHARS = 24000   # (compact.exe's command line, well under Windows' 32,767)
BATCH_FILES = 400     # (small batches, so the processes share a folder of 65,000 shader files evenly)


def jobs():
    """SSBU_COMPACT_JOBS, else half the processors (at least 1, at most 8): LZX is one processor's work per
    compact.exe, so the batches run in that many processes at once, below normal priority (measured: 65,000 shader
    files, 3.9 GB, 401 s in one process)."""
    try:
        n = int(os.environ.get("SSBU_COMPACT_JOBS", "0"))
    except ValueError:
        n = 0
    if n <= 0:
        n = min(8, max(1, (os.cpu_count() or 2) // 2))
    return n


def batches(files):
    """[(folder, [names])]: files of at least MIN_SIZE, by folder, in batches under BATCH_CHARS and BATCH_FILES."""
    by_dir = {}
    for p in files:
        try:
            if os.path.getsize(p) >= MIN_SIZE:
                by_dir.setdefault(os.path.dirname(p), []).append(os.path.basename(p))
        except OSError:
            continue
    out = []
    for folder, names in by_dir.items():
        batch, length = [], 0
        for n in names:
            if batch and (length + len(n) + 3 >= BATCH_CHARS or len(batch) >= BATCH_FILES):
                out.append((folder, batch))
                batch, length = [], 0
            batch.append(n)
            length += len(n) + 3
        if batch:
            out.append((folder, batch))
    return out


PRIORITY = 0x00004000   # (BELOW_NORMAL_PRIORITY_CLASS: the PC stays usable; --beside: IDLE_PRIORITY_CLASS)


def compress(files, algo=DEFAULT_ALGO, workers=None, busy=None, flush=False):
    """compact.exe on files, in batches run by `workers` processes at once (jobs()); files already compressed are
    left out. Errors on single files (one in use, say) are ignored: they stay as they were. busy(): while it is true
    (a game runs) no batch is started, and one at work is stopped and done again after it: the file compact.exe was at
    stays as it was, Windows changes over to the compressed copy once it is whole. What busy() raises ends it all. flush (macOS): each on the disk
    itself before it takes the plain one's place, for files a build does not make again."""
    exe = os.path.join(os.environ.get("SystemRoot", r"C:\Windows"), "System32", "compact.exe")
    work = batches([p for p in asked(files, busy) if not stored(p)])
    if not work:
        return
    mac = ["nice", "-n", "10", mac_tool(), "lzfse", *(["--flush"] if flush else [])] if sys.platform == "darwin" else None   # (whatever algo: its best)
    flags = PRIORITY if sys.platform == "win32" else 0

    def one(item):
        folder, names = item
        cmd, how = [*mac, *names] if mac else [exe, "/C", f"/EXE:{algo}", "/I", "/Q", *names], dict(cwd=folder, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=flags)
        if not busy:
            subprocess.run(cmd, **how)
            return
        while True:
            while busy():
                time.sleep(1.0)
            p = subprocess.Popen(cmd, **how)
            try:
                while True:
                    try:
                        p.wait(timeout=0.5)
                        return
                    except subprocess.TimeoutExpired:
                        if busy():
                            break
            finally:
                if p.poll() is None:
                    p.kill()
                    p.wait()

    workers = max(1, min(workers or jobs(), len(work)))
    if workers == 1:
        for item in work:
            one(item)
        return
    from concurrent.futures import ThreadPoolExecutor
    with ThreadPoolExecutor(max_workers=workers) as pool:
        list(pool.map(one, work))


def compact(tree, what, dry=False, algo=None, log=print, busy=None):
    """Compress `what` (names of WHAT) of a tree; the bytes given back. Nothing on Linux."""
    if sys.platform not in ("win32", "darwin"):
        return 0
    total = 0
    for name in [w for w in WHAT if w in what]:
        t0 = time.time()
        files = [p for folder, pats, rec in targets(tree, name) if can_store(folder) for p in files_of(folder, pats, rec)]
        logical, before = sizes(asked(files, busy))
        if not dry and files:
            compress(files, algo or DEFAULT_ALGO, busy=busy, flush=name in ("nro", "images"))
        after = sizes(asked(files, busy))[1] if not dry else before
        total += before - after
        log(f"  {name}: {len(files):,} files, {logical / 2**30:.2f} GB, on disk {before / 2**30:.2f} -> "
            f"{after / 2**30:.2f} GB ({time.time() - t0:.0f} s)")
    return total


def wanted(value):
    """The names SSBU_COMPACT gives (a comma or space list; "all")."""
    what = {w.strip().lower() for w in (value or "").replace(",", " ").split()}
    if "all" in what:
        what |= set(ALL)
    return what & set(WHAT)


SAVE_DISK = "obj,deps,shaders,nro,images,dll"   # (what "Save disk space" compresses when SSBU_COMPACT is not set)


def save_disk_on(tree):
    """The launcher's "Save disk space" (config/save_disk.txt; on with no file in a new install: tools/save_disk.py)."""
    import save_disk
    return save_disk.saving(tree)


def setting(tree):
    """What is stored compressed in this tree: what chosen() names, nothing on a disk that cannot (can_store)."""
    what = chosen(tree)
    return what if what and can_store(tree) else set()


def chosen(tree):
    """SSBU_COMPACT when set (to anything, "" or 0 for nothing: by hand wins), else SAVE_DISK when "Save disk space"
    is on, else nothing."""
    value = os.environ.get("SSBU_COMPACT")
    if value is None:
        value = SAVE_DISK if save_disk_on(tree) else ""
    return wanted(value)


def run_from_env(tree, only=None, log=print, busy=None):
    """For the build and the shader preparation: compress what setting() names (of `only`, when given).
    Never fails: a problem is said and nothing more."""
    try:
        what = chosen(tree)
        if only is not None:
            what &= set(only)
        if not what or sys.platform not in ("win32", "darwin"):
            return 0
        if not can_store(tree):
            log("  (the files stay as they are: this drive's file system cannot store them compressed, NTFS can)")
            return 0
        log(f"  storing files compressed by {'Windows' if sys.platform == 'win32' else 'macOS'} (SSBU_COMPACT: " + ", ".join(sorted(what)) + ")")
        freed = compact(tree, what, algo=os.environ.get("SSBU_COMPACT_ALGO", "").strip().lower() or None, log=log, busy=busy)
        log(f"  {freed / 2**30:.2f} GB given back")
        return freed
    except Exception as e:   # (never a reason to fail what worked)
        log(f"  (nothing compressed: {e})")
        return 0


def main():
    global PRIORITY
    args = sys.argv[1:]
    tree = ROOT
    algo = None
    if "--tree" in args:
        k = args.index("--tree")
        tree = os.path.abspath(args[k + 1])
        del args[k:k + 2]
    if "--algo" in args:
        k = args.index("--algo")
        algo = args[k + 1].lower()
        del args[k:k + 2]
    if "--setting" in args:   # (the installer, after an update that needed no build: what the setting names, if anything)
        busy, later = None, "--later" in args
        if later and not os.path.isfile(os.path.join(tree, LATER)):
            return 0
        if not later and put_off(tree):
            print("  (this disk is slow: the files are stored compressed after the shaders)")
            return 0
        if ("--beside" in args or later) and sys.platform == "win32":
            from shader_aot import game_running
            PRIORITY, busy = 0x00000040, game_running
        for part in (("dll",), ("obj", "c", "deps", "nro", "images") + (("shaders",) if later else ())) if busy else (("obj", "c", "deps", "nro", "images", "dll"),):   # (the game's library before a game is likely to start)
            run_from_env(tree, only=part, busy=busy)
        try:
            os.remove(os.path.join(tree, LATER))
        except OSError:
            pass
        return 0
    dry = "--dry" in args
    names = " ".join(a for a in args if not a.startswith("--"))
    what = wanted(names)
    if not what or algo not in (None, *ALGOS):
        print(__doc__)
        return 1
    if sys.platform != "win32":
        print("nothing to do: this stores files compressed by Windows (NTFS) only")
        return 0
    total = compact(tree, what, dry, algo)
    print(f"{total / 2**30:.2f} GB {'would be ' if dry else ''}given back in {tree}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
