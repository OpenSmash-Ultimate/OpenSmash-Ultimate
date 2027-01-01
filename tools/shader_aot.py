#!/usr/bin/env python3
"""Compile the game's shaders ahead of time, into the renderer's disk cache.

Usage:
  shader_aot.py [--jobs N] [--dry] [--parts] [--no-warm] [--rewarm]
  shader_aot.py --files <file or folder>... [--tree <dir>] [--warm] [--jobs N]

--files takes the programs of loose files instead of data.arc's: .eff, .nushdb and .arc files, or
folders searched for them (a new fighter's folder, a mod's). Their keys not in the cache yet are
compiled, and with --warm every one of their cache files is dated now, so the start's prewarm makes
them: the fighter's effects are ready before its first match instead of compiling while the match
loads (tools/fighter_mod.py --shaders runs this for a fighter folder). The cache is <tree>/dump/shadercache
(default: this checkout's); the "every shader compiled" marker is left as it is.

The game's GPU programs are stored in data.arc as they are uploaded: in the effect files
(.eff), the shader databases (.nushdb) and nested archives (.arc); a few more are built into the
game's main executable (dump/modules/main.reloc.bin). This finds every program there (by its
header word: 256-byte boundaries + 0x30 in effects and archives, 8-byte ones in databases - half
of a database's programs start 8 bytes past a 16-byte one - and 16-byte ones in the executables),
keeps one copy of each, pairs each pixel program with the vertex programs of its file (a vertex
program's outputs are its pixel program's inputs), and has tools/shaderaot.c translate and
compile them all into dump/shadercache, exactly as the renderer would: a program's first
use in the game then loads its DXBC instead of compiling it.

The files are dated 2001-01-01 until the game first uses them, so the start's prewarm only
makes the shaders the game has used. Programs with indirect branches are left out (their key
depends on a draw's constant buffers).
Compute programs (the effects' particles, the main program's skinning) have no header to be found by and
are named by their launch's size too: file_compute finds them by how they begin, and shaderaot --compute
reads the size from their own code (Windows, the Vulkan renderer's SPIR-V only). Without their files, and the
pipelines made of them, the drawing thread waits for each at its first launch, up to 250 ms in a fight.
--dry translates without compiling and compares the keys with the cache that is there.

On Linux, after a successful compile, the cache is drawn once by the game itself
(build-linux/ssbu --warm-shaders dump/shadercache): DXVK then makes each Vulkan pipeline and the
Vulkan driver compiles its GPU code, so the first use in a game does not have to (on Windows the
game draws the cache for AMD's driver itself, when it closes: runtime/gpu_d3d11.c, "first draws").
It is skipped with --no-warm. It draws what warm.done says an earlier run has not; warm.done is
keyed by this game and the graphics driver, so a Mesa, RADV, DXVK or other driver update (which
may empty those caches) draws everything again by itself. --rewarm forces that. A warm pass that fails (no GPU, say) is reported, but does not fail the
compile: the game still works as without it.

How the work is shared out: one discovery pass (shaderaot --dry) lists every key once; the
keys not in the cache yet go into one queue, longest compile first (by the times recorded in
dump/aot/compile_times.txt on earlier runs; keys never timed go first of all, vertex
programs before pixel programs, larger first), and N worker processes (shaderaot --serve) each
pull the next key from it until it is empty, so no worker sits idle while another finishes a
long one. --parts runs the older way instead: the keys split between N processes by hash.
Measured on a 16-thread Linux desktop, 14 processes, a cold cache: 46 min split by hash (the
last 2 % took 16 min, on two processes), 34 min queued on a first run, 33 min with the times
of an earlier run, which is the floor: 450 CPU-minutes over 14, with the two longest compiles,
29 and 20 min each, started first.
"""
import argparse
import collections
import concurrent.futures
import fnmatch
import glob
import hashlib
import json
import os
import re
import shutil
import struct
import queue
import subprocess
import sys
import tempfile
import threading
import time
import traceback
try:
    from compression.zstd import decompress as zstd_decompress   # Python 3.14
except ImportError:                                               # 3.10 to 3.13: the zstandard package
    import zstandard

    def zstd_decompress(data):
        decoder = zstandard.ZstdDecompressor().decompressobj()
        result = decoder.decompress(data)
        # The package accepts partial frames; a truncated game file must count as unreadable.
        if not decoder.eof:
            raise zstandard.ZstdError("incomplete zstd frame")
        return result

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import arc as A    # noqa: E402
import bigdir   # noqa: E402
import shader_ready as R   # noqa: E402
from shaders import card as C, computed, stored   # noqa: E402
from progress import bar, time_left   # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HOST_LINUX = sys.platform.startswith("linux")
# On Linux the game draws with Vulkan, from the same SPIR-V as on Windows; DXVK (Direct3D 11) draws when Vulkan can't here or
# display.ini says so. LINUX: this run prepares DXVK's shaders (vkd3d-shader's DXBC, then warm_pass). main() decides (dxvk_draws).
LINUX = False
# macOS draws with Metal, which makes its own cache as it plays (OpenSmash.Avalonia/Shaders.cs, #542): there is nothing
# to prepare there, and the Windows branch below would look for clang-cl (the setup stopped at 99%, "No such file or
# directory: 'clang-cl'"). main() says so and ends with 0, so the setup finishes.
MACOS = sys.platform == "darwin"
LOW40 = (1 << 40) - 1
MAX_PROGRAM = 0x40000   # as the renderer reads


def is_header(w):
    """A vertex (type 1, shader type 1) or pixel (type 2, shader type 5) program's first word:
    header version 3, SASS version 3."""
    t, v, st, sass = w & 0x1F, (w >> 5) & 0x1F, (w >> 10) & 0xF, (w >> 17) & 0xF
    return v == 3 and sass == 3 and ((t == 1 and st == 1) or (t == 2 and st == 5))


def containers(arc):
    """(extension, (offset, stored size, size, flags)) of every distinct .eff/.nushdb/.arc. A file there is once per region (0x8000) or
    language (0x10000) has an empty entry and then one for each: all of them (left out until 25/12, and with Shulk's effects,
    ef_shulk.eff, 59 programs that listed pipelines are made of)."""
    want = {A.hash40(e): e for e in ("eff", "nushdb", "arc", "nufxlb")}
    seen, out = set(), []
    off, size, count = arc.tab["paths"]
    progress = getattr(containers, "_progress", None)
    last_pct = -1
    for i in range(count):
        if progress and count:
            pct = int(100 * (i + 1) / count)
            if pct != last_pct:
                last_pct = pct
                progress(i + 1, count)
        full, ext = struct.unpack_from("<QQ", arc.t, off + i * size)
        e = want.get(ext & LOW40)
        if not e:
            continue
        try:
            info = arc._entry("info_indices", full >> 40, "<2I")[1]
            to_data, flags = arc._entry("infos", info, "<4I")[2:]
        except struct.error:
            continue
        each = arc.regions if flags & 0x8000 else 5 if flags & 0x10000 else 0
        for where in map(arc._data, range(to_data + 1, to_data + 1 + each) if each else (to_data,)):
            if where and where[0] not in seen:
                seen.add(where[0])
                out.append((e, where))
    return out


READ_TRIES = 3          # a read the disk fails is tried this many times (a flaky SD card can manage the next)
READ_GIVE_UP = 10       # this many files running that the disk can't read: it has stopped answering


class DiskGone(Exception):
    """The disk fails every read (taken out, unmounted, failing): no point going on."""


def read_retried(arc, off, size, pause=0.5):
    """arc.read, tried again after a disk's read error; the error once every try failed."""
    for attempt in range(READ_TRIES):
        try:
            return arc.read(off, size)
        except OSError:
            if attempt == READ_TRIES - 1:
                raise
            time.sleep(pause)


# the first two bytes of every word is_header takes (the second's top bits are flags: MRT, kills pixels)
HEADER_START = re.compile(rb"\x61[\x04\x44\x84\xc4]|\x62[\x14\x54\x94\xd4]")


def add_file(programs, ids, data, step, start):
    """The programs in one file's bytes (at start + a multiple of step) into programs/ids, each
    pixel program paired with every vertex program of the file: the one before it is right for
    only about 60 % of the cache's pairs, the file's for about 95 % (the game has only a few dozen
    distinct vertex output masks, so this stays small)."""
    add_blobs(programs, ids, [(hashlib.blake2b(blob, digest_size=16).digest(), stage, blob)
                              for stage, blob in file_programs(data, step, start)])


def file_programs(data, step, start):
    """[(stage, bytes)] of the programs in one file's bytes, in order: placed_programs without their places."""
    return [(stage, blob) for _at, stage, blob in placed_programs(data, step, start)]


def placed_programs(data, step, start):
    """[(offset, stage, bytes)] of the programs in one file's bytes (at start + a multiple of step), in order. A picture may hold a header's
    first bytes too: with nothing where the code begins (0x50) it is no program."""
    mv = memoryview(data)
    at = [k for k in (m.start() for m in HEADER_START.finditer(data))
          if k >= start and (k - start) % step == 0 and k < len(data) - 0x60 and is_header(int.from_bytes(mv[k:k + 4], "little")) and any(mv[k + 0x50:k + 0x60])]
    out = []
    for j, k in enumerate(at):
        end = min(len(data), k + MAX_PROGRAM, at[j + 1] if j + 1 < len(at) else len(data))
        blob = bytes(mv[k:end])
        out.append((k, 0 if blob[0] & 0x1F == 1 else 1, blob))
    return out


# A compute program is code alone, without a header. The game's all begin by numbering their thread: S2R of the group's and
# of the thread's number (this is the thread's, SR_TID.X, without the register it goes to), then ISCADD of the two.
COMPUTE_THREAD = bytes.fromhex("17020000c8f0")
PROGRAM_END = re.compile(rb"\x0f\x00[\x07\x87]\xff\xff\x0f\x40\xe2")   # (the branch to itself after a program's last instruction)
COMPUTE_HEAD = 0x48   # (the thread's number is read within a program's first instructions)


def file_compute(data, step):
    """[(sure, bytes)] of what may be compute programs in one file's bytes. In effects and archives they are on 256-byte
    boundaries: sure. In databases and executables on 8-byte ones, with nothing to say where: each place it could be
    comes, not sure, and shaderaot keeps the one whose key the shipped list of pipelines names."""
    out = []
    at = data.find(COMPUTE_THREAD)
    while at >= 0:
        read = at - 2   # (the instruction's first byte)
        if read >= 0 and read % 8 == 0:
            if step == 256:
                starts = [read & ~255] if 0 < read % 256 <= COMPUTE_HEAD else []
            else:
                starts = [k for k in range(read - 8, max(-1, read - COMPUTE_HEAD - 1), -8) if (read - k) // 8 % 4]
            # (every fourth word from the first is a scheduling word: its top bit is 0)
            starts = [k for k in starts if not data[k + 7] & 0x80]
            for k in starts:
                ends = (m.end() - k for m in PROGRAM_END.finditer(data, read, k + MAX_PROGRAM))
                size = next((n for n in ends if n % 8 == 0 and (n // 8 - 1) % 4), 0)   # (not those bytes inside other words)
                if size:
                    out.append((step == 256, bytes(data[k:k + size])))
        at = data.find(COMPUTE_THREAD, at + 1)
    return out


def add_compute(compute, data, step):
    """file_compute's programs into compute, {digest: (sure, bytes)}."""
    for sure, blob in file_compute(data, step):
        key = hashlib.blake2b(blob, digest_size=16).digest()
        if sure or key not in compute:
            compute[key] = (sure, blob)


def add_blobs(programs, ids, found):
    """add_file's second half: one file's programs, as [(digest, stage, bytes)], into programs/ids."""
    here = ([], [])
    for key, stage, blob in found:
        pid = ids.get(key)
        if pid is None:
            pid = ids[key] = len(programs)
            programs.append([stage, blob, set()])
        here[stage].append(pid)
    for pid in here[1]:
        programs[pid][2].update(here[0])


def list_jobs():
    """SSBU_AOT_LIST_JOBS, else half the processors (at least 1, at most 6): processes that look for the programs."""
    try:
        n = int(os.environ.get("SSBU_AOT_LIST_JOBS", "0"))
    except ValueError:
        n = 0
    if HOST_LINUX and n <= 0:   # (every core: a player waits for the list, some seconds; two beside a build)
        return 2 if os.environ.get("SSBU_AOT_EARLY") else min(6, os.cpu_count() or 2)
    return n if n > 0 else min(6, max(1, (os.cpu_count() or 2) // 2))


def _scan_share(cfg, base, boxes, with_compute=False):
    """(a worker of find_programs) The programs of these container files: ({digest: (stage, bytes)}, [[digest]] of each
    file in order, add_compute's of them all, what they say of the pipelines). A file that can't be read or decompressed raises: find_programs then does it all itself, with its
    retries and counts."""
    image = A.RomfsImage(cfg)
    known, files, compute, said = {}, [], {}, computed.Said()
    try:
        for ext, (off, stored, size, flags) in boxes:
            data = image.read(base + off, stored)
            if flags & 3:
                data = A.zstd_decompress(data, size)
            here, places = [], {}
            for at, stage, blob in container_programs(ext, data):
                key = hashlib.blake2b(blob, digest_size=16).digest()
                known.setdefault(key, (stage, blob))
                here.append(key)
                places[at] = key
            files.append(here)
            said.read(ext, data, places)
            if with_compute and ext != "nufxlb":
                add_compute(compute, data, 8 if ext == "nushdb" else 256)
    finally:
        image.close()
    return known, files, compute, said


def container_programs(ext, data):
    """placed_programs of a container file, by its kind."""
    return [] if ext == "nufxlb" else placed_programs(data, *((8, 0) if ext == "nushdb" else (256, 0x30)))


def scan_parallel(cfg, boxes, report, compute=None, said=None):
    """Each file's programs, in the files' order, by list_jobs() processes: an iterator of [(digest, stage, bytes)]; compute,
    a dict: their compute programs into it; said (computed.Said): what the files say of the pipelines. None when it is not worth it, or when any file could not be read."""
    jobs = list_jobs()
    if not cfg or jobs <= 1 or len(boxes) < 200:
        return None
    from concurrent.futures import ProcessPoolExecutor
    image = A.RomfsImage(cfg)
    try:
        base = A.data_arc_offset(image)
    finally:
        image.close()
    shares, share, held = [], [], 0
    for item in boxes:   # (about 64 MB of stored data or 500 files each)
        share.append(item)
        held += item[1][1]
        if held >= 64 << 20 or len(share) >= 500:
            shares.append(share)
            share, held = [], 0
    if share:
        shares.append(share)
    known, files, launched = {}, [], {}
    try:
        with ProcessPoolExecutor(min(jobs, len(shares))) as pool:
            for job in [pool.submit(_scan_share, cfg, base, share, compute is not None) for share in shares]:
                more, some, launches, told = job.result()
                known.update((k, v) for k, v in more.items() if k not in known)
                files += some
                if said is not None:
                    said.add(told)
                launched.update((k, v) for k, v in launches.items() if v[0] or k not in launched)
                report(len(files))
    except Exception as e:   # (a disk's error, a damaged file, a process that could not start)
        print(f"  the shader files are read one at a time ({type(e).__name__}: {e})", flush=True)
        return None
    if compute is not None:
        compute.update((k, v) for k, v in launched.items() if v[0] or k not in compute)
    return ([(key, *known[key]) for key in here] for here in files)


MODULES = ("main", "sdk", "subsdk0")


def module_images(tree):
    """The game's executables as loaded (<tree>/dump/modules/<name>.reloc.bin) that are there: some
    programs are built into main (the menus', the title's, the screen's own passes)."""
    paths = [os.path.join(tree, "dump", "modules", name + ".reloc.bin") for name in MODULES]
    return [p for p in paths if os.path.isfile(p)]


def find_programs(arc, read_errors=None, pause=0.5, modules=(), progress=None, cfg=None, compute=None, said=None):
    """Distinct programs: list of [stage, bytes, set of paired vertex program ids], and how many
    files could not be read. A file the disk can't read is left out (its shaders compile when the
    game first uses them, as without this tool); read_errors, a list, gets each such error.
    modules: executables' images, scanned too (their programs on 16-byte boundaries; one that
    isn't one - no end within MAX_PROGRAM - shaderaot leaves out). cfg: the romfs.cfg `arc` reads, for several
    processes to read the files at once (scan_parallel): the same programs in the same order. compute, a dict, gets the
    compute programs (add_compute). said (computed.Said) gets what the files say of their pipelines, by the programs' digests, and
    their numbers in the list returned."""
    programs, ids = [], {}
    unread, failing, seen = 0, 0, 0
    mods = list(modules)
    containers._progress = (lambda done, total: progress("listing", done, total)) if progress else None
    try:
        found = list(containers(arc))
    finally:
        containers._progress = None
    boxes = [item for item in found if item[1][1] and item[1][2]]
    total = len(mods) + len(boxes)
    last_pct = -1

    def tick():
        nonlocal seen, last_pct
        seen += 1
        if not progress or total <= 0:
            return
        pct = int(100 * seen / total)
        if seen == 1 or seen == total or pct != last_pct:
            last_pct = pct
            progress("reading", seen, total)

    if progress:
        progress("reading", 0, total)
    for path in mods:
        with open(path, "rb") as f:
            data = f.read()
        add_file(programs, ids, data, 16, 0)
        if compute is not None:
            add_compute(compute, data, 16)
        tick()
    ready = scan_parallel(cfg, boxes, lambda done: progress("reading", len(mods) + done, total) if progress else None, compute, said)
    if ready is not None:
        for found in ready:
            add_blobs(programs, ids, found)
        if said is not None:
            said.number(ids)
        return programs, 0
    for ext, (off, stored, size, flags) in boxes:
        try:
            data = read_retried(arc, off, stored, pause)
            failing = 0
        except OSError as e:
            unread += 1
            failing += 1
            if read_errors is not None:
                read_errors.append(e)
            tick()
            if failing >= READ_GIVE_UP:
                raise DiskGone(e) from e
            continue
        if flags & 3:
            try:
                data = zstd_decompress(data)
            except Exception:
                unread += 1
                tick()
                continue
        placed = [(at, hashlib.blake2b(blob, digest_size=16).digest(), stage, blob) for at, stage, blob in container_programs(ext, data)]
        add_blobs(programs, ids, [p[1:] for p in placed])
        if said is not None:
            said.read(ext, data, {at: key for at, key, _stage, _blob in placed})
        if compute is not None and ext != "nufxlb":
            add_compute(compute, data, 8 if ext == "nushdb" else 256)
        tick()
    if said is not None:
        said.number(ids)
    return programs, unread


LOOSE_EXT = {".eff": (256, 0x30), ".arc": (256, 0x30), ".nushdb": (8, 0)}


def loose_files(paths):
    """The .eff / .arc / .nushdb files among paths (folders searched), sorted."""
    out = []
    for p in paths:
        if os.path.isdir(p):
            for d, _dirs, names in os.walk(p):
                out += [os.path.join(d, n) for n in names if os.path.splitext(n)[1].lower() in LOOSE_EXT]
        elif os.path.splitext(p)[1].lower() in LOOSE_EXT:
            out.append(p)
    return sorted(set(out))


def find_loose_programs(files, compute=None):
    """Distinct programs of loose files, as find_programs makes them from data.arc."""
    programs, ids = [], {}
    for path in files:
        with open(path, "rb") as f:
            data = f.read()
        step, start = LOOSE_EXT[os.path.splitext(path)[1].lower()]
        add_file(programs, ids, data, step, start)
        if compute is not None:
            add_compute(compute, data, step)
    return programs


def warm(exe, pack, cache):
    """Every key of the pack whose file is in the cache dated now (the runtime's prewarm makes the files
    the game has used, newest first: gpu_d3d11.c prewarm_main). -> (dated, keys)."""
    keys, _untranslated = discover(exe, pack, cache)
    version, now, dated = dxbc_version(), time.time(), 0
    for k in keys:
        path = os.path.join(cache, cache_file_name(k, version))
        if os.path.exists(path):
            os.utime(path, (now, now))
            dated += 1
    return dated, len(keys)


def read_error_text(errors, tree=None):
    """What to say about the files the disk could not read."""
    files = list(dict.fromkeys(e.filename for e in errors if getattr(e, "filename", None)))
    why = errors[0].strerror or str(errors[0])
    lines = [f"The disk could not read {len(errors)} of the game's files ({why}"
             + (f", in {', '.join(files)}" if files else "") + "). Their shaders are left out: they compile when the game "
             "first uses them, as they would without this. The rest go ahead.",
             "A read error comes from the disk itself: most often an SD card or drive that is failing or not seated "
             "well, or a damaged copy of that file. The game can stop with the same error when it needs those files."]
    dump = os.path.join(os.path.abspath(tree or ROOT), "dump") + os.sep
    if any(os.path.abspath(f).startswith(dump) for f in files):
        lines.append("That file is a copy OpenSmash made: delete it and run the installer again to make it afresh.")
    if HOST_LINUX:
        lines.append("The system's own record of the error: sudo dmesg | grep -i error")
    return "\n".join(lines)


def write_pack(programs, path):
    with open(path + ".tmp", "wb") as f:   # (put in place whole)
        f.write(b"SAOT" + struct.pack("<I", len(programs)))
        for stage, blob, pairs in programs:
            pairs = sorted(pairs)
            f.write(struct.pack(f"<3I{len(pairs)}I", stage, len(blob), len(pairs), *pairs))
            f.write(blob)
    os.replace(path + ".tmp", path)


def store_pack(path):
    """The pack stored compressed as soon as it is written (0.40 GB to 0.12, 5 s) when "Save disk space" stores the shaders,
    beside what reads it: Windows lets others open and read a file it is storing. What it does not finish the run over all
    of them does at the end (store_shaders)."""
    if not stored_as():
        return

    def store():
        try:
            import compact
            compact.compress([path], stored_as())
        except Exception:   # (never a reason to fail the shaders)
            pass
    threading.Thread(target=store, daemon=True).start()


def compute_pack(pack):
    """The compute programs' pack beside the others' (programs.pack: programs_compute.pack)."""
    return os.path.splitext(pack)[0] + "_compute.pack"


def write_compute_pack(compute, path):
    """"SAOC", how many keys and programs, the compute keys the shipped list of pipelines names, then each program: sure
    (file_compute), its length, its bytes."""
    listed = sorted(listed_compute(os.path.join(ROOT, "media", "vulkan_pipelines.warm")))
    with open(path, "wb") as f:
        f.write(b"SAOC" + struct.pack(f"<2I{len(listed)}Q", len(listed), len(compute), *listed))
        for sure, blob in compute.values():
            f.write(struct.pack("<2I", sure, len(blob)) + blob)


def build_tool(exe):
    sources = [os.path.join(ROOT, "tools", "shaderaot.c"), os.path.join(ROOT, "runtime", "gpu_shader.c")]
    headers = [os.path.join(ROOT, "runtime", n) for n in ("host.h", "gpu_shader.h", "gpu_shader_cache.h", "gpu_shader_info.h")]
    if HOST_LINUX:   # (--spirv: the same translator as Windows', linked in; vkd3d-shader for what it doesn't know, and for DXVK)
        sources += [os.path.join(ROOT, "runtime", "linux", "d3dcompile_vkd3d.c"), os.path.join(ROOT, "tools", "glslang_shim.c")]
        headers += [os.path.join(ROOT, "tools", n) for n in ("hlsl_spirv.h", "spirv_simplify.h")]
    # (--spirv: the Vulkan back end's translator; on Windows through ssbu_glslang.dll beside the tool)
    sources.append(os.path.join(ROOT, "runtime", "gpu_spirv.c"))
    headers.append(os.path.join(ROOT, "runtime", "gpu_spirv.h"))
    if os.path.exists(exe) and os.path.getmtime(exe) > max(os.path.getmtime(p) for p in sources + headers):
        return
    os.makedirs(os.path.dirname(exe), exist_ok=True)
    if HOST_LINUX:
        build_tool_linux(exe, sources)
        return
    import cc
    # (/U: gpu_spirv.c without its vkd3d-shader half, whose library a build that has it would need linked here)
    r = subprocess.run([cc.CLANG, "/nologo", "/O2", *cc.LINK_FLAGS, *cc.CFLAGS, "/USSBU_HAVE_VKD3D", *sources, "/Fe" + exe, "/link", *cc.LINK_OPTIONS,
                        "d3dcompiler.lib"],
                       capture_output=True, text=True, cwd=os.path.dirname(exe))
    if r.returncode:
        raise SystemExit("cannot build shaderaot:\n" + (r.stdout + r.stderr)[-3000:])


SPIRV = None   # (main: the start of the SPIR-V files' names, "g<version>.<library>", when they are made too)


def spirv_names(exe, log=print):
    """Whether the tool can make the Vulkan back end's SPIR-V too (Windows: ssbu_glslang.dll beside it, which
    the game's build puts in build\\ and tools/glslang_lib.py makes when deps/glslang is there): the start of
    its files' names (shaderaot --spirv-version, "g<version>.<library>"), else None."""
    if LINUX or os.environ.get("SSBU_AOT_SPIRV") == "0":
        return None
    try:
        if not HOST_LINUX:
            import glslang_lib
        if not HOST_LINUX and glslang_lib.have():
            glslang_lib.build(os.path.join(os.path.dirname(exe), glslang_lib.DLL_NAME), log=lambda *_: None)
        r = subprocess.run([exe, "--spirv-version"], capture_output=True, text=True, timeout=60)
    except (OSError, SystemExit, subprocess.SubprocessError, ImportError):
        return None
    m = re.fullmatch(r"g\d+\.[0-9a-f]{8}", r.stdout.strip())
    if r.returncode or not m:
        return None
    log("the Vulkan renderer's shaders (SPIR-V) are made too")
    return m.group(0)


def translator_again(exe):
    """(Windows) The Vulkan translator is not there: the setup could not download it (0.6.4-rc.5, one PC without GitHub for a moment), Vulkan does
    not start without it, and Direct3D 11's shaders were made instead, for hours. Fetched once more, unless Direct3D 11 was chosen."""
    if LINUX or HOST_LINUX or sys.platform != "win32" or os.environ.get("SSBU_AOT_SPIRV") == "0" or os.environ.get("SSBU_AOT_BY_GAME") \
            or os.environ.get("SSBU_AOT_EARLY") or renderer_is_d3d11():
        return False
    try:
        import glslang_lib
        dll = os.path.join(os.path.dirname(exe), glslang_lib.DLL_NAME)
        if os.path.exists(dll):   # (there, and it does not answer: another fault)
            return False
        print("the Vulkan renderer's shader translator is not there (it could not be downloaded): once more", flush=True)
        return bool(glslang_lib.ensure(dll, log=lambda m: print(m, flush=True)))
    except (Exception, SystemExit) as e:
        print(f"  not to be had: {type(e).__name__}: {e}", flush=True)
        return False


def tool_command(exe, pack, cache, *more):
    """shaderaot's command line, with --spirv when the SPIR-V is made too."""
    return [exe, pack, cache, *more, *(["--spirv"] if SPIRV else [])]


def build_tool_linux(exe, sources):
    """On Linux the renderer's D3DCompile is vkd3d-shader (runtime/linux/d3dcompile_vkd3d.c): the tool
    is linked with it, so that it makes the same DXBC the game would."""
    sys.path.insert(0, os.path.join(ROOT, "tools", "linux"))
    import toolchain as T
    vkd3d = os.path.join(T.VKD3D_BUILD, "linux", "libvkd3d-shader.a")
    if not T.vkd3d_current():
        print("the shader compiler (vkd3d-shader), once:", flush=True)
        if subprocess.run([sys.executable, os.path.join(ROOT, "tools", "linux", "build_vkd3d.py"), "linux"]).returncode:
            raise SystemExit("vkd3d-shader could not be built (see above)")
    includes = ["-I", os.path.join(ROOT, "runtime", "linux", "include"), "-I", os.path.join(T.DXVK_INCLUDE, "windows"),
                "-I", os.path.join(T.DXVK_INCLUDE, "directx"), "-I", os.path.join(T.SYSROOT, "usr", "include", "SDL2"),
                "-I", os.path.join(T.VKD3D_SRC, "include")]
    r = subprocess.run([T.CLANG, "-O2", *T.CFLAGS, "-D_GNU_SOURCE", "-D_REENTRANT", "-DSSBU_HAVE_VKD3D", "-DSSBU_OWN_SPIRV", "-DSSBU_NO_GLSLANG", *includes, *sources, vkd3d, "-fuse-ld=lld",
                        "-no-pie", "-lm", "-lpthread", "-ldl", "-o", exe], capture_output=True, text=True)
    if r.returncode:
        raise SystemExit("cannot build shaderaot:\n" + (r.stdout + r.stderr)[-3000:])


def default_jobs():
    """One process per core but two (the PC stays usable), and as many as the RAM holds: each
    reads the whole pack of programs (about 0.4 GB) and translates them."""
    jobs = max(1, (os.cpu_count() or 2) - 2)
    if HOST_LINUX:
        try:
            gb = os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES") / (1 << 30)
            jobs = min(jobs, max(1, int(gb // 2)))
        except (ValueError, OSError):
            pass
    return jobs


# (Windows priority class, Linux nice). Never above normal: high was Windows' high class on every core, which left
# nothing to the launcher's window (its bar stayed at 0 while the shaders compiled) or to a game started meanwhile
# (it stopped as Direct3D started, on a 4-core laptop). High is every core at normal priority instead.
_PRIORITY = {
    "low": (0x00004000, 10),
    "medium": (0x00000020, 0),
    "high": (0x00000020, 0),
}


def apply_priority(name):
    """This process, and Popen arguments so the compile workers match. Unknown names are low."""
    cls, nice = _PRIORITY.get(name, _PRIORITY["low"])
    if os.name != "nt":   # (Linux, and macOS where ctypes has no windll: #542)
        try:
            os.nice(nice)
        except OSError:
            pass
        return {"preexec_fn": (lambda n: (lambda: os.nice(n)))(nice)}
    import ctypes
    ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), cls)
    return {"creationflags": cls}


_POPEN_PRIORITY = None    # (main: apply_priority's Popen arguments, for every worker)
PRIORITY_SAID = "low"


def low_priority():
    """Popen's arguments for the compile workers: the --priority main applied, else below normal."""
    if _POPEN_PRIORITY is not None:
        return dict(_POPEN_PRIORITY)
    if HOST_LINUX:
        return {"preexec_fn": lambda: os.nice(10)}
    return {"creationflags": getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)}


def jobs_for(priority, jobs):
    """How many compile processes. An explicit --jobs wins; otherwise high uses every core."""
    if jobs:
        return jobs
    cpus = os.cpu_count() or 2
    if priority == "high":
        return max(1, cpus)
    if priority == "medium":
        return max(1, cpus - 1)
    return default_jobs()


WARM_GAME_STARTED = 3   # (ssbu --warm-shaders' exit code when a game started: runtime/gpu_d3d11.c WARM_GAME_LOCK)


WARM_CUT_SHORT = 4      # (its exit code when it was asked to stop: what it drew is in warm.done)
WARM_TRIES = 3          # (passes that failed before the launcher no longer starts one by itself)


def warm_state(cache, state=None):
    """Linux: how the warm pass stands (<cache>/warm.state), which the launcher reads (Shaders.cs WarmPending):
    "pending N" from its start until it has drawn everything (N passes failed), "done", "failed" after WARM_TRIES, or
    "skipped" (--no-warm). complete.txt says only that the shaders are compiled: a pass that was cut short - the
    launcher closed, the PC off - was never taken up again, and every driver compile was left to the matches.
    With state: written. Returns the state's two words."""
    path = os.path.join(cache, "warm.state")
    if state:
        try:
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                f.write(state + "\n")
        except OSError as e:
            print(f"warm: {path} could not be written: {e}", flush=True)
    try:
        with open(path, encoding="utf-8") as f:
            word, _, n = f.read().strip().partition(" ")
            return word, int(n) if n.isdigit() else 0
    except OSError:
        return "", 0


def warm_pass(cache, rewarm):
    """warm_shaders, with warm.state around it."""
    word, failed = warm_state(cache)
    failed = failed if word == "pending" else 0
    warm_state(cache, f"pending {failed}")
    code = warm_shaders(cache, rewarm)
    if code is None:   # (stopped: goes on at the next start)
        return False
    failed = 0 if code else failed + 1
    warm_state(cache, "done" if code else "failed" if failed >= WARM_TRIES else f"pending {failed}")
    return code


def warm_count(line):
    """(drawn and kept, of how many) from a line of ssbu --warm-shaders, or None."""
    m = re.match(r"\[warm\] (?:\d+/(\d+) drawn|all (\d+) drawn; waiting for the last batch) \((\d+) finished", line)
    if m:
        return int(m[3]), int(m[1] or m[2])
    m = re.match(r"\[warm\] (\d+) shaders to draw on .*\((\d+) already done\)", line)
    if m:
        return int(m[2]), int(m[1]) + int(m[2])
    m = re.match(r"\[warm\] all (\d+) (?:drawn; writing|shaders were drawn)", line)
    return (int(m[1]), int(m[1])) if m else None


def warm_shaders(cache, rewarm):
    """Linux: draw every shader of the cache once through DXVK (ssbu --warm-shaders). DXVK and the
    Vulkan driver then have each program's pipeline and GPU code before the game first uses it.
    Its lines ([warm] ...) go to this console as they come; True when it warmed, None when it was stopped. While a game runs
    (game_running) the pass waits, and a game that starts stops it (exit code WARM_GAME_STARTED):
    once the game has closed it carries on from what warm.done says was drawn."""
    exe = os.path.join(ROOT, "build-linux", "ssbu")
    what = "DXVK/Vulkan"
    if not os.path.isfile(exe):
        print(f"warm: skipped: {os.path.relpath(exe, ROOT)} is not there (build the game first); the cache is compiled, "
              "and the game will make the driver's code as it first uses each shader", flush=True)
        return False
    while True:
        if game_running(cache):
            print("warm: paused: the game is running; the warm pass goes on when it closes", flush=True)
            since = time.time()
            while game_running(cache):
                if RUN:
                    RUN.waiting("Waiting until the game is closed", since)
                time.sleep(PAUSE_POLL * 2)
            print("warm: the game has closed: the warm pass goes on", flush=True)
        cmd = [exe, "--warm-shaders", cache] + (["rewarm"] if rewarm else [])
        print(f"warm: drawing the cache once through {what} so the first use does not compile it"
              + (" (rewarm: every shader again)" if rewarm else ""), flush=True)
        try:
            proc = subprocess.Popen(cmd, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                    text=True, bufsize=1, **low_priority())
        except OSError as e:
            print(f"warm: not warmed: cannot start {os.path.relpath(exe, ROOT)}: {e}", flush=True)
            return False
        tail, before = [], None
        if RUN:   # (the launcher's bar: this part can take longer than the files, and nothing was said of it, #869)
            RUN.say("The graphics driver's part")
        try:
            for line in proc.stdout:
                line = line.rstrip()
                count = RUN and warm_count(line)
                if count:
                    before = count[0] if before is None else before
                    RUN.progress("warm", *count, new=count[0] - before)
                if line:
                    tail.append(line)
                    if len(tail) > 20:
                        tail.pop(0)
                # (DXVK's device setup logs at info level: keep the console to the warm progress,
                # its warnings and errors, not a page for each of its threads' devices)
                if line.startswith(("[warm]", "warm:", "[gfx]", "warn:", "err:")):
                    print(line, flush=True)
            code = proc.wait()
        except KeyboardInterrupt:
            proc.terminate()
            try:
                proc.wait(10)
            except subprocess.TimeoutExpired:
                proc.kill()
            print("warm: stopped; the compiled shaders are kept", flush=True)
            return None
        if code == WARM_GAME_STARTED:
            rewarm = False   # (what it drew is in warm.done: the next pass carries on from there)
            continue
        break
    if code == WARM_CUT_SHORT:
        print("warm: stopped; the next run goes on from there", flush=True)
        return None
    if code:
        if tail:
            print("warm: last output before failure:", flush=True)
            for l in tail[-10:]:
                print("  " + l, flush=True)
        print(f"warm: not warmed (the warm pass stopped with code {code}); the compiled shaders are kept, "
              "and the game will make the driver's code as it first uses each shader", flush=True)
        return False
    print(f"warm: warmed: {what}'s pipelines and the driver's GPU code are in their caches", flush=True)
    return True


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[1])
    ap.add_argument("--jobs", type=int, default=0)
    ap.add_argument("--priority", choices=("low", "medium", "high"), default="low")
    ap.add_argument("--dry", action="store_true")
    ap.add_argument("--parts", action="store_true", help="split the keys between the processes by hash (the older way)")
    warm_args = ap.add_mutually_exclusive_group()
    warm_args.add_argument("--no-warm", action="store_true",
                           help="do not draw the cache through the graphics driver after compiling")
    warm_args.add_argument("--rewarm", action="store_true",
                           help="draw every shader through the driver again, even ones warm.done has "
                                "(a driver update does this by itself)")
    warm_args.add_argument("--warm-only", action="store_true",
                           help="Linux: only draw what the last warm pass left, nothing is compiled (the launcher, when "
                                "that pass was cut short)")
    ap.add_argument("--files", nargs="+", help="loose .eff/.nushdb/.arc files or folders instead of data.arc")
    ap.add_argument("--tree", default=ROOT, help="with --files: the tree whose dump/shadercache gets the files")
    ap.add_argument("--warm", action="store_true", help="with --files: date their cache files now (the start's prewarm makes them)")
    ap.add_argument("--no-spirv", action="store_true", help="leave out the Vulkan renderer's SPIR-V files (Windows makes them "
                    "when ssbu_glslang.dll is there; SSBU_AOT_SPIRV=0 does the same)")
    ap.add_argument("--forget-stale", action="store_true", help="only remove complete.txt when its SPIR-V names are not "
                    "the ones the built game reads, so that the launcher asks for Prepare Shaders again")
    ap.add_argument("--early", action="store_true", help="beside the end of a first build (tools/build_game.py): the list and the "
                    "known shaders alone, going on from which the installer's own run starts")
    ap.add_argument("--menus", action="store_true", help="Linux: what the first menus draw with (the known shaders and the menus' "
                    "pipelines), then end: the player can play, and a later run makes the rest in the background")
    ap.add_argument("--by-game", action="store_true", help="run by the game itself at its start (runtime/gpu_vk.c), which "
                    "waits for this and needs the processors: the pause while a game runs is left out")
    ap.add_argument("--state", action="store_true", help="only say whether every shader is prepared for this PC as it is now: one "
                    "line of JSON (tools/shader_ready.py), exit code 0. Reads only")
    a = ap.parse_args()
    if a.state:
        return say_state()
    if MACOS:
        if a.files or a.forget_stale or a.dry or a.early or a.menus or a.warm_only or a.no_warm or a.by_game:
            print("macOS draws with Metal: nothing to do here for this option", flush=True)
            return 0
        apply_priority(a.priority)
        folder_moved()
        return mac_side().prepare(ROOT, os.path.join(ROOT, "dump", "shadercache"), a.rewarm)
    if a.by_game:
        os.environ["SSBU_AOT_BY_GAME"] = "1"
    if a.forget_stale:
        forget_stale_marker()
        return 0
    if a.no_spirv:
        os.environ["SSBU_AOT_SPIRV"] = "0"
    make_for(cards_now(os.path.join(ROOT, "dump", "shadercache"), again=True))
    if a.early:
        os.environ["SSBU_AOT_EARLY"] = "1"
    if a.files:
        return main_files(a)
    tree = ROOT
    global _POPEN_PRIORITY, PRIORITY_SAID, PREP, LINUX
    LINUX = dxvk_draws(os.path.join(tree, "dump", "shadercache"))
    if a.by_game and HOST_LINUX:
        go_with_parent()
    _POPEN_PRIORITY, PRIORITY_SAID = apply_priority(a.priority), a.priority
    t0 = time.time()
    cache = os.path.join(tree, "dump", "shadercache")
    if share_on() and not a.dry:   # (one preparation at a time: the launcher's background one, or a game's own)
        os.makedirs(cache, exist_ok=True)
        PREP = PrepareLock(cache)
        whole = not (a.by_game or a.early or a.menus or a.warm_only)   # (the run that prepares everything: prepared.json is its)
        was = R.load(cache) if whole else None
        if whole and not (was and was["state"] == "running" and R.alive(was)):
            run_begin(cache)
        waited = not PREP.acquire()
        if waited:
            since = time.time()

            def pause(seconds):
                if RUN:
                    RUN.waiting("Waiting for another preparation", since)
                time.sleep(seconds)
            if not PREP.wait(sleep=pause):
                PREP = None
                return RUN.stopped() if RUN else R.STOPPED
        if whole and waited and R.answer(cache, state_parts(cache=cache))["state"] == "ready":
            print("every shader was prepared meanwhile by the other preparation: nothing to do", flush=True)
            PREP.release()
            PREP = None
            return RUN.end() if RUN else 0
        if whole and not RUN:
            run_begin(cache)
        if a.by_game and vulkan_ready(cache, spirv_expected(tree)):
            print("the Vulkan renderer's shaders were prepared meanwhile by the other preparation: nothing to do", flush=True)
            PREP.release()
            PREP = None
            return 0
    try:
        if a.warm_only and LINUX:
            return 0 if warm_pass(cache, False) else 1
        if a.warm_only and HOST_LINUX:   # (the launcher, when the driver's pipelines were cut short: warm_state)
            return 0 if pipelines_linux(cache) else 1
        try:
            folder_moved()
            code = only_the_driver(a, tree, cache, t0)
            if code is None:
                code = prepare(a, tree, cache, t0)
        except KeyboardInterrupt:
            print("\n" + STOPPED, flush=True)
            return RUN.stopped() if RUN else 1
        except (SystemExit, Exception) as e:   # (said here, so that the launcher can say it too)
            if not RUN or isinstance(e, SystemExit) and not isinstance(e.code, str):
                raise
            if not isinstance(e, SystemExit):
                traceback.print_exc()
            else:
                print(e.code, flush=True)
            fail("program" if isinstance(e, (SystemExit, ImportError, FileNotFoundError, PermissionError)) else "other", " ".join(str(e).split()))
            code = 1
        return run_end(cache, code)
    finally:
        if PREP:
            PREP.release()
            PREP = None


# ---- what the launchers read (tools/shader_ready.py) --------------------------------------------------------------------
RUN = None       # (this run's prepared.json, when it prepares everything)
FAILED = None    # ((code, why): the first thing that went wrong in this run)
DISK_LOW = 150 << 20
UNWRITTEN = 0       # (shader files that could not be written in this run)
UNTRANSLATED = {}   # (programs the translator or its compiler gave up on: {key: its line})


def unwritten(n):
    """That many files could not be written: this run has failed, whatever else it makes. The next one makes these, and has the driver
    make their pipelines."""
    global UNWRITTEN, FAILED
    if not n:
        return
    if UNWRITTEN and FAILED and FAILED[1].endswith(" could not be written"):   # (said before in this run: with these)
        FAILED = None
    UNWRITTEN += n
    print(f"{n:,} shader files could NOT be written", flush=True)
    cache = os.path.join(ROOT, "dump", "shadercache")
    fail("disk_full" if disk_low(cache) else "other", f"{UNWRITTEN:,} shader files could not be written")


def untranslated_told():
    """The programs that cannot be translated, by name: the same on every PC, so a fault to be found before a release. Not a reason to fail."""
    for line in UNTRANSLATED.values():
        print(f"cannot be translated: {line}", flush=True)
    if RUN:
        RUN.missing({R.UNTRANSLATED: len(UNTRANSLATED)}, UNTRANSLATED.values())


def fail(code, why):
    global FAILED
    FAILED = FAILED or (code, why)


def disk_low(cache):
    try:
        return shutil.disk_usage(cache).free < DISK_LOW
    except OSError:
        return False


def run_begin(cache):
    global RUN
    parts = state_parts(cache=cache)
    os.makedirs(cache, exist_ok=True)
    RUN = R.Run(cache, parts or {})
    RUN.beat()


def run_end(cache, code):
    """prepared.json's last word, and this run's exit code (shader_ready.EXIT)."""
    if not RUN:
        return code
    if not code and not FAILED:
        parts = state_parts(cache=cache)
        if parts:
            RUN.made_for(parts)   # (as --state asks: a tool built meanwhile, a driver put in during the run)
            return RUN.end()
        fail("program", "a file of OpenSmash is missing")
    kind, why = FAILED or ("other", "the preparation did not finish")
    if kind not in ("disk_full", "no_vulkan") and disk_low(cache):
        kind, why = "disk_full", "the disk is full"
    print(f"the shaders are NOT all prepared: {why}", flush=True)
    return RUN.end(kind, why)


def translator_version(root=None):
    """The number of what translates the programs, as the shader files' names have it."""
    root = root or ROOT
    if not HOST_LINUX:
        return spirv_expected(root, exact=False, vertices=False) or "none"
    try:   # (linked into the game: tools/glslang_shim.c)
        with open(os.path.join(root, "tools", "glslang_shim.c"), encoding="utf-8") as f:
            return OWN_TRANSLATOR.search(f.read()).group(1)
    except (OSError, AttributeError):
        return "none"


def state_parts(root=None, cache=None, cards=None):
    """What the prepared shaders depend on (shader_ready.key_of): another one, and they are prepared again. None: a file
    that says it is missing."""
    root = root or ROOT
    cache = cache or os.path.join(root, "dump", "shadercache")
    shipped = os.path.join(root, "media", "vulkan_pipelines.warm")   # (not .groups: which match needs what is no shader)
    try:
        with open(os.path.join(root, "runtime", "gpu_shader_cache.h"), encoding="utf-8") as f:
            names = re.findall(r"^#define (SHADER_CACHE_\w+) ([^/\n]+)", f.read(), re.M)
    except OSError:
        return None
    if not names or not os.path.exists(shipped):
        return None
    cards = cards_now(cache, root) if cards is None else [C.of(c) for c in cards]
    draws = "dxvk" if dxvk_draws(cache, root) else "vulkan" if HOST_LINUX or dxbc_skip(cache, root) else "direct3d11"
    game = os.path.join(root, "build-linux", "ssbu") if HOST_LINUX else os.path.join(root, "build", "ssbu.exe")
    return {"files": [sorted((k, v.strip()) for k, v in names if "PLAYED" not in k), translator_version(root), any(c.exact for c in cards), any(c.vertices for c in cards)],
            "list": R.digest(shipped), "cards": [c[0] for c in cards], "driver": [c[1] for c in cards], "draws": draws,
            "exe": os.path.normcase(os.path.abspath(game))}


def left_by_game(cache, cards, *names):
    """Whether one of the files the game writes beside its list for this PC's cards is there (runtime/gpu_vk.c). load-safe: its last starts
    ended while they loaded, or its own preparation failed, and it loads the menus' alone; passed-over: what the driver stopped at."""
    return any(os.path.exists(os.path.join(cache, f"vulkan_{c[0].replace(':', '_')}.warm.{n}")) for c in cards for n in names)


def state_now(cache=None):
    cache = cache or os.path.join(ROOT, "dump", "shadercache")
    if MACOS:
        return mac_side().state(ROOT, cache)
    cards = cards_now(cache)
    pending = "the last starts of the game ended while the shaders loaded" if left_by_game(cache, cards, "load-safe") else ""
    if HOST_LINUX:
        word = warm_state(cache)[0]
        if word == "pending" or not word and dxvk_draws(cache) and not os.path.exists(os.path.join(cache, "warm.done")):
            pending = "the graphics driver has not been given all of them yet"
    return R.answer(cache, state_parts(cache=cache, cards=cards), pending)


def folder_moved():
    """The install's folder was renamed or moved: romfs.cfg names its files by the old place, where the game finds them by itself
    (runtime/hle_fs.c) and this could not read them: mended as an update does (build_game.relocate_cfgs)."""
    try:
        import build_game
        build_game.relocate_cfgs(os.path.join(ROOT, "dump", "modules"))
    except (Exception, SystemExit) as e:   # (the reading that follows says what is wrong)
        print(f"the game data's paths could not be looked at: {type(e).__name__}: {e}", flush=True)


def mac_side():
    """Metal's own preparation, and what it depends on (tools/mac/shader_state.py)."""
    sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mac"))
    import shader_state
    return shader_state


def say_state():
    """--state: one line, whatever is wrong here. game: one runs now (a preparation waits for its end)."""
    try:
        said = state_now()
    except Exception as e:   # (a launcher that gets no answer would have to guess)
        said = {"state": "needed", "done": 0, "total": 0, "left_s": None, "what": "", "code": "other", "why": f"{type(e).__name__}: {e}"[:200], "tries": 0, "at": time.time()}
    try:
        said["game"] = not MACOS and game_running()
    except Exception:
        said["game"] = False
    print(json.dumps(said), flush=True)
    return 0


def files_of(cache, tree=None):
    """What the shader files that are there were made from: the translator, the list, the renderer, and the game's files, by the list that names them."""
    parts, game = state_parts(cache=cache), []
    try:
        with open(os.path.join(tree or ROOT, "dump", "modules", "romfs.cfg"), encoding="utf-8-sig", errors="replace") as f:
            for line in f.read().splitlines():   # (by name, size and date: the folder may have moved)
                s = os.stat(line.strip()) if os.path.isfile(line.strip()) else None
                game.append([re.split(r"[\\/]", line.strip())[-1], s and s.st_size, s and s.st_mtime_ns])
    except OSError:
        return ""
    return R.key_of([parts[k] for k in ("files", "list", "draws")] + [game]) if parts else ""


def only_the_driver(a, tree, cache, t0):
    """The shader files are all made, from what is there now: a new driver or card, a moved folder, a run that a game ended in its last part. The
    driver's part alone, without reading the game first. None: that is not so."""
    if not RUN or HOST_LINUX or a.dry or a.parts or a.jobs or not RUN.files or RUN.files != files_of(cache, tree) or not dxbc_skip(cache):
        return None
    global SPIRV, DXBC_SKIPPED
    exe = os.path.join(ROOT, "build", "shaderaot.exe")
    build_tool(exe)
    SPIRV = spirv_names(exe)
    if not SPIRV or not vulkan_ready(cache, SPIRV):
        return None
    print("the shader files are all there: only the graphics driver is asked", flush=True)
    RUN.expect("pipelines", listed_count())
    pipeline_warm(cache)
    if FAILED:
        return 1
    if RUN.r["missing"].get("no_file", 0) > RUN.no_file:
        print("shader files are gone since: they are made again", flush=True)
        RUN.files_made("")   # (if this run is ended before they are, the next one does not take them for there)
        return None
    DXBC_SKIPPED = True
    with open(os.path.join(cache, "complete.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write(marker_text(cache_version(), SPIRV, None))
    if not STORED and not game_running(cache):
        store_shaders(tree, cache, lambda m: print(m, flush=True), lambda: game_running(cache))
    print(f"done in {time.time() - t0:.0f} s", flush=True)
    return 0


def prepare(a, tree, cache, t0):
    """main()'s whole-game preparation, with the lock held (PrepareLock) when the preparations are shared."""
    if RUN:
        RUN.read_from = files_of(cache, tree)
    arc = A.Arc(os.path.join(tree, "dump", "modules", "romfs.cfg"))
    read_errors = []

    def report(kind, done, total):
        print(f"{kind} shader files: {done:,} of {total:,}", flush=True)
        if PREP and total:
            PREP.say("list", done * 100 // total)
        if RUN and total:
            RUN.reading(f"Reading the game's files, {done * 100 // total} %")

    work = os.path.join(tree, "dump", "aot")
    os.makedirs(work, exist_ok=True)
    pack = os.path.join(work, "programs.pack")
    exe = os.path.join(ROOT, "build-linux", "shaderaot") if HOST_LINUX else os.path.join(ROOT, "build", "shaderaot.exe")
    listed = None if a.dry else kept_list(tree, pack, exe)
    said = computed.Said()
    compute = None if LINUX or a.dry else {}
    kept = kept_pack(tree, pack) if HOST_LINUX and not listed and compute is not None else None
    try:
        programs, unread = ([], 0) if listed or kept else find_programs(
            arc, read_errors, modules=module_images(tree), progress=report,
            cfg=os.path.join(tree, "dump", "modules", "romfs.cfg"), compute=compute, said=said)
    except DiskGone as e:
        raise SystemExit(f"\nThe disk stopped answering: {READ_GIVE_UP} of the game's files running could not be read "
                         f"({e}). Check that it is still there (an SD card that came loose, a drive that went to sleep), "
                         "then run this again: what is done stays done.")
    if listed:
        print(f"{listed[2]} distinct programs, listed while the game was built", flush=True)
    elif kept:
        print(f"{kept} distinct programs, read from the game's files before (the files are the same)", flush=True)
    else:
        if RUN:
            RUN.unread = unread
        nvs = sum(1 for p in programs if p[0] == 0)
        print(f"{len(programs)} distinct programs ({nvs} vertex, {len(programs) - nvs} pixel) in {time.time() - t0:.0f} s"
              + (f"; {unread} files could not be read" if unread else ""), flush=True)
        if read_errors:
            print(read_error_text(read_errors, tree), flush=True)
        write_pack(programs, pack)
        store_pack(pack)
        said.save(work)
        if compute is not None:
            write_compute_pack(compute, compute_pack(pack))
            if HOST_LINUX and not unread:
                keep_pack(tree, pack, len(programs))
    build_tool(exe)
    global SPIRV
    SPIRV = spirv_names(exe)
    if not SPIRV and not a.dry and translator_again(exe):
        SPIRV = spirv_names(exe)
    os.makedirs(cache, exist_ok=True)
    marker = os.path.join(cache, "complete.txt")   # (the launcher: every shader compiled once)
    # (a game's own preparation makes the Vulkan part alone, vulkan_part_only: what complete.txt says stays as it is)
    if not a.dry and os.path.exists(marker) and not vulkan_part_only():
        os.remove(marker)
    if not a.dry:
        forget_vulkan_ready(cache, SPIRV)
    if PREP and not SPIRV:
        PREP.say("rest")   # (no Vulkan shaders are made by this run: a game that starts does not wait for it)
    if not (a.dry or a.early or LINUX or os.environ.get("SSBU_AOT_BY_GAME")):   # (by the game: it waits for this)
        ready_slow_drive(tree, cache)
    jobs = jobs_for(a.priority, a.jobs)
    try:
        if a.parts and not a.dry:
            ok = run_parts(exe, pack, cache, jobs)
        else:
            found = listed[:2] if listed else None
            if a.early:
                found = found or discover(exe, pack, cache)
                if not unread:
                    keep_list(tree, pack, exe, *found, len(programs) or kept or listed[2])
            ok = run_queue(exe, pack, cache, jobs, a.dry, found, a.early, store=tree, menus=a.menus and HOST_LINUX and not LINUX)
    except KeyboardInterrupt:   # (said by run_parts or run_queue, under the bar)
        if RUN:
            raise
        return 1
    if a.early:
        print(f"done in {time.time() - t0:.0f} s: the list and the known shaders", flush=True)
        return 0
    if ok is None and a.menus:
        print(f"done in {time.time() - t0:.0f} s: READY TO PLAY, the menus' shaders and pipelines are made; the rest follows in the background", flush=True)
        return 0
    if ok is None:   # (vulkan_part_only: the game goes on; the launcher's Prepare Shaders makes the rest)
        print(f"done in {time.time() - t0:.0f} s: the Vulkan renderer's shaders are prepared; the graphics driver's pipelines "
              "and Direct3D 11's shaders are left to the launcher's Prepare Shaders", flush=True)
        if os.path.exists(marker):   # (the launcher's was made before, in the other translation: it does not run again)
            drop_pack(tree, pack, lambda m: print(m, flush=True))
        return 0
    if not a.dry and ok:
        with open(marker, "w", encoding="utf-8", newline="\n") as f:
            f.write(marker_text(cache_version(), SPIRV, None if DXBC_SKIPPED else dxbc_version()))
        write_vulkan_ready(cache, SPIRV)
        drop_pack(tree, pack, lambda m: print(m, flush=True), wait=0)
    state = "skipped"
    if a.dry:
        print("warm: skipped (--dry)", flush=True)
    elif not ok:
        fail("other", "the shader files could not all be made")
        print("warm: skipped: the compile did not finish", flush=True)
    elif HOST_LINUX and not LINUX:   # (run_queue made the driver's pipelines)
        state = "warmed" if warm_state(cache)[0] == "done" else "not warmed"
    elif not LINUX:
        why = d3d11_first_warm(tree)
        if why and start_driver_warm(cache):
            state = "being filled in the background"
            print(f"warm: {why}: the cache is drawn for AMD's driver now, before the first game (SSBU_D3D11_FIRST_WARM=0: "
                  "only when a game closes)", flush=True)
        else:
            print("warm: on Windows the game draws the cache for AMD's driver when it closes", flush=True)
    elif a.no_warm:
        warm_state(cache, "skipped")
        print("warm: skipped (--no-warm): the game makes the driver's pipeline and GPU code at first use", flush=True)
    else:
        state = "warmed" if warm_pass(cache, a.rewarm) else "not warmed"
        if state != "warmed":
            fail("driver", "the shaders could not be drawn through the graphics driver")
    if not a.dry and ok and not HOST_LINUX and not (STORED and DXBC_SKIPPED) and not game_running(cache):
        store_shaders(tree, cache, lambda m: print(m, flush=True), lambda: game_running(cache))
    if not a.dry and ok:   # (one that something still had open above)
        drop_pack(tree, pack, lambda m: print(m, flush=True))
        if HOST_LINUX and drop_unused_on(tree):   # (Windows: store_shaders)
            drop_old_versions(cache, busy=lambda: game_running(cache))
    print(f"done in {time.time() - t0:.0f} s; driver cache {state}")
    return 0


def main_files(a):
    global _POPEN_PRIORITY, PRIORITY_SAID
    _POPEN_PRIORITY, PRIORITY_SAID = apply_priority(a.priority), a.priority
    t0 = time.time()
    files = loose_files(a.files)
    if not files:
        print("no .eff / .nushdb / .arc file in " + ", ".join(a.files))
        return 0
    compute = None if LINUX or a.dry else {}
    programs = find_loose_programs(files, compute)
    nvs = sum(1 for p in programs if p[0] == 0)
    print(f"{len(programs)} distinct programs ({nvs} vertex, {len(programs) - nvs} pixel) in {len(files)} files", flush=True)
    if not programs:
        return 0
    work = os.path.join(a.tree, "dump", "aot")
    os.makedirs(work, exist_ok=True)
    pack = os.path.join(work, "programs_files.pack")
    write_pack(programs, pack)
    if compute is not None:
        write_compute_pack(compute, compute_pack(pack))
    exe = os.path.join(ROOT, "build-linux", "shaderaot") if HOST_LINUX else os.path.join(ROOT, "build", "shaderaot.exe")
    build_tool(exe)
    global SPIRV
    SPIRV = spirv_names(exe)
    cache = os.path.join(a.tree, "dump", "shadercache")
    os.makedirs(cache, exist_ok=True)
    try:
        run_queue(exe, pack, cache, jobs_for(a.priority, a.jobs), a.dry, every=True)
    except KeyboardInterrupt:
        return 1
    if a.warm and not a.dry:
        dated, total = warm(exe, pack, cache)
        print(f"{dated} of {total} keys dated now: the next start's prewarm makes them")
    if not a.dry:
        start_driver_warm(cache)
    print(f"done in {time.time() - t0:.0f} s")
    return 0


def start_driver_warm(cache, game=None):
    """AMD's Direct3D 11 driver makes a shader's GPU code at its first draw, not when it is created (runtime/gpu_d3d11.c,
    "first draws"), so a fresh cache still stutters in the first matches. The game draws the cache once for the driver's
    own cache when it closes (ssbu --warm-shaders); this starts that pass now too, in the background at idle priority, so
    the first match already finds the shaders it needs (the game's own list first). The exe decides: with no AMD card it
    exits at once. It must be the exe the game runs as (the driver's cache goes by the exe), so build\\ssbu.exe. Returns
    the process, or None."""
    if HOST_LINUX or os.environ.get("SSBU_SHADER_WARM") == "0":
        return None
    game = game or os.path.join(ROOT, "build", "ssbu.exe")
    if not os.path.exists(game):
        return None
    # (CREATE_NO_WINDOW alone: Windows ignores it next to DETACHED_PROCESS)
    flags = getattr(subprocess, "IDLE_PRIORITY_CLASS", 0) | getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        p = subprocess.Popen([game, "--warm-shaders", cache, "auto"], cwd=ROOT, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                             stdin=subprocess.DEVNULL, creationflags=flags)
    except OSError:
        return None
    print("the graphics driver's own shader cache is being filled in the background (AMD cards only; it stops while the game runs)")
    return p


STOPPED = "stopped: what is done stays done; run this again to carry on"


def run_parts(exe, pack, cache, jobs):
    """The older way: N processes, each translating every vertex program and compiling the keys
    that are its by hash (shaderaot <part> <parts>)."""
    procs = [subprocess.Popen(tool_command(exe, pack, cache, str(i), str(jobs)), stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                              text=True, **low_priority()) for i in range(jobs)]
    print(f"compiling with {jobs} processes at {PRIORITY_SAID} priority (stop it with " + ("Ctrl+C" if HOST_LINUX else "closing this window") + ": "
          "what is done stays done)", flush=True)
    try:
        parts = follow(procs, Progress(sys.stdout))
    except KeyboardInterrupt:
        print("\n" + STOPPED)
        raise
    totals = totals_from_parts(parts)
    print(summary(totals) if totals else "\n".join(parts))
    return all(p.returncode == 0 for p in procs)


def spirv_first():
    """SSBU_SHADER_SPIRV_FIRST (on unless 0; Windows, when the SPIR-V is made at all): Prepare Shaders in two passes.
    First every key's SPIR-V alone (shaderaot --spirv-only: no fxc), which is all the Vulkan renderer reads - the
    renderer of AMD, NVIDIA and Intel cards - then the graphics driver's own pipelines (pipeline_warm), then the DXBC
    of every key, as before, for Direct3D 11. One pass made both files of a key together, the DXBC first: fxc is
    nearly all of the time (71 min here, its two longest compiles 29 and 20 min), so a Vulkan player waited for
    files the game never read."""
    return bool(SPIRV) and not LINUX and os.environ.get("SSBU_SHADER_SPIRV_FIRST", "1").strip() != "0"


DXBC_SKIPPED = False   # (this run left the Direct3D 11 pass out: dxbc_skip)
TRIAL_FILE = "vulkan_auto_trial2.txt"   # (runtime/gpu_vk.c: renderer = auto's Vulkan starts that did not reach frame 600)
TRIAL_OLD = "vulkan_auto_trial.txt"   # (up to 0.6.4-rc.4, with starts that had not failed: such a PC gets Vulkan once more)
TRIAL_SAID = b"stopped before showing its first 600 frames"   # (why, in the log of a game that auto gave Direct3D 11)
TRIAL_STRIKES = 2


def auto_trial_failed(cache):
    """renderer = auto has given Vulkan up on this PC (vulkan_auto_trial.txt says TRIAL_STRIKES or more: auto starts
    Direct3D 11 from now on, runtime/gpu_vk.c)."""
    try:
        with open(os.path.join(cache, TRIAL_FILE), encoding="utf-8", errors="replace") as f:
            m = re.match(r"strikes (\d+)", f.read())
    except OSError:
        return False
    return int(m.group(1)) >= TRIAL_STRIKES if m else True


def vulkan_once_more(cache):
    """The next game tries Vulkan again: only the old count is there (runtime/gpu_vk.c trial_read)."""
    return os.path.exists(os.path.join(cache, TRIAL_OLD)) and not os.path.exists(os.path.join(cache, TRIAL_FILE))


def dxbc_skip(cache, root=None):
    """SSBU_SHADER_DXBC (Windows; unset: auto): whether Prepare Shaders leaves the Direct3D 11 pass out, once the Vulkan
    renderer's SPIR-V is made. That pass is fxc on every key: about 50 minutes of a first preparation and 1.7 GB, for
    a renderer a PC with a working Vulkan driver never uses. Auto leaves it out unless the game draws with Direct3D 11
    here: set so (renderer_is_d3d11), the last game fell back to it (drew_with_d3d11), or auto gave Vulkan up
    (auto_trial_failed). A game that falls back later makes each Direct3D 11 shader at its first use (runtime/
    gpu_d3d11.c), and the launcher, which then finds the shaders not prepared for it, runs this again: the Direct3D 11
    pass is made then. "1": always made (as 0.6.3); "0": never. The reason it is left out, in words, or ''."""
    value = os.environ.get("SSBU_SHADER_DXBC", "").strip().lower()
    if LINUX or value in ("1", "on", "yes"):
        return ""
    if value in ("0", "off", "no"):
        return "SSBU_SHADER_DXBC=0"
    if not HOST_LINUX and (renderer_is_d3d11(root) or drew_with_d3d11(root) or auto_trial_failed(cache)):   # (Linux: dxvk_draws said it)
        return ""
    return "this PC draws with Vulkan"


def spirv_keys(cache, spirv):
    """The keys whose SPIR-V file is in the cache folder."""
    have = set()
    for name in bigdir.listdir(cache):
        k = parse_spirv_file_name(name, spirv)
        if k:
            have.add(k)
    return have


WARM_LIST_HEAD = struct.Struct("<8s6I")   # (runtime/gpu_vk.c WarmHeader: magic, record size, key size, SPIR-V version, library, list version, 0)
WARM_KEY = struct.Struct("<QQII")         # (WarmKey: the program's hash, its table's, the vertex program's outputs, the stage)


def listed_programs(path):
    """A list's programs, two a record (WarmKey): (hash, table hash, vertex outputs, stage). None for a file that isn't a list."""
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError:
        return
    if len(data) < WARM_LIST_HEAD.size:
        return
    magic, size = WARM_LIST_HEAD.unpack_from(data)[:2]
    if magic != b"OSVKWRM\0" or size < 8 + 2 * WARM_KEY.size:
        return
    for at in range(WARM_LIST_HEAD.size, len(data) - size + 1, size):
        yield WARM_KEY.unpack_from(data, at + 8)
        yield WARM_KEY.unpack_from(data, at + 8 + WARM_KEY.size)


def listed_keys(paths):
    """The keys of the programs that lists of pipelines name (runtime/gpu_vk.c's warm list, WarmRecord: kind, checksum, the
    vertex program, the pixel program, the state): what the game is known to draw with. A list that isn't one is left out."""
    found = set()
    for path in paths:
        for hash_, table, outputs, stage in listed_programs(path):
            if stage == 0 or stage == 1 and not table:   # (a vertex program with jump tables is one of the pack's as well: listed_tables)
                found.add(key_of("vs" if stage == 0 else "ps", f"{hash_:016x}", f"{outputs:08x}"))
    return found


def listed_tables(paths):
    """The jump tables the lists of pipelines name, for tools/shaderaot.c (SSBU_SHADER_TABLES): "<program>:<table hash>,..." """
    found = set()
    for path in paths:
        found |= {(hash_, table) for hash_, table, _outputs, stage in listed_programs(path) if stage in (0, 1) and table}
    return ",".join(f"{h:016x}:{t:016x}" for h, t in sorted(found))


def listed_compute(path):
    """The compute programs a list of pipelines names (WarmRecord kind 2), as the hashes their files are named by."""
    try:
        with open(path, "rb") as f:
            data = f.read()
    except OSError:
        return set()
    if len(data) < WARM_LIST_HEAD.size:
        return set()
    magic, size = WARM_LIST_HEAD.unpack_from(data)[:2]
    if magic != b"OSVKWRM\0" or size < 8 + WARM_KEY.size:
        return set()
    out = set()
    for at in range(WARM_LIST_HEAD.size, len(data) - size + 1, size):
        hash_, table, _outputs, stage = WARM_KEY.unpack_from(data, at + 8)
        if data[at:at + 4] == b"\2\0\0\0" and stage == 2 and not table:
            out.add(hash_)
    return out


def start_compute(exe, pack, cache):
    """The compute programs' SPIR-V, by one process of its own beside the first shaders: 36 programs, a second or two. Returns
    what waits for it. Anything that goes wrong leaves the game as without them: it makes each at its first launch."""
    path = compute_pack(pack)
    if not SPIRV or LINUX or not os.path.exists(path) or os.environ.get("SSBU_SHADER_COMPUTE") == "0":
        return lambda: None
    try:
        p = subprocess.Popen([exe, path, cache, "--compute"], env=dict(os.environ, SSBU_SPV_STORE=stored_as()), stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, **low_priority())
    except OSError as e:
        print(f"the compute programs are left to the game ({e})", flush=True)
        return lambda: None

    def finish():
        said = p.communicate()[0].strip()
        m = re.search(r"^compute programs, not written: (\d+)$", said, re.M)
        unwritten(int(m.group(1)) if m else 0)
        print(said if said and not p.returncode else f"the compute programs are left to the game (exit code {p.returncode})", flush=True)
    return finish


def compute_list(cache, exe, pack):
    """The pipelines nobody was seen to draw (tools/shaders/computed.py), listed before their programs are made. SSBU_SHADER_COMPUTED=0: none."""
    path = os.path.join(cache, computed.FILE)
    if os.environ.get("SSBU_SHADER_COMPUTED") == "0":
        if os.path.exists(path):
            os.remove(path)
        return
    t0 = time.time()
    n = computed.write(cache, os.path.dirname(pack), exe, os.path.join(ROOT, "media", "vulkan_pipelines.warm"), warm_lists(cache), lambda m: print(m, flush=True))
    if n is not None:
        print(f"{n:,} pipelines nobody was seen to draw, from the game's files, in {time.time() - t0:.1f} s", flush=True)


def all_lists(cache):
    """Every list of pipelines that is prepared here: the shipped one, what this PC's games drew, the computed one."""
    return [os.path.join(ROOT, "media", "vulkan_pipelines.warm"), *warm_lists(cache), os.path.join(cache, computed.FILE)]


def warm_lists(cache):
    """The lists of drawn pipelines this PC's games wrote (runtime/gpu_vk.c: vulkan_<vendor>_<device>.warm)."""
    try:
        return [os.path.join(cache, n) for n in fnmatch.filter(bigdir.listdir(cache), "vulkan_*.warm")]
    except OSError:   # (no cache yet)
        return []


def known_first(cache, keys, lists=None):
    """(the keys the game is known to draw with, the others): the shipped list's programs (media/vulkan_pipelines.warm: play
    of every fighter and stage, 13,000 of the 65,000 programs in the game's files), this PC's own lists' and those its games
    made at a first draw. lists: other lists than all_lists. SSBU_SHADER_KNOWN_FIRST=0, or no list: everything at once, as 0.6.4."""
    if os.environ.get("SSBU_SHADER_KNOWN_FIRST", "1").strip() == "0":
        return keys, []
    known = listed_keys(all_lists(cache) if lists is None else lists)
    if not known:
        return keys, []
    known |= {k.key for k in drawn_keys(cache)}
    return [k for k in keys if k.key in known], [k for k in keys if k.key not in known]


def listed_alpha(cache, keys):
    """The alpha-tested variants the lists of pipelines name. A list names one by the hash its file has (alpha_file_hash), which
    no program of the game's files has, so known_first can't find it; as "pa" keys of their programs. (macOS: shaderaot does it)"""
    if os.environ.get("SSBU_SHADER_KNOWN_FIRST", "1").strip() == "0":
        return []
    have = {k.key for k in keys}
    by_file = {alpha_file_hash(k.hash): k for k in keys if k.kind == "ps"}
    listed = listed_keys(all_lists(cache)) - have
    return [Key("pa", by_file[k[1]].hash, k[2], by_file[k[1]].size) for k in sorted(listed) if k[0] == "ps" and k[1] in by_file]


def listed_more(cache, keys):
    """What the lists of pipelines name and the files' own keys lack: the alpha-tested variants (listed_alpha), and a known pixel
    program with another set of vertex outputs than its files pair it with. Without them those pipelines were never made ahead
    (24/12, Windows: 253 of the shipped list's)."""
    if os.environ.get("SSBU_SHADER_KNOWN_FIRST", "1").strip() == "0":
        return []
    more = listed_alpha(cache, keys)
    have = {k.key for k in keys} | {key_of("ps", alpha_file_hash(k.hash), k.mask) for k in more}
    program = {k.hash: k for k in keys if k.kind == "ps"}
    listed = listed_keys(all_lists(cache)) - have
    return more + [Key("ps", k[1], k[2], program[k[1]].size) for k in sorted(listed) if k[0] == "ps" and k[1] in program]


EFFECT_OUTPUTS = 0xF   # (likely_keys: a program that reads at most these vertex outputs is made for each of its sets of them)


def d3d11_listed_keys(path=None, kind="ps"):
    """The pixel programs (kind="vs": the vertex programs) the shipped Direct3D 11 list names (media/shader_prewarm.txt, "ps_<hash>_<outputs>_<tables>" lines:
    its own play of the menus and many fights), as keys; not those with jump tables."""
    found = set()
    try:
        with open(path or os.path.join(ROOT, "media", "shader_prewarm.txt"), encoding="utf-8", errors="replace") as f:
            for line in f:
                p = line.strip().split("_")
                if len(p) == 4 and p[0] == kind and p[3] == "0" * 16:
                    found.add(key_of(kind, p[1].lower(), p[2].lower()))
    except OSError:
        pass
    return found


def d3d11_known(cache, keys):
    """(Windows) What Direct3D 11 gets before the game: the programs the game is known to draw with (known_first: play of every fighter and
    stage) and those of Direct3D 11's own list, a third of the 65,000. Its compiler takes about a second for each: all of them took 4 h 45 min
    on 4 processors, with Play shut (0.6.4-rc.5). The game makes any other at its first use, and keeps it. SSBU_SHADER_ALL=1 or
    SSBU_SHADER_DXBC=1: all of them, as before."""
    on = ("1", "on", "yes")
    if HOST_LINUX or os.environ.get("SSBU_SHADER_ALL", "").strip().lower() in on or os.environ.get("SSBU_SHADER_DXBC", "").strip().lower() in on:
        return keys
    # (not the computed list's: 2,000 more, at a second each, which the Vulkan renderer alone asks for)
    known, others = known_first(cache, keys, [os.path.join(ROOT, "media", "vulkan_pipelines.warm"), *warm_lists(cache)])
    if not others:
        return keys
    chosen = {k.key for k in known} | d3d11_listed_keys() | d3d11_listed_keys(kind="vs")
    return [k for k in keys if k.key in chosen]


def program_inputs(exe, pack, cache):
    """{pixel program: the vertex outputs its code reads}, by shaderaot --inputs in list_jobs() processes. A program missing
    from it (a tool without the option, one that failed) is made for all its vertex programs."""
    n = list_jobs()
    out = {}
    try:
        runs = [subprocess.Popen([exe, pack, cache, str(i), str(n), "--inputs"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                 stdin=subprocess.DEVNULL, text=True, **low_priority()) for i in range(n)]
    except OSError:
        return out
    with concurrent.futures.ThreadPoolExecutor(n) as pool:
        for text in pool.map(lambda p: p.communicate()[0], runs):
            for line in text.splitlines():
                p = line.split()
                if len(p) == 3 and p[0] == "in":
                    out[p[1]] = int(p[2], 16)
    return out


def likely_keys(rest, listed, inputs, d3d11=()):
    """(the keys of `rest` worth a file before the game asks, the others). A pixel program's SPIR-V is made for one set of vertex
    outputs, and the game's files pair each with up to 16 vertex programs' sets: 44,000 files for 3,000 programs in no list, of
    which a program is drawn with one, hardly ever two. Made are: every vertex program; the pixel programs of the shipped Direct3D
    11 list as it names them; of a program no list names (`listed`: the names in the lists), the smallest set that holds all it
    reads, and each set within EFFECT_OUTPUTS if it reads no more than those (small effects are also drawn by vertex programs
    that give them less than they read). A program whose inputs are not known: every set. The others the game makes at a first
    draw, on its own threads, and keeps (runtime/gpu_vk.c)."""
    sets = collections.defaultdict(list)
    for k in rest:
        if k.kind == "ps":
            sets[k.hash].append(int(k.mask, 16))
    chosen = set(d3d11)
    for hash_, masks in sets.items():
        reads = inputs.get(hash_)
        if hash_ in listed:
            continue
        if reads is None:
            take = masks
        else:
            whole = [m for m in masks if m & reads == reads]
            # (none holds all it reads: the one that lacks the fewest)
            take = [min(whole or masks, key=lambda m: (bin(reads & ~m).count("1"), bin(m).count("1"), m))]
            if reads <= EFFECT_OUTPUTS:
                take += [m for m in masks if m <= EFFECT_OUTPUTS]
        chosen.update(key_of("ps", hash_, f"{m:08x}") for m in take)
    return [k for k in rest if k.kind != "ps" or k.key in chosen], [k for k in rest if k.kind == "ps" and k.key not in chosen]


def likely_only(exe, pack, cache, first, rest):
    """The keys of `rest` to make now (likely_keys). SSBU_SHADER_ALL=1: all of them, as before."""
    if os.environ.get("SSBU_SHADER_ALL", "").strip() in ("1", "on", "yes"):
        return rest
    have = spirv_keys(cache, SPIRV)
    if all(cached(k, have) for k in rest if k.kind == "ps"):   # (an install that has them all: nothing to choose)
        return rest
    likely, others = likely_keys(rest, {k.hash for k in first if k.kind != "vs"}, program_inputs(exe, pack, cache), d3d11_listed_keys())
    left = sum(1 for k in others if not cached(k, have))
    if left:
        print(f"{left:,} less likely variants of the shaders are left to the game, which makes one at its first use, in the background, "
              "and keeps it (SSBU_SHADER_ALL=1 makes them all)", flush=True)
    return likely


def stored_as():
    """How a SPIR-V file is stored as it is made (tools/shaderaot.c, SSBU_SPV_STORE): as tools/compact.py would after them all
    when "Save disk space" stores the shaders. Measured on 8,153 files, a Ryzen 5 3600: 2 % more processor time, no run over
    them later. "" for plain: nothing to store, or lzx, which costs too much to wait for (compact.py does it at the end)."""
    if sys.platform != "win32":
        return ""
    try:
        import compact
        algo = os.environ.get("SSBU_COMPACT_ALGO", "").strip().lower() or compact.DEFAULT_ALGO
        return algo if algo.startswith("xpress") and "shaders" in compact.setting(ROOT) else ""
    except Exception:   # (never a reason to fail the shaders)
        return ""


def described(exe, cache):
    """The programs that have a description the game would take (runtime/gpu_shader_info.h): {(hash, stage, vertex outputs)}."""
    r = subprocess.run([exe, cache, "--infos-names"], capture_output=True, text=True, timeout=60)
    if r.returncode:
        raise OSError(r.stderr.strip()[-200:] or f"exit code {r.returncode}")
    return {(int(h, 16), int(stage), int(outputs, 16)) for h, stage, outputs in map(str.split, r.stdout.splitlines())}


def describe(exe, pack, cache, there, jobs):
    """The descriptions of programs whose files are `there` without one, as those of 0.6.4-rc.4 are (the same names, no descriptions
    yet): without it the game translates such a program at its first draw, in a match too, and leaves its draws out meanwhile. The
    translation alone, not the compiler: a few ms each."""
    if not there:
        return
    t0 = time.time()
    try:
        have = described(exe, cache)
    except (OSError, ValueError, subprocess.SubprocessError) as e:
        print(f"the programs' descriptions could not be looked at ({e}): all are made", flush=True)
        have = set()
    hash_ = lambda k: int(alpha_file_hash(k.hash) if k.kind == "pa" else k.hash, 16)   # noqa: E731
    todo = [k for k in there if (hash_(k), int(k.kind != "vs"), int(k.mask or "0", 16)) not in have]
    print(f"the programs' descriptions: {len(there) - len(todo):,} of {len(there):,} are there, looked at in {time.time() - t0:.2f} s", flush=True)
    if not todo:
        return
    show = Progress(sys.stdout, window=None)
    if RUN:
        done, of = RUN.steps["files"]
        RUN.expect("files", of + len(todo), done)
        RUN.say("Shaders")
        show = said_to_run(show, "files")
    popen = lambda: subprocess.Popen(tool_command(exe, pack, cache, "--serve", "--infos-only"), stdin=subprocess.PIPE, stdout=subprocess.PIPE,   # noqa: E731
                                     stderr=subprocess.PIPE, text=True, bufsize=1, **low_priority())
    t0, totals, said = time.time(), collections.Counter(), {}
    for _ in range(2):   # (those whose worker ended: once more)
        left = [k for k in todo if said.get(k.key, "died") == "died"]
        if left:
            totals.update(serve(exe, pack, cache, left, max(1, min(jobs, len(left))), {}, show, popen=popen, paused=game_running, answered=said.__setitem__, still=STILL_S))
    ended = [k for k in todo if said.get(k.key, "died") == "died"]
    if len(ended) > GIVE_UP_MAX:   # (no fault of so many programs)
        print(f"the programs' descriptions: stopped, their translator ended each time ({len(ended):,} not made)", flush=True)
        fail("other", f"{len(ended):,} programs' descriptions could not be made")
        return
    UNTRANSLATED.update((k.key, f"{k.line}: its description ({said.get(k.key, 'died')})") for k in todo if said.get(k.key, "died") not in ("made", "unwritten"))
    unwritten(totals["unwritten"])
    print(f"the programs' descriptions: {totals['made']:,} made in {time.time() - t0:.1f} s, {len(todo) - totals['made']:,} could not be", flush=True)


def run_spirv_pass(exe, pack, cache, keys, jobs, rest=False):
    """The first pass (spirv_first): the keys without a SPIR-V file yet, through the same queue and workers, each
    making only that file. True unless a worker died. `rest`: the ones left after those the game is known to use."""
    have = spirv_keys(cache, SPIRV)
    todo = [k for k in keys if not cached(k, have)]
    if not rest:
        describe(exe, pack, cache, [k for k in keys if cached(k, have)], jobs)
    if rest:
        print(f"the rest of the Vulkan renderer's shaders, in no list of what the game draws: {len(todo):,} to make", flush=True)
    else:
        print(f"the Vulkan renderer's shaders first: {len(keys) - len(todo):,} of {len(keys):,} are there, {len(todo):,} to make "
              "(those the game is known to draw with)", flush=True)
    if not todo:
        return True
    jobs = max(1, min(jobs, len(todo)))
    # (the order of the keys' sizes: none is timed for this pass, and glslang's time goes by the size)
    todo = sorted(todo, key=lambda k: -k.size)
    env = dict(os.environ, SSBU_SPV_STORE=stored_as(),
               SSBU_SHADER_TABLES=listed_tables(all_lists(cache)))
    if rest:
        env["SSBU_SHADER_INFOS"] = "0"   # (runtime/gpu_shader_info.h: the game looks there only for the programs in its list)
    popen = lambda: subprocess.Popen(tool_command(exe, pack, cache, "--serve", "--spirv-only"), env=env, stdin=subprocess.PIPE,   # noqa: E731
                                     stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, bufsize=1, **low_priority())
    t0 = time.time()
    show = said_to_lock(Progress(sys.stdout, window=None))
    if RUN:
        RUN.say("Shaders")
        show = said_to_run(show, "files")
    totals, ends, given = collections.Counter(), collections.Counter(), []
    while todo:   # (a key its worker ended with, or was stuck at, is given to another; the second time it is left out, by name)
        said = {}
        totals.update(serve(exe, pack, cache, todo, min(jobs, len(todo)), {}, show, popen=popen, paused=game_running, answered=said.__setitem__, still=STILL_S))
        UNTRANSLATED.update((k.key, k.line) for k in todo if said.get(k.key) in ("failed", "untranslated"))
        left = []
        for k in todo:
            ends[k.key] += said.get(k.key) == "died"
            if ends[k.key] >= 2:
                given.append(k)
            elif said.get(k.key, "died") == "died":
                left.append(k)
        if left and not any(o == "died" for o in said.values()) or len(given) > GIVE_UP_MAX or left and disk_low(cache):
            print("the Vulkan renderer's shaders: stopped, their translator ended each time", flush=True)
            return False
        todo = left
    for k in given:
        print(f"given up, the translator stops at it each time: {k.line}", flush=True)
        UNTRANSLATED[k.key] = f"{k.line}: the translator stops at it"
    unwritten(totals["unwritten"])
    print(f"the Vulkan renderer's shaders: {totals['compiled']:,} made in {time.time() - t0:.0f} s"
          + (f", {totals['failed'] + totals['untranslated']:,} could not be translated" if totals["failed"] + totals["untranslated"] else "") + (f", {len(given):,} given up" if given else ""), flush=True)
    return True


OWN_TRANSLATOR = re.compile(r"^#define SHIM_REVISION (\d+)", re.M)


def warm_strict():
    """SSBU_WARM_STRICT (on unless 0; #665): the windowless warm start is only made for a game that may draw with Vulkan,
    and that start (runtime/gpu_backend.c, hle_pad.c) ends as soon as it draws with Direct3D 11 and opens no controller.
    0: as v0.5.4 (started whatever the renderer; with Direct3D 11 it ran on as a headless game for up to an hour and held
    a GameCube adapter, the shader bar stuck at 100%)."""
    return os.environ.get("SSBU_WARM_STRICT") != "0"


D3D11_NAMES = ("direct3d11", "direct3d", "dx11")   # (runtime/renderer.h renderer_parse: Direct3D 11 whatever the card)


def renderer_is_d3d11(root=None):
    """True when the game is set to draw with Direct3D 11 whatever the card, as runtime/gpu_display.c reads it:
    SSBU_RENDERER over config/display.ini's renderer (the port's own display.ini before config/ existed, SSBU_DISPLAY
    for a file of its own). "d3d11" is the old spelling of auto, unless renderer_menu (the settings menu's last choice)
    says otherwise. Auto, vulkan, an unknown value or no file: False (the game may draw with Vulkan)."""
    env = os.environ.get("SSBU_RENDERER", "").strip().lower()
    if env:
        return env in D3D11_NAMES
    root = root or ROOT
    path = os.environ.get("SSBU_DISPLAY") or os.path.join(root, "config", "display.ini")
    if not os.environ.get("SSBU_DISPLAY") and not os.path.exists(path):
        path = os.path.join(root, "display.ini")
    values = {}
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.split(";", 1)[0].split("#", 1)[0]
                if "=" in line:
                    key, value = line.split("=", 1)
                    values[key.strip().lower()] = value.strip().lower()
    except OSError:
        return False
    renderer = values.get("renderer", "")
    if renderer == "d3d11" and values.get("renderer_menu"):
        renderer = values["renderer_menu"]
    return renderer in D3D11_NAMES


PLAY_LOG_HEAD = 256 * 1024   # (the game's start, where it says which renderer draws: runtime/gpu_renderer.c, gpu_d3d11.c)


VULKAN_FAILED = "vulkan_failed.txt"   # (Linux: runtime/gpu_vk.c, there while DXVK draws because Vulkan could not start here)


def dxvk_draws(cache, root=None):
    """Linux: whether the game draws with DXVK here, so its shaders are the ones to prepare: display.ini says direct3d11, or
    Vulkan could not start (VULKAN_FAILED) or was given up (auto_trial_failed). SSBU_LINUX_DXVK=1/0: said by hand."""
    if not HOST_LINUX:
        return False
    said = os.environ.get("SSBU_LINUX_DXVK", "").strip()
    if said in ("0", "1"):
        return said == "1"
    return renderer_is_d3d11(root) or os.path.exists(os.path.join(cache, VULKAN_FAILED)) or auto_trial_failed(cache)


def go_with_parent():
    """Linux: this process ends when the one that started it does (a game closed while it prepares its shaders)."""
    import ctypes
    import signal
    try:
        ctypes.CDLL(None, use_errno=True).prctl(1, int(signal.SIGTERM), 0, 0, 0)   # (PR_SET_PDEATHSIG)
    except (OSError, AttributeError):
        pass


def pipelines_linux(cache):
    """pipeline_warm over the whole list, and how it went for the launcher (warm_state, which it reads: Shaders.cs WarmPending)."""
    word, failed = warm_state(cache)
    failed = failed if word == "pending" else 0
    warm_state(cache, f"pending {failed}")   # (still so when it is cut short: the launcher takes it up again)
    ok = pipeline_warm(cache)
    failed += not ok
    warm_state(cache, "done" if ok else "failed" if failed >= WARM_TRIES else f"pending {failed}")   # (failed: the game makes them as it runs)
    return ok


def drew_with_d3d11(root=None):
    """True when the last game (build\\play.log, else play.prev.log) drew with Direct3D 11: "[gfx] Direct3D 11 ready" in
    its start - an auto or vulkan setting that fell back (no Vulkan driver, Vulkan refused), as well as direct3d11.
    Not one that did so by the old count of failed starts, when the next game tries Vulkan again (vulkan_once_more)."""
    build = os.path.join(root or ROOT, "build")
    for name in ("play.log", "play.prev.log"):
        try:
            with open(os.path.join(build, name), "rb") as f:
                head = f.read(PLAY_LOG_HEAD)
        except OSError:
            continue
        if b"[gfx] Direct3D 11 ready" not in head:
            return False
        return not (TRIAL_SAID in head and vulkan_once_more(os.path.join(root or ROOT, "dump", "shadercache")))
    return False


def d3d11_first_warm(root=None):
    """SSBU_D3D11_FIRST_WARM (on unless 0; Windows): the driver warm pass (start_driver_warm: ssbu --warm-shaders, AMD
    cards only, idle priority, it pauses while a game runs, and warm.done leaves out what it drew for this exe and driver
    before) is started at the end of Prepare Shaders when the game draws with Direct3D 11 - set so (renderer_is_d3d11),
    or the last game fell back to it (drew_with_d3d11). Before, it ran only as a game closed, so the FIRST Direct3D 11
    game of an install (or after a driver update) found AMD's shader cache cold: measured on an RX 6800 XT, about 115
    frames over 50 ms in its first 2.5 minutes (Present waiting for the driver's compiles, up to 1.4 s) against 10-13
    with the cache warm. AMD keeps that cache by the exe's path, so it is build\\ssbu.exe, the game's own. Not for a
    game that draws with Vulkan (its pass is pipeline_warm; nothing more runs beside it). The reason in words, or ''."""
    if HOST_LINUX or os.environ.get("SSBU_D3D11_FIRST_WARM", "").strip() == "0":
        return ""
    if renderer_is_d3d11(root):
        return "the game is set to draw with Direct3D 11"
    if drew_with_d3d11(root):
        return "the last game drew with Direct3D 11"
    return ""


STARTED = time.time()
FIRST_STEP_S = 27.0   # (what a player waits for before the first play, the shader files and the first pipelines together: until
#                       then the first pass goes on past the menus' pipelines, with those any match may draw)


PASS_LOST = 3      # (runtime/gpu_vk.c: windowless starts in a row that ended before they could note anything)
PASS_AGAIN = 4     # (runtime/gpu_vk.c: that start's exit code when it wants a new process for what it died on before)
PASS_GAVE_UP = 5   # (and when it would have to leave out too much of the list)
STILL_S = 120.0    # (nothing finished for so long, no pipeline and no shader file: it is stuck, ended, and what it was at is left out)
GIVE_UP_MAX = 200  # (shader files: more, and the preparation has failed)


def pass_apart():
    """SSBU_VK_REST_OUTSIDE (runtime/gpu_vk.c), on unless 0: a crash of the graphics driver in the windowless start does not end
    the pass: that start wrote down what it was making, and the next one leaves it out."""
    return os.environ.get("SSBU_VK_REST_OUTSIDE", "")[:1] != "0"


class Still:
    """How long nothing has changed, by the time seen to go by: a PC that slept was not stuck."""

    def __init__(self, now=time.monotonic):
        self.now, self.last, self.seen, self.what = now, now(), 0.0, None

    def of(self, what):
        now = self.now()
        self.seen = self.seen + min(now - self.last, 3.0) if what == self.what else 0.0
        self.last, self.what = now, what
        return self.seen


END_S = 30.0       # (a process that was ended goes at once, or its driver holds it)


def ended(p):
    """The windowless start is ended: whether it went. One that hangs inside the graphics driver may not, and was waited for without end and
    without a word (0.6.5: "made now" stood in the setup's window for 115 minutes)."""
    p.kill()
    try:
        p.wait(END_S)
    except subprocess.TimeoutExpired:
        return False
    return True


def wait_for_game(cache=None):
    """Before the graphics driver's part: a game that is open is waited for, which is said here too, not in prepared.json alone. The setup's
    own window waits SSBU_SHADER_GAME_WAIT seconds, then ends this step (as when it is closed: the launcher goes on with the rest)."""
    if not game_running(cache):
        return
    since, most = time.time(), float(os.environ.get("SSBU_SHADER_GAME_WAIT") or 0)
    print("the game is open: the rest of the shaders waits until it is closed", flush=True)
    while game_running(cache):
        if most and time.time() - since >= most:
            print(f"the game is still open after {most / 60:.0f} minutes: this step ends here. Close the game (ssbu.exe in the Task Manager, if "
                  "no window of it is there); OpenSmash.exe goes on with the shaders", flush=True)
            raise KeyboardInterrupt
        if RUN:
            RUN.waiting("Waiting until the game is closed", since)
        time.sleep(1.0)
    print("the game is closed: going on", flush=True)


def goes_with_us(p):
    """Windows: the process ends when this one does, however that comes about (a launcher that ends the whole run by force would leave
    the windowless game at work beside the next one). Linux: the game asks for it itself. Returns what has to be kept until then."""
    if os.name != "nt":
        return None
    try:
        handle = int(p._handle)
    except (AttributeError, TypeError, ValueError):
        return None
    import ctypes
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.CreateJobObjectW.restype = ctypes.c_void_p
    k.CreateJobObjectW.argtypes = (ctypes.c_void_p, ctypes.c_wchar_p)
    k.SetInformationJobObject.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_uint32)
    k.AssignProcessToJobObject.argtypes = (ctypes.c_void_p, ctypes.c_void_p)
    k.CloseHandle.argtypes = (ctypes.c_void_p,)
    job = k.CreateJobObjectW(None, None)
    if not job:
        return None
    limits = (ctypes.c_uint64 * 18)()   # (JOBOBJECT_EXTENDED_LIMIT_INFORMATION, 144 bytes; LimitFlags at 16)
    limits[2] = 0x2000                  # (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE)
    k.SetInformationJobObject(job, 9, limits, 144)
    k.AssignProcessToJobObject(job, handle)
    return lambda: k.CloseHandle(job)


def note_missing(result, line):
    """What the windowless start says it could not make (runtime/gpu_vk.c load_all_told, pass_give_up): the count by its cause, and the names."""
    for start, names in (("[vulkan] load all: missing ", "names"), ("[vulkan] warm start: passed over, ", "over")):
        if line.startswith(start):
            result[names].append(line[len(start):])
            return
    m = re.match(r"\[vulkan\] load all: \d+ of \d+ listed are ready; (\d+) without a file, (\d+) refused, (\d+) the driver stops at, (\d+) not loaded", line)
    if m:
        result["missing"] = dict(zip(R.MISSING, map(int, m.groups())))
        return
    m = re.match(r"\[vulkan\] warm only: ready, (\d+) given up", line)
    if m:
        result["missing"], result["names"] = {"driver_stops": int(m.group(1))}, result["over"]   # (it ends there: nothing is loaded, or told)


def pipeline_warm(cache, game=None, first=False, menus=False, still=STILL_S):
    """The graphics driver's own pipelines, made before the first play (Vulkan): the game started once with no window
    (SSBU_HEADLESS=1) and SSBU_VK_WARM_ONLY=1, where it gives every pipeline of its list to the driver, from the SPIR-V just made, and
    ends (runtime/gpu_vk.c vk_warm_only_run). It must be the exe the game runs as: AMD's driver keeps what it compiled by that path. At
    this run's priority; it ends by itself when a game starts, and is started again here once that game has closed. Always asked, also when a
    preparation was through before: what the driver has costs seconds, and only it can say that it still has it. `menus`: the menus' alone (=2), `first`: with any fight's
    (SSBU_VK_WARM_FIRST; Linux' --menus). SSBU_SHADER_WARM=0: not at all; a game set to Direct3D 11: not either (warm_strict).
    True when it finished, else `fail` says why.
    A start that crashes (the graphics driver's compiler), or that finishes nothing for `still` seconds, is started again and told so: it knows
    what was at the driver, makes that last, one at a time, and leaves out what it stops at once more. It ends by itself: after some starts that
    made nothing it gives up what is left, and says its names, or has failed if that is too much (rounds_stuck)."""
    if LINUX or os.environ.get("SSBU_SHADER_WARM") == "0":
        return False
    if os.environ.get("SSBU_AOT_BY_GAME"):   # (the game that waits for this tool makes them itself next: runtime/gpu_vk.c pass_run)
        print("the graphics driver's pipelines: left to the game's own start (this run was started by the game)", flush=True)
        return False
    if warm_strict() and renderer_is_d3d11():
        print("the graphics driver's pipelines: left out, the game is set to draw with Direct3D 11 (display.ini's renderer)", flush=True)
        return False
    game = os.path.abspath(game or (os.path.join(ROOT, "build-linux", "ssbu") if HOST_LINUX else os.path.join(ROOT, "build", "ssbu.exe")))
    if not os.path.exists(game):
        fail("program", f"{os.path.relpath(game, ROOT) if game.startswith(ROOT) else game} is not there")
        return False
    data = os.path.join(ROOT, "dump", "aot", "warm_data")   # (a save of its own: the player's is not opened)
    os.makedirs(data, exist_ok=True)
    env = dict(os.environ, SSBU_VK_WARM_ONLY="1", SSBU_VK_WARM_FIRST="2" if first and menus else "1" if first else "0", SSBU_VK_WARM_FIRST_S="0",
               SSBU_HEADLESS="1", SSBU_ERROR_DIALOG="0", SDL_AUDIO_DRIVER="dummy",
               SSBU_VOLUME="0", SSBU_SKIP_MOVIES="1", SSBU_DATA_ROOT=data, SSBU_CWD=ROOT)
    if HOST_LINUX:   # (it is no game: the power profile stays; the same renderer as the game's, whatever the shell's environment)
        env.update(SSBU_POWER_PROFILE="0")
    quiet = PRIORITY_SAID == "low"
    flags = getattr(subprocess, "IDLE_PRIORITY_CLASS" if quiet else "BELOW_NORMAL_PRIORITY_CLASS", 0) | getattr(subprocess, "CREATE_NO_WINDOW", 0)
    nice = 10 if quiet and not menus else 0
    print("the graphics driver's pipelines: made now (some minutes, once for a graphics driver)", flush=True)
    said, lost, before, starts = -1, 0, 0, 0   # (before: what the starts until now made)
    died, clean = False, bool(RUN and not RUN.resumed)   # (clean: what an earlier run gave up is tried again)
    while True:
        wait_for_game()
        starts += 1
        env.update(SSBU_VK_PASS_DIED="01"[died], SSBU_VK_PASS_CLEAN="01"[clean and starts == 1])
        if RUN:
            RUN.say("The graphics driver's part" + (f", start {starts}" if starts > 1 else ""))
        try:
            p = subprocess.Popen([game, os.path.join("dump", "modules")], cwd=ROOT, env=env, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True, errors="replace",
                                 **({"preexec_fn": lambda: os.nice(max(0, nice - os.nice(0)))} if HOST_LINUX else {"creationflags": flags}))
        except OSError as e:
            print(f"the graphics driver's pipelines: not made ({e})", flush=True)
            fail("program", f"the game could not be started: {e}")
            return False
        tied = goes_with_us(p)
        result = {"fresh": 0, "at": -1, "noted": False, "names": [], "over": []}

        def read(p=p, result=result):
            nonlocal said
            for line in p.stderr:
                line = line.strip()
                m = re.match(r"\[vulkan\] warm only: (\d+) of (\d+)$", line)
                if m and int(m.group(2)):
                    at, of = int(m.group(1)), int(m.group(2))
                    result["at"] = at
                    if RUN and not first:
                        RUN.progress("pipelines", at, of)
                    if at * 100 // of != said:
                        said = at * 100 // of
                        print(f"{at:,} of {of:,} pipelines", flush=True)
                    continue
                m = re.match(r"\[vulkan\] warm only, new: (\d+)$", line)
                if m:
                    result["fresh"] = int(m.group(1))
                    if RUN:
                        RUN.progress("pipelines", 0, new=before + result["fresh"])
                elif line.startswith("[vulkan] warm only, done before:"):
                    result["noted"] = True
                elif line.startswith(("[vulkan] warm only: the menus'", "[vulkan] warm start: passed over", "[vulkan] load all:", "[vulkan] computed list:")):
                    note_missing(result, line)
                    print(line.replace("[vulkan] warm only: ", "the graphics driver's pipelines: ").replace("[vulkan] ", "  "), flush=True)
                elif line.startswith("[vulkan] warm only:"):
                    result["line"] = line
                    note_missing(result, line)
        reader = threading.Thread(target=read, daemon=True)
        reader.start()
        hung, gone, stands = False, True, Still()
        while True:
            try:
                p.wait(timeout=1.0)
                break
            except subprocess.TimeoutExpired:
                if stands.of(result["at"]) >= still:
                    hung, gone = True, ended(p)
                    break
            except BaseException:   # (Ctrl+C: it goes with this run)
                p.kill()
                raise
        reader.join(5.0)
        if tied:
            tied()
        if not gone:
            print(f"the graphics driver's pipelines: nothing finished for {still:.0f} s, and Windows could not end the pass: the graphics driver "
                  "holds it. Restart the PC, then start OpenSmash.exe: it goes on from here", flush=True)
            fail("driver", "the graphics driver holds the preparation and does not let it end")
            return False
        before += result["fresh"]
        if p.returncode == 0 and "line" in result:
            print(result["line"].replace("[vulkan] warm only: ", "the graphics driver's pipelines: "), flush=True)
            if not first:
                if RUN and "missing" in result:
                    RUN.missing(result["missing"], result["names"])
            return True
        if p.returncode == 0:   # (it ended without making any: the game does not draw with Vulkan here)
            print("the graphics driver's pipelines: nothing to make here (the game does not draw with Vulkan on this PC)", flush=True)
            fail("no_vulkan", "the game found no graphics card it can draw with through Vulkan")
            return False
        died = False
        if p.returncode == PASS_AGAIN and not hung:
            continue
        if p.returncode == 3 and not hung:   # (a game was started: once it has closed, again)
            continue
        if disk_low(cache):
            fail("disk_full", "the disk is full")
            return False
        if p.returncode == PASS_GAVE_UP and not hung:
            print(result.get("line", "").replace("[vulkan] warm only: ", "the graphics driver's pipelines: "), flush=True)
            fail("driver", "the graphics driver stops each time the shaders are given to it")
            return False
        died, how = True, f"finished nothing for {still:.0f} s" if hung else f"crashed (code {p.returncode & 0xFFFFFFFF:#x})"
        lost = 0 if result["noted"] else lost + 1
        if lost < PASS_LOST and pass_apart():
            print(f"the graphics driver's pipelines: the pass {how} after {result['fresh']:,} new ones; it goes on, and makes what was at the driver last", flush=True)
            continue
        print(f"the graphics driver's pipelines: the pass stopped, it {how}" + (f" {lost} times in a row before it could make one" if lost else ""), flush=True)
        fail("driver", f"the graphics driver stopped the preparation: it {how}")
        return False


LIST_KEPT = "list.json"   # (in dump/aot, beside the pack: --early's list, for the run that follows it)
LIST_HOURS = 6.0


def list_inputs(tree, pack, exe):
    """What a kept list stands for: the game's data (romfs.cfg and the files beside it), its executables, the pack and the tool."""
    folder = os.path.join(tree, "dump", "modules")
    with open(os.path.join(folder, "romfs.cfg"), "rb") as f:
        cfg = f.read()
    out = [hashlib.sha256(cfg).hexdigest()]
    named = [l.strip() for l in cfg.decode("utf-8-sig", "replace").splitlines()[1:] if l.strip().endswith(".layers")]
    for path in [os.path.join(folder, "romfs_patch.bin"), *(named or [os.path.join(folder, "romfs.layers")]), *module_images(tree), pack, exe]:
        st = os.stat(path) if os.path.exists(path) else None
        out.append([os.path.basename(path), st.st_size, st.st_mtime_ns] if st else [os.path.basename(path)])
    return out


def keep_list(tree, pack, exe, keys, untranslated, programs):
    path = os.path.join(os.path.dirname(pack), LIST_KEPT)
    with open(path + ".tmp", "w", encoding="utf-8") as f:
        json.dump({"inputs": list_inputs(tree, pack, exe), "keys": [list(k) for k in keys], "untranslated": untranslated, "programs": programs}, f)
    os.replace(path + ".tmp", path)


def kept_list(tree, pack, exe):
    """(keys, untranslated, how many programs) of the list --early kept, taken once and only for the same inputs, else None."""
    path = os.path.join(os.path.dirname(pack), LIST_KEPT)
    try:
        fresh = time.time() - os.path.getmtime(path) < LIST_HOURS * 3600
        with open(path, encoding="utf-8") as f:
            kept = json.load(f)
        os.remove(path)
        if fresh and kept["inputs"] == json.loads(json.dumps(list_inputs(tree, pack, exe))) and kept["keys"]:
            return [Key(*k) for k in kept["keys"]], kept["untranslated"], kept["programs"]
    except (OSError, ValueError, KeyError, TypeError):
        pass
    return None


PACK_KEPT = "programs.json"   # (Linux: what the pack beside it was read from)


def pack_inputs(tree, pack):
    """What the pack holds the programs of (the game's data, its executables, the code that looks for them) and its own files."""
    code = []
    for path in (__file__, A.__file__, os.path.join(ROOT, "media", "vulkan_pipelines.warm")):   # (the list: write_compute_pack)
        with open(path, "rb") as f:
            code.append(hashlib.sha256(f.read()).hexdigest())
    return [*code, *list_inputs(tree, pack, compute_pack(pack))]


def keep_pack(tree, pack, programs):
    path = os.path.join(os.path.dirname(pack), PACK_KEPT)
    with open(path + ".tmp", "w", encoding="utf-8") as f:
        json.dump({"inputs": pack_inputs(tree, pack), "programs": programs}, f)
    os.replace(path + ".tmp", path)


def kept_pack(tree, pack):
    """How many programs the pack of an earlier run holds when the game's files are still those it was read from, else None: an
    update that makes the shaders again does not read them again (14 s of a first preparation's 54 on four cores)."""
    try:
        with open(os.path.join(os.path.dirname(pack), PACK_KEPT), encoding="utf-8") as f:
            kept = json.load(f)
        if os.path.exists(pack) and kept["inputs"] == json.loads(json.dumps(pack_inputs(tree, pack))):
            return int(kept["programs"]) or None
    except (OSError, ValueError, KeyError, TypeError):
        pass
    return None


def drop_pack(tree, pack, log=print, wait=5.0):
    """The packs of a preparation that made everything, removed: the bytes given back. They are this tool's own way to hand the
    game's programs to its workers (410 MB, 122 as Windows stores it); the game never reads them. The next preparation writes
    them anew: on Windows it did so anyway, on Linux it reads the game's files again (14 s of 54 on four cores), so there only
    with "Save disk space". One cut short, the known shaders alone (--early) or the menus' (--menus) keep them for the run
    that follows. SSBU_SHADER_PACK_KEEP=1: always kept, as before. (macOS: tools/mac/shader_ahead.py removes its own.)
    wait: how many seconds to try again while something else has a file open (compact.exe still storing it on a slow disk, an
    antivirus); 0: once, and nothing said when it stays, since the end of the run tries again."""
    if os.environ.get("SSBU_SHADER_PACK_KEEP", "").strip() == "1" or not share_on():   # (not shared: another run may read them)
        return 0
    freed, until = 0, time.time() + wait
    try:
        if HOST_LINUX:
            import save_disk
            if not save_disk.saving(tree, write=False):
                return 0
        import compact
        for path in (os.path.join(os.path.dirname(pack), PACK_KEPT), pack, compute_pack(pack)):   # (its note first: never one without its pack)
            if os.path.isfile(path):
                size = compact.allocated(path)
                while True:
                    try:
                        os.remove(path)
                        break
                    except PermissionError:
                        if time.time() >= until:
                            raise
                        time.sleep(0.25)
                freed += size
        if freed:
            log(f"the programs' pack is no longer needed: {freed / 2**20:,.0f} MB given back")
    except OSError as e:   # (forget_stale_marker, after the next update, tries once more)
        if wait:
            log(f"  (the programs' pack stays: {e})")
    return freed


def drop_left_files(root=ROOT, log=print):
    """What an install whose shaders are all made still has: the packs (0.6.4-rc.4 and before kept them; one that something had open)
    and, for ten seconds each time, older versions' shader files (drop_old_versions). After an update that no preparation follows,
    which would do it. Not while one runs (its lock is taken, not waited for), nor a game."""
    cache, pack = os.path.join(root, "dump", "shadercache"), os.path.join(root, "dump", "aot", "programs.pack")
    if not os.path.isfile(os.path.join(cache, "complete.txt")) or game_running(cache):
        return 0
    lock = PrepareLock(cache)
    if not lock.acquire():
        return 0
    try:
        freed = drop_pack(root, pack, log)
        return freed + (drop_old_versions(cache, log, seconds=10)[1] if drop_unused_on(root) else 0)
    finally:
        lock.release()


BEGAN = time.time()
STORED = False   # (this run stored the shader files beside the last pipelines: store_beside)


STORE_S = 120   # (seconds store_shaders goes on at most)


def store_shaders(tree, cache, log, busy):
    """SSBU_COMPACT, or "Save disk space": the shader files and the pack stored compressed by Windows. Never fails the run.
    Two minutes at most: every shader is made by now and the player waits for nothing else. On a mechanical disk an older version's
    65,000 files took longer to remove than the 10 minutes after which the launcher stops a run that moves no further (0.6.6). The
    old files left go at the next preparations; the storing, by the launcher in the background (Windows: compact.py's LATER)
    or at the next preparation."""
    end = time.time() + STORE_S

    def ends():
        if time.time() > end:
            raise InterruptedError(f"{STORE_S} seconds are over")
        return busy()
    try:
        import compact
        if drop_unused_on(tree):
            drop_unused_translation(cache, SPIRV, log, until=end)
        if drop_unused_on(tree):
            drop_old_versions(cache, log, seconds=end - time.time(), busy=busy)
        how = stored_as()
        if how:   # (this run's own files are stored as they are made: only the others are looked at, tools/shaders/stored.py)
            t0, files, over = time.time(), stored.left(cache, how, BEGAN), False
            pack = os.path.join(tree, "dump", "aot", "programs.pack")
            if not drop_unused_on(tree) and os.path.isfile(pack):   # (else it is removed after this: drop_pack)
                files.append(pack)
            try:
                if files:
                    compact.compress(files, how, busy=ends)
                    log(f"  {len(files):,} files of the shaders looked at, and stored compressed by Windows, in {time.time() - t0:.0f} s")
                stored.note(cache, how, BEGAN)   # (only when all of them were seen to)
            except InterruptedError:   # (a game started, or the time is over: then the rest is left for later, below)
                over = time.time() > end
                if not over:
                    raise
        else:   # (nothing is stored here, or in a way that takes too long for a file just made)
            compact.run_from_env(tree, only=("shaders",), log=log, busy=ends)
            over = time.time() > end and "shaders" in compact.chosen(tree)
        if over:
            if sys.platform == "win32":
                compact.leave_for_later(tree)
                log("  (this disk is slow: the launcher stores the rest later, in the background)")
            else:   # (only Windows' launcher goes on with it: MainWindow.UpdateBuild.cs StoreTheRest)
                log("  (this disk is slow: the rest is stored at the next preparation)")
        return True
    except Exception as e:
        log(f"  (nothing compressed: {e})")
        return False


def store_beside(tree, cache):
    """store_shaders beside the last pipelines (SSBU_SHADER_STORE_BESIDE=0: after them, as before): by then every
    SPIR-V file is there, stored as it was made, and nothing reads or writes the pack any more, so what is left is the pack
    (0.4 GB) and the look at 65,000 files, 13 s at the end of a first install. Not when the Direct3D 11 pass follows, which
    reads the pack and makes files of its own. Returns what ends it: called after the pipelines, it waits for the rest,
    but for a game that started meanwhile it gives up, and the next preparation does it."""
    if tree is None or LINUX or sys.platform != "win32" or os.environ.get("SSBU_SHADER_STORE_BESIDE") == "0" or not dxbc_skip(cache):
        return lambda stopped=False: None
    said, done, stop = [], [], threading.Event()

    def busy():
        if stop.is_set():
            raise InterruptedError("a game started")
        return game_running(cache)
    thread = threading.Thread(target=lambda: done.append(store_shaders(tree, cache, said.append, busy)), daemon=True)
    thread.start()

    def finish(stopped=False):
        global STORED
        while thread.is_alive():
            if stopped or game_running(cache):
                stop.set()
            thread.join(0.5)
        STORED = done == [True] and not stop.is_set()
        for line in said:   # (after the pipelines' own lines, not among them)
            print(line, flush=True)
    return finish


def run_queue(exe, pack, cache, jobs, dry, found=None, early=False, store=None, every=False, menus=False):
    """Discovery once (found: done already), then the keys not cached yet through N workers pulling from one queue.
    early: the known shaders' SPIR-V alone. store: the tree whose shader files are stored beside the last pipelines.
    every: all the keys, not only the likely ones (likely_only). menus: ends once the menus' pipelines are made (None)."""
    if not found:
        print("getting ready: listing the shaders (translating the vertex programs)...", flush=True)
    keys, untranslated = found or discover(exe, pack, cache)
    known = {k.key for k in keys}
    drawn = [k for k in drawn_keys(cache) if k.key not in known]   # (the variants the game drew that the files don't say)
    if drawn:
        print(f"{len(drawn):,} more keys the game compiled at a first draw ({DRAWN_KEYS})", flush=True)
    keys = keys + drawn
    if early and not spirv_first():
        return None
    if spirv_first() and not dry:
        # (what the game is known to draw with first - a fifth of the programs - then its first pipelines: from there on a
        # player waits for nothing. Behind it, while no game runs: the rest of the programs, before the other pipelines -
        # a match waits for those of its own fighters and stage, but not for a program in no list, whose first draw would
        # then translate it too, 15 ms)
        compute_list(cache, exe, pack)
        first, rest = known_first(cache, keys)
        first += listed_more(cache, first + rest)
        if RUN and not (early or menus):   # (the bar's whole length, before anything is made)
            rest = rest if every else likely_only(exe, pack, cache, first, rest)
            have = spirv_keys(cache, SPIRV)
            RUN.expect("files", len(first) + len(rest), sum(1 for k in first + rest if cached(k, have)))
            RUN.expect("pipelines", listed_count())
            if not dxbc_skip(cache):   # (Direct3D 11 draws here: its own files, an hour of work)
                there = cached_keys(cache, spirv=SPIRV)
                own = d3d11_known(cache, keys)
                RUN.expect("direct3d11", len(own), sum(1 for k in own if cached(k, there)))
        compute = start_compute(exe, pack, cache)
        # (Linux: every core for these, some seconds that the player waits for; the rest leaves two free)
        made = run_spirv_pass(exe, pack, cache, first, max(jobs, min(os.cpu_count() or 1, 2 * default_jobs())) if HOST_LINUX else jobs)
        compute()
        if made:
            write_vulkan_ready(cache, SPIRV)   # (a game started from here on does not prepare them again: gpu_vk.c)
        if PREP:
            PREP.say("rest")
        if early or vulkan_part_only():
            return None if made else False
        if made and menus:
            pipeline_warm(cache, first=True, menus=True)
            return None
        if made and rest:
            made = run_spirv_pass(exe, pack, cache, rest if every or RUN else likely_only(exe, pack, cache, first, rest), jobs, rest=True)
        untranslated_told()
        if made and RUN and not UNWRITTEN and not RUN.unread:
            RUN.files_made(RUN.read_from)
        if made:
            finish = store_beside(store, cache)
            try:
                pipelines_linux(cache) if HOST_LINUX else pipeline_warm(cache)
            except BaseException:   # (Ctrl+C)
                finish(True)
                raise
            finish()
        if os.environ.get("SSBU_SHADER_VULKAN_ONLY") == "1":   # (for measuring the first pass alone: no DXBC pass)
            print("the Direct3D 11 pass is left out (SSBU_SHADER_VULKAN_ONLY=1)", flush=True)
            return False
        why = dxbc_skip(cache) if made else ""
        if why:
            global DXBC_SKIPPED
            DXBC_SKIPPED = True
            print(f"the Direct3D 11 shaders are not made: {why}. If the game ever draws with Direct3D 11 (renderer = auto "
                  "falling back, or set so), it makes each at its first use, and the launcher's Prepare Shaders then makes "
                  "the rest (SSBU_SHADER_DXBC=1: always made, as 0.6.3)", flush=True)
            return True
    have = cached_keys(cache, spirv=SPIRV)
    whole, keys = keys, keys if dry or every else d3d11_known(cache, keys)
    if len(keys) < len(whole):
        print(f"Direct3D 11's shaders: the {len(keys):,} the game is known to draw with, which take longer than Vulkan's; it makes any of the other "
              f"{len(whole) - len(keys):,} at its first use, and keeps it (SSBU_SHADER_ALL=1 makes them all)", flush=True)
    todo = [k for k in keys if not cached(k, have)]
    if dry:
        print(f"the cache has {len(have)} vertex/pixel keys; {len(have & {k.key for k in keys})} of them are among the {len(keys)} found here"
              + (f"; {untranslated} programs not translated (no key)" if untranslated else ""))
        return False
    times_dir = os.path.dirname(pack)   # (dump/aot: the times outlive a cleared cache)
    times = load_times(times_dir)
    todo = order(todo, times)
    print(f"{len(keys):,} shaders, {len(keys) - len(todo):,} in the cache already, {len(todo):,} to compile"
          + (f"; {sum(1 for k in todo if k.key in times):,} of them timed on an earlier run (longest first)" if times else ""), flush=True)
    totals = collections.Counter()
    totals["keys"] = len(keys)
    totals["existing"] = len(keys) - len(todo)
    totals["untranslated"] = untranslated   # (the discovery pass's: the workers add any of their own)
    if todo:
        jobs = max(1, min(jobs, len(todo)))
        print(f"compiling with {jobs} processes at {PRIORITY_SAID} priority (stop it with " + ("Ctrl+C" if HOST_LINUX else "closing this window") + ": "
              "what is done stays done)", flush=True)

        kept = []   # (what the last save wrote: said once the bar's line is complete, or the stop said)

        def save(snapshot, last):
            saved = save_times(times_dir, snapshot)
            if last:
                kept.append(len(saved))

        def kept_said():
            if kept:
                print(f"compile times kept for {kept[-1]:,} shaders ({os.path.join(os.path.relpath(times_dir, ROOT), TIMES_FILE)})", flush=True)
        try:
            show = Progress(sys.stdout, window=None)
            if SPIRV and not spirv_first():   # (one pass makes both files of a key: its progress is the Vulkan part's too)
                show = said_to_lock(show)
            if RUN:
                RUN.say("Direct3D 11's shaders")
                if not RUN.steps["direct3d11"][1]:
                    RUN.expect("direct3d11", len(keys), len(keys) - len(todo))
                if LINUX:   # (warm_pass draws each of them after this: the bar's whole length)
                    RUN.expect("warm", len(keys))
                show = said_to_run(show, "direct3d11")
            totals.update(serve(exe, pack, cache, todo, jobs, times, show, save=save, paused=game_running))
        except KeyboardInterrupt:
            print("\n" + STOPPED)
            kept_said()
            raise
        kept_said()
    unwritten(totals["unwritten"])
    print(summary(totals))
    return not totals["died"]


# ---- one preparation at a time: the launcher's background one and a game's own (runtime/gpu_vk.c prep_main) ----
# Both run this tool on the same cache. They share (SSBU_SHADER_SHARE=0: not shared, each as before):
#   prepare.lock      held by the run that prepares, for its life (Windows: the file goes with the process, however it
#                     ends). It holds one line, "list <percent>", "vulkan <percent>" or "rest": a game that starts while
#                     the launcher's run is still making the Vulkan renderer's shaders shows that progress and waits for
#                     that run instead of starting a second one; a second run of this tool waits for the first.
#   game_waits.lock   held by a game while it waits: the run does not pause for that game (game_running), it is the
#                     one the game is waiting for.
#   vulkan_ready.txt  "spirv <names>", written as soon as the SPIR-V of every program the game is known to draw with is
#                     made (known_first; the rest follow behind, complete.txt comes after them and after
#                     Direct3D 11's, an hour later): the game reads either, so it does not prepare again what is there.
PREPARE_LOCK = "prepare.lock"
GAME_WAITS = "game_waits.lock"
VULKAN_READY = "vulkan_ready.txt"
PREP = None   # (this run's PrepareLock, while it holds it)


def share_on():
    return os.environ.get("SSBU_SHADER_SHARE", "1").strip() != "0"


def cards_now(cache, root=None, again=False):
    """The card the game draws with, as a list of one (tools/shaders/card.py Card), and no other in this PC. In a moment in which the
    cards cannot be asked, the last preparation's; [] when there was none."""
    found = R.cards()
    if MADE_FOR:   # (this run's stays the one it began with; its driver may be another by now)
        return [MADE_FOR._replace(driver=next((v for i, v in found if i == MADE_FOR.id), MADE_FOR.driver))]
    return [C.drawing(root or ROOT, cache, found, again)] if found else [C.last(cache, c) for c in R.known(cache)]


MADE_FOR = None   # (this run's card: make_for)


def make_for(cards):
    """The translation of the programs that this card's game reads is the one made (the translator reads these variables)."""
    global MADE_FOR
    if not cards:
        return
    card = MADE_FOR = cards[0]
    os.environ["SSBU_EXACT_F16"], os.environ["SSBU_VK_VERTEX_INPUT"] = "01"[card.exact], "01"[card.vertices]
    print(f"the shaders are made for the card the game draws with, {card.id}"
          + ("; f32tof16 written out, as an AMD card needs it (#353)" if card.exact else "")
          + ("; it fetches the vertices itself, so the programs are shorter" if card.vertices else ""), flush=True)


def listed_count():
    """How many pipelines the shipped list has."""
    try:
        with open(os.path.join(ROOT, "media", "vulkan_pipelines.warm"), "rb") as f:
            size = WARM_LIST_HEAD.unpack(f.read(WARM_LIST_HEAD.size))[1]
            return (os.fstat(f.fileno()).st_size - WARM_LIST_HEAD.size) // size
    except (OSError, struct.error, ZeroDivisionError):
        return 0


def drop_unused_on(tree):
    """SSBU_SHADER_DROP_UNUSED=1, or "Save disk space" on with it unset: after a preparation that made an AMD card's
    translation (exact_by_card), the plain translation's SPIR-V of the same library - which this PC's game never
    reads - is removed (3.2 GB on an install that has both). 0: kept, as 0.6.3."""
    value = os.environ.get("SSBU_SHADER_DROP_UNUSED")
    if value is not None:
        return value.strip() == "1"
    import save_disk   # (config/save_disk.txt; on with no file in a new install)
    return save_disk.saving(tree)


def slow_drive(path):
    """The file system's name when it looks for each file through the whole folder (exFAT, FAT32): with the shaders' tens of thousands of
    files in one folder an install took a median of 27 minutes for them, 5 on NTFS. Else "" (OpenSmash.Core/DiskSpace.cs SlowForMany)."""
    if sys.platform != "win32":
        return ""
    import disk_room
    v = disk_room.volume(path)
    return v[0] if v and v[0].upper() in ("EXFAT", "FAT32", "FAT") else ""


def ready_slow_drive(tree, cache):
    """Before the files are made on such a drive: it is said, and what an older version made goes first, not last (store_shaders), so that
    the folder does not hold both. Five minutes at most; the end of the preparation takes the rest."""
    kind = slow_drive(cache)
    if not kind:
        return
    print(f"this drive is {kind}: the shaders take about 5 times longer on it than on an NTFS drive (many small files)", flush=True)
    if drop_unused_on(tree):
        drop_old_versions(cache, seconds=300, busy=lambda: game_running(cache))


def drop_unused_translation(cache, spirv, log=None, until=None):
    """The other translation's SPIR-V files of `spirv`'s library (spirv_siblings), and its vulkan_ready.txt line, removed:
    (files, bytes). A game that reads them after all (another card put in) makes them again at its start. until: when to stop at
    the latest (time.time(); the rest at the next preparation)."""
    log = log or (lambda m: print(m, flush=True))
    others = spirv_siblings(spirv) - {spirv} if spirv else set()
    files = size = 0
    if not others:
        return files, size
    for n in bigdir.listdir(cache):
        if until and files % 256 == 255 and time.time() > until:
            break
        if n.endswith(".spv") and any(n.startswith(o + "_") for o in others):
            p = os.path.join(cache, n)
            try:
                size += os.path.getsize(p)
                os.remove(p)
                files += 1
            except OSError:
                pass
    path = os.path.join(cache, VULKAN_READY)
    try:
        with open(path, encoding="utf-8") as f:
            lines = f.read().splitlines()
        with open(path, "w", encoding="utf-8", newline="\n") as f:
            f.write("".join(l + "\n" for l in lines if l[6:] not in others or not l.startswith("spirv ")))
    except OSError:
        pass
    if files:
        log(f"the other translation's Vulkan shaders, which this PC's game does not read: {files:,} files, "
            f"{size / 2**30:.2f} GB removed (SSBU_SHADER_DROP_UNUSED=0 keeps them)")
    return files, size


MSL_VERSION = re.compile(r"#define SHADER_CACHE_MSL_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)")
OLD_FILE = re.compile(r"(?:g(\d+)\.[0-9a-f]{8}|v(\d+)|m(\d+))_(?:vs|ps|cs)_[0-9a-f_]+\.(?:spv|dxbc|metal)")


def drop_old_versions(cache, log=None, seconds=None, busy=None):
    """The shader files made by older versions of the translator: their names say so (SHADER_CACHE_SPV_VERSION, _DXBC_VERSION, macOS' _MSL_VERSION),
    and no program of this version opens them. An install updated from 0.6.3 kept 65,000 of them, 3.5 GB. Of today's version
    everything stays, both translations and Linux's (g1003, g1053, g1023, g1073), and so does anything newer. seconds: how long to go
    on at most (the rest at the next time); busy(): asked now and then, it stops this by raising. (files, bytes)."""
    try:
        with open(os.path.join(ROOT, "runtime", "gpu_shader_cache.h"), encoding="utf-8") as f:
            text = f.read()
        major, spv, dxbc = cache_version(), int(SPV_VERSION.search(text).group(1)), int(dxbc_version())
        msl = major * 100 + int(MSL_VERSION.search(text).group(1))
        steps = [int(re.search(rf"#define SHADER_CACHE_SPV_{n} (\d+)", text).group(1)) for n in ("EXACT_F16", "VERTEX_INPUT")]
    except (OSError, AttributeError, TypeError, ValueError):   # (a header this cannot read: nothing is old)
        return 0, 0
    # (today's own, asked first: a revision that reaches a step would be read as an older one with it)
    today = {major * 100 + spv + a + b for a in (0, steps[0]) for b in (0, steps[1])}

    def old(name):
        m = OLD_FILE.fullmatch(name)
        if not m:
            return False
        if m.group(2):
            return int(m.group(2)) < dxbc
        if m.group(3):   # (the packs, ahead_m<version>.pack: tools/mac/shader_ahead.py's own)
            return int(m.group(3)) < msl
        if int(m.group(1)) in today:
            return False
        of, revision = divmod(int(m.group(1)), 100)
        for step in sorted(steps, reverse=True):   # (50: the exact-f32tof16 translation, 20: Linux's vertices)
            revision -= step if revision >= step else 0
        return (of, revision) < (major, spv)
    files = size = 0
    until = None if seconds is None else time.time() + seconds
    for n in [n for n in bigdir.listdir(cache) if old(n)]:
        if files % 256 == 255 and (until and time.time() > until or busy and busy()):
            break
        p = os.path.join(cache, n)
        try:
            size += os.path.getsize(p)
            os.remove(p)
            files += 1
        except OSError:
            pass
    if files:
        (log or (lambda m: print(m, flush=True)))(f"shaders an older version of OpenSmash made, which this one does not read: {files:,} files, "
                                                  f"{size / 2**30:.2f} GB removed (SSBU_SHADER_DROP_UNUSED=0 keeps them)")
    return files, size


def vulkan_part_only():
    """A run started by a game (--by-game) makes what that game waits for and no more: the SPIR-V. The graphics
    driver's pipelines and Direct3D 11's shaders (an hour of fxc) are the launcher's background run's. Not with
    SSBU_SHADER_SHARE=0 or SSBU_SHADER_SPIRV_FIRST=0 (one pass, as #417 ran it)."""
    return bool(os.environ.get("SSBU_AOT_BY_GAME")) and share_on() and spirv_first()


def spirv_siblings(spirv):
    """The SPIR-V names of every translation of the same version and library as `spirv` ("g1003.<library>"), its own with them: which
    one a card's game reads is the card's (runtime/gpu_vk_card.h). {spirv}: names of another translator's."""
    m = re.match(r"g(\d+)\.([0-9a-f]+)$", spirv or "")
    if not m:
        return {spirv} if spirv else set()
    with open(os.path.join(ROOT, "runtime", "gpu_shader_cache.h"), encoding="utf-8") as f:
        text = f.read()
    spv = SPV_VERSION.search(text)
    if not spv:
        return {spirv}
    base = cache_version() * 100 + int(spv.group(1))
    every = {f"g{base + extra}.{m.group(2)}" for extra in translations(text)}
    return every if spirv in every else {spirv}


def translations(text):
    """What each translation adds to the number in the files' names (runtime/gpu_shader_cache.h's text)."""
    exact, vertices = (int(m.group(1)) if m else 0 for m in (EXACT_F16.search(text), VERTEX_INPUT.search(text)))
    return {0, exact, vertices, exact + vertices}


def write_vulkan_ready(cache, spirv):
    if not spirv or not share_on():
        return
    path = os.path.join(cache, VULKAN_READY)
    keep = []
    try:   # (the other translation's line stays: the launcher's and an AMD game's runs share the folder)
        with open(path, encoding="utf-8") as f:
            keep = [l for l in f.read().splitlines() if l.startswith("spirv ") and l[6:] in spirv_siblings(spirv) and l[6:] != spirv]
    except OSError:
        pass
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("".join(l + "\n" for l in keep) + f"spirv {spirv}\n")


def vulkan_ready(cache, spirv):
    """Whether vulkan_ready.txt says the SPIR-V files named `spirv` are all made."""
    if not spirv:
        return False
    try:
        with open(os.path.join(cache, VULKAN_READY), encoding="utf-8") as f:
            return f"spirv {spirv}" in f.read().splitlines()
    except OSError:
        return False


def forget_vulkan_ready(cache, spirv):
    """vulkan_ready.txt for other names than this run makes (another translator): removed. One for these names stays
    while this run looks for new keys, so a game started meanwhile does not wait for a cache that is there."""
    path = os.path.join(cache, VULKAN_READY)
    if os.path.exists(path) and not any(vulkan_ready(cache, s) for s in spirv_siblings(spirv)):
        os.remove(path)
        return True
    return False


def held(path):
    """Windows: whether a process holds the lock file `path` now (its holder shares neither writing nor deleting, so
    removing it is refused). One nobody holds - left by a power cut - is removed by the asking."""
    if not os.path.exists(path):
        return False
    try:
        os.remove(path)
    except PermissionError:
        return True
    except OSError:
        return os.path.exists(path)
    return False


def game_waits(cache):
    """A game is waiting for the Vulkan renderer's shaders (it holds game_waits.lock: gpu_vk.c prep_main)."""
    if HOST_LINUX:
        return share_on() and flocked(os.path.join(cache, GAME_WAITS), os.O_RDWR)
    return os.name == "nt" and share_on() and held(os.path.join(cache, GAME_WAITS))


class PrepareLock:
    """prepare.lock (see above). Windows: made new with delete-on-close and no write or delete sharing, so it is
    there exactly while this process lives. Elsewhere: made new with this process's id in a second line, and one
    whose process is gone is taken over."""

    RECORD = 64

    def __init__(self, cache):
        self.cache = cache
        self.path = os.path.join(cache, PREPARE_LOCK)
        self.fd = None
        self.said = None

    def acquire(self):
        if self.fd is not None:
            return True
        if os.name == "nt":
            import ctypes
            import msvcrt
            k = ctypes.WinDLL("kernel32", use_last_error=True)
            k.CreateFileW.restype = ctypes.c_void_p
            k.CreateFileW.argtypes = (ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p, ctypes.c_uint32,
                                      ctypes.c_uint32, ctypes.c_void_p)
            for _ in range(2):
                # (GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, CREATE_NEW, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_DELETE_ON_CLOSE)
                h = k.CreateFileW(self.path, 0xC0000000, 0x1, None, 1, 0x80 | 0x04000000, None)
                if h and h != ctypes.c_void_p(-1).value:
                    self.fd = msvcrt.open_osfhandle(h, 0)
                    return True
                if held(self.path):   # (else: it was nobody's and is gone - once more)
                    return False
            return False
        for _ in range(2):
            try:
                self.fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_RDWR, 0o644)
                os.write(self.fd, b" " * (self.RECORD - 1) + b"\n" + str(os.getpid()).encode() + b"\n")
                return True
            except FileExistsError:
                try:
                    with open(self.path, encoding="utf-8", errors="replace") as f:
                        pid = int(f.read().split("\n")[1])
                    os.kill(pid, 0)
                    return False
                except (OSError, ValueError, IndexError):
                    try:
                        os.remove(self.path)
                    except OSError:
                        return False
        return False

    def wait(self, poll=1.0, sleep=time.sleep, log=print):
        """Holds the lock, after waiting for the run that has it. False when interrupted."""
        said = False
        try:
            while not self.acquire():
                if not said:
                    log("another shader preparation is running (the game's own, or the launcher's): waiting for it; "
                        "what it makes is not made twice", flush=True)
                    said = True
                sleep(poll)
        except KeyboardInterrupt:
            return False
        if said:
            log("the other shader preparation has ended: going on from what it made", flush=True)
        return True

    def say(self, phase, pct=0):
        """The run's state for a game that starts meanwhile: "list <pct>", "vulkan <pct>" or "rest"."""
        if self.fd is None:
            return
        text = f"{phase} {max(0, min(100, int(pct)))}"
        if text == self.said:
            return
        self.said = text
        try:
            os.lseek(self.fd, 0, os.SEEK_SET)
            os.write(self.fd, text.ljust(self.RECORD - 1).encode("ascii") + b"\n")
        except OSError:
            pass

    def release(self):
        if self.fd is None:
            return
        try:
            os.close(self.fd)   # (Windows: the file goes with its last handle)
        except OSError:
            pass
        self.fd = None
        if os.name != "nt":
            try:
                os.remove(self.path)
            except OSError:
                pass


def said_to_lock(show):
    """`show` (a Progress), with the percent it draws also written to the lock as the Vulkan part's."""
    def both(state, **more):
        if PREP and all(of is not None for _d, of in state):
            done, of = sum(d for d, _o in state), sum(o for _d, o in state)
            PREP.say("vulkan", int(100 * share(done, of, more.get("work"))))
        return show(state, **more)
    return both


def said_to_run(show, step):
    """`show`, with the count in prepared.json too, after those that were there."""
    before = RUN.steps[step][0]

    def both(state, **more):
        if all(of is not None for _d, of in state):
            done = sum(d for d, _o in state)
            RUN.progress(step, before + done, new=done)
        return show(state, **more)
    return both


# ---- the queue: discovery, ordering, the workers ---------------------------------------------------------
Key = collections.namedtuple("Key", "kind hash mask size")   # kind "vs", "ps" or "pa" (alpha-tested pixel); mask None for a vertex program
TIMES_FILE = "compile_times.txt"   # (in dump/aot, with the pack: "<kind> <hash> [<mask>] <ms>" per key compiled)


def key_of(kind, hash_, mask):
    """What a key is known by in sets and the times file: ("vs", hash) or ("ps", hash, mask)."""
    return (kind, hash_) if kind == "vs" else (kind, hash_, mask)


Key.key = property(lambda k: key_of(k.kind, k.hash, k.mask))
Key.line = property(lambda k: f"{k.kind} {k.hash}" if k.kind == "vs" else f"{k.kind} {k.hash} {k.mask}")


def parse_key_line(line):
    """A key of shaderaot --dry's output ("vs <hash> <size>", "ps <hash> <mask> <size>"; the size
    is optional, as older tools printed none), else None."""
    p = line.split()
    if len(p) >= 2 and p[0] == "vs" and len(p[1]) == 16:
        return Key("vs", p[1].lower(), None, int(p[2]) if len(p) > 2 and p[2].isdigit() else 0)
    if len(p) >= 3 and p[0] in ("ps", "pa") and len(p[1]) == 16 and len(p[2]) == 8:
        return Key(p[0], p[1].lower(), p[2].lower(), int(p[3]) if len(p) > 3 and p[3].isdigit() else 0)
    return None


ALPHA_SALT = 0x616C706861743032   # (gpu_d3d11.c find_shader_ex: an alpha-tested variant's cache key)


def alpha_file_hash(hash_):
    """The cache file's hash of a program's alpha-tested variant."""
    return f"{((int(hash_, 16) ^ ALPHA_SALT) * 1099511628211) & 0xFFFFFFFFFFFFFFFF:016x}"


def cached(key, have):
    """Whether a key's file is in the cache (an alpha-tested variant under its salted hash)."""
    if key.kind == "pa":
        return key_of("ps", alpha_file_hash(key.hash), key.mask) in have
    return key.key in have


DRAWN_KEYS = "drawn_keys.txt"   # (in the cache folder: the renderer's programs compiled at their first draw)


def drawn_keys(cache):
    """The keys the game compiled at a first draw (gpu_d3d11.c writes them), once each."""
    try:
        with open(os.path.join(cache, DRAWN_KEYS), encoding="ascii", errors="replace") as f:
            keys = [k for k in (parse_key_line(line) for line in f) if k]
    except OSError:
        return []
    return list({k.key: k for k in keys}.values())


def parse_done_line(line):
    """A worker's answer ("done vs <hash> <outcome> <ms>", "done ps <hash> <mask> <outcome> <ms>"):
    (key, outcome, ms), else None."""
    p = line.split()
    if len(p) == 5 and p[0] == "done" and p[1] == "vs":
        return key_of("vs", p[2].lower(), None), p[3], int(p[4]) if p[4].isdigit() else 0
    if len(p) == 6 and p[0] == "done" and p[1] in ("ps", "pa"):
        return key_of(p[1], p[2].lower(), p[3].lower()), p[4], int(p[5]) if p[5].isdigit() else 0
    return None


def discover(exe, pack, cache):
    """Every key once, in pack order, and how many programs got no key because the translator gave
    up on them: shaderaot --dry (one process, its vertex translations shared out before it: it translates the vertex programs to know the pixel
    programs' inputs; a vertex program it cannot translate, or a pixel program with no vertex
    program whose inputs it cannot read, is listed in no key, only counted on its last line)."""
    with tempfile.TemporaryDirectory(prefix="aot-vertex-") as work:   # (SSBU_AOT_LIST_JOBS=1: all in the one process)
        files, n = [], list_jobs()
        if n > 1:
            files = [os.path.join(work, f"{i}.bin") for i in range(n)]
            shares = [subprocess.Popen([exe, pack, cache, "--vertex-share", str(i), str(n), f], stdout=subprocess.DEVNULL,
                                       stderr=subprocess.DEVNULL, **low_priority()) for i, f in enumerate(files)]
            for p in shares:   # (one that fails: the listing translates its programs itself)
                p.wait()
        r = subprocess.run([exe, pack, cache, "0", "1", "--dry", "--names", os.path.join(os.path.dirname(pack), computed.NAMES), *(a for f in files if os.path.exists(f) for a in ("--vertex-known", f))],
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    if r.returncode:
        raise SystemExit(f"shaderaot --dry failed (code {r.returncode}): {r.stderr.strip().splitlines()[-1] if r.stderr.strip() else ''}")
    keys = [k for k in (parse_key_line(l) for l in r.stdout.splitlines()) if k]
    counts = totals_from_parts([l for l in r.stderr.splitlines() if l.startswith("part ")])
    return keys, counts["untranslated"] if counts else 0


def cache_file_name(key, version):
    """The cache file a key is kept in (runtime/gpu_shader_cache.h: jump-table hash 0)."""
    return f"v{version}_{key.kind}_{key.hash}_{key.mask or '00000000'}_{'0' * 16}.dxbc"


def cached_keys(cache, version=None, spirv=None):
    """The keys of this version's files in the cache folder; with `spirv` (the start of the SPIR-V files'
    names: spirv_names), the keys that have that file as well."""
    version = dxbc_version() if version is None else version
    have, have_spirv = set(), set()
    for name in bigdir.listdir(cache):
        k = parse_cache_file_name(name, version)
        if k:
            have.add(k)
        elif spirv:
            k = parse_spirv_file_name(name, spirv)
            if k:
                have_spirv.add(k)
    return have & have_spirv if spirv else have


def spirv_file_name(key, spirv):
    """The SPIR-V file of a key (runtime/gpu_shader_cache.h's shader_cache_file_spv: jump-table hash 0)."""
    return f"{spirv}_{key.kind}_{key.hash}_{key.mask or '00000000'}_{'0' * 16}.spv"


def parse_spirv_file_name(name, spirv):
    parts = name[:-4].split("_") if name.endswith(".spv") else []
    if len(parts) == 5 and parts[0] == spirv and parts[1] in ("vs", "ps") and parts[4] == "0" * 16:
        return key_of(parts[1], parts[2], parts[3])
    return None


def parse_cache_file_name(name, version):
    parts = name[:-5].split("_") if name.endswith(".dxbc") else []
    if len(parts) == 5 and parts[0] == "v" + str(version) and parts[1] in ("vs", "ps") and parts[4] == "0" * 16:
        return key_of(parts[1], parts[2], parts[3])
    return None


def load_times(folder):
    """The compile times recorded by earlier runs: {key: ms}. A missing or damaged file is empty."""
    times = {}
    try:
        with open(os.path.join(folder, TIMES_FILE), encoding="utf-8") as f:
            for line in f:
                p = line.split()
                if len(p) == 3 and p[0] == "vs" and p[2].isdigit():
                    times[key_of("vs", p[1].lower(), None)] = int(p[2])
                elif len(p) == 4 and p[0] == "ps" and p[3].isdigit():
                    times[key_of("ps", p[1].lower(), p[2].lower())] = int(p[3])
    except OSError:
        pass
    return times


def save_times(folder, times):
    """The times merged with what the file has (a run that stopped keeps the earlier records),
    written whole, through a temporary file."""
    merged = load_times(folder)
    merged.update(times)
    path = os.path.join(folder, TIMES_FILE)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        for key, ms in merged.items():
            f.write(" ".join(key) + f" {ms}\n")
    os.replace(tmp, path)
    return merged


MS_PER_BYTE = {"vs": 0.16, "ps": 0.10}   # (a compile's cost by its input's size, where no time is recorded: measured on one
                                         # PC, only their ratio matters; recalibrated from the timed keys when there are any)


def weights(keys, times):
    """How much of the work each key is, by key: its recorded compile time where there is one,
    else its input's size at the going rate for its kind, from the keys of that kind that were
    timed (the sizes track the times closely: a rank correlation of 0.96 over the game's)."""
    rate = dict(MS_PER_BYTE)
    for kind in rate:
        timed = [(times[k.key], k.size) for k in keys if k.kind == kind and k.key in times and k.size > 0]
        if timed:
            rate[kind] = sum(ms for ms, _size in timed) / sum(size for _ms, size in timed)
    return {k.key: float(times[k.key]) if k.key in times else k.size * rate.get(k.kind, rate["ps"]) + 1.0 for k in keys}   # ("pa": a pixel program)


def order(keys, times):
    """The queue's order: keys never timed first (an unknown is taken for expensive until measured),
    vertex programs before pixel programs and larger first among them; then the timed ones,
    longest first. Ties keep the order given (the pack's)."""
    def rank(ik):
        i, k = ik
        ms = times.get(k.key)
        return (0, k.kind != "vs", -k.size, i) if ms is None else (1, -ms, i)
    return [k for _i, k in sorted(enumerate(keys), key=rank)]


class Worker:
    """One shaderaot --serve process: keys written to it, answers read back."""
    IN_FLIGHT = 1   # keys a worker holds at once: one. A second sent ahead would wait behind the first,
                    # and the queue's first keys are its longest compiles (a key behind the 29-minute one
                    # waits 29 minutes); the pipe's round trip is well under a millisecond against an
                    # average compile of about 400 ms, so nothing is gained by it either.

    def __init__(self, proc):
        self.proc = proc
        self.pending = collections.deque()   # keys sent, not answered yet
        self.errors = []                     # compiler failures it reported (its stderr)
        self.sent = 0
        self.drain = threading.Thread(target=self._drain_stderr, daemon=True)
        self.drain.start()

    def _drain_stderr(self):   # (the compiler's own chatter would fill the pipe and stop the worker)
        for line in self.proc.stderr:
            if ("shader compiler failed" in line or "glslang failed" in line or "could not be written" in line or line.startswith("not translated: ")) and len(self.errors) < 50:
                self.errors.append(line.rstrip())

    def send(self, key):
        self.proc.stdin.write(key.line + "\n")
        self.proc.stdin.flush()
        self.sent += 1
        self.pending.append(key)

    def receive(self):
        """(key, outcome, ms) of the next answer; None once the worker has stopped."""
        while True:
            line = self.proc.stdout.readline()
            if not line:
                return None
            got = parse_done_line(line)
            if got:
                return got
            if line.startswith("done "):   # (another answer than this one reads: it would be waited for, key by key)
                self.errors.append(f"an answer that cannot be read, its worker is ended: {line.strip()}")
                self.proc.kill()
                return None

    def close(self):
        try:
            self.proc.stdin.close()
        except OSError:
            pass


GAME_RUNNING = "Local\\ssbu-game-running"   # (runtime/gpu_d3d11.c WARM_GAME: the game holds it while it runs)
GAME_LOCK = "game.lock"   # (Linux: runtime/gpu_d3d11.c WARM_GAME_LOCK, in the shader cache, held shared by each game)
PAUSE_POLL = 1.0   # seconds between looks at whether the game still runs


def flocked(path, mode=os.O_RDONLY):
    """Linux: whether a process holds `path` now (flock, shared or not): then it cannot be taken exclusively."""
    import fcntl
    try:
        fd = os.open(path, mode)
    except OSError:
        return False
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        return True
    except OSError:
        return False
    finally:
        os.close(fd)   # (and with it the exclusive lock, when it was taken)
    return False


def game_holds_lock(cache):
    """Linux: whether a game holds <cache>/game.lock now (each holds it shared)."""
    return flocked(os.path.join(cache, GAME_LOCK))


def game_running(cache=None):
    """Whether the game runs (Windows: its mutex is there; Linux: it holds game.lock in the shader cache). The
    compile pauses meanwhile: its workers on every core left the game nothing as it started. On Linux they went on
    beside the game until this lock (#589 made the launcher's background run every player's case: a Steam Deck's
    menus and first matches shared its 4 cores with it). Not when the game itself started it (--by-game): then the
    game waits for the compile, with its progress on the loading screen."""
    if os.environ.get("SSBU_AOT_BY_GAME") or os.environ.get("SSBU_AOT_EARLY"):   # (--early: the plugins' test boot is no game to make room for)
        return False
    if sys.platform != "win32":
        if not HOST_LINUX or (PREP and game_waits(PREP.cache)):   # (a game waiting for this very run: as on Windows, below)
            return False
        return game_holds_lock(cache or (PREP.cache if PREP else os.path.join(ROOT, "dump", "shadercache")))
    if PREP and game_waits(PREP.cache):   # (a game waits for this very run, with its progress on the loading screen)
        return False
    import ctypes
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.OpenMutexW.restype = ctypes.c_void_p
    k.OpenMutexW.argtypes = (ctypes.c_uint32, ctypes.c_int, ctypes.c_wchar_p)
    k.CloseHandle.argtypes = (ctypes.c_void_p,)
    h = k.OpenMutexW(0x00100000, 0, GAME_RUNNING)   # (SYNCHRONIZE)
    if h:
        k.CloseHandle(h)
    return bool(h)


def offer(worker, todo):
    """The queue's next key to the worker; False when the queue is empty or the worker is gone."""
    try:
        key = todo.get_nowait()
    except queue.Empty:
        return False
    try:
        worker.send(key)
    except (OSError, ValueError):   # (gone: feed() reports its pending keys, this one among them)
        worker.pending.append(key)
        return False
    return True


def feed(worker, todo, report, paused=None):
    """(a thread) The worker's share of the queue: whatever is next, once it has answered its last,
    until the queue is empty. report(key, outcome, ms) for each answer; a worker that stops with a
    key pending reports it as "died". While paused() (the game runs) it sends no new key."""
    while True:
        while paused and not worker.pending and not todo.empty() and paused():
            time.sleep(PAUSE_POLL)
        while len(worker.pending) < Worker.IN_FLIGHT and offer(worker, todo):
            pass
        if not worker.pending:
            break
        got = worker.receive()
        if got is None:
            for key in worker.pending:
                report(key.key, "died", 0)
            worker.pending.clear()
            break
        worker.pending.popleft()   # (a worker answers in the order asked)
        reported, outcome, ms = got
        report(reported, outcome, ms)
    worker.close()


def serve(exe, pack, cache, todo, jobs, times, show, every=1.0, popen=None, out=None, save=None, save_every=30.0, paused=None,
          answered=None, still=0.0):
    """The keys compiled by `jobs` workers pulling from one queue, the progress shown through
    `show` ([(done, of)], work=(done, of) in compile time, by weights()) and the compiler's
    failures printed to `out`; compile times recorded in `times`, and given to save(times, last)
    every save_every seconds and once at the end - from a thread of its own, which a Ctrl+C (a
    KeyboardInterrupt lands in the main thread alone, and twice when pressed twice) cannot cut
    short: the last save is waited for before the interrupt goes on. While paused() (game_running)
    no new key is sent, said once on `out` when it pauses and once when it goes on. answered(key,
    outcome): each one's; still: a worker at one key for so many seconds is ended ("died"). Returns
    the outcomes counted."""
    out = out or sys.stdout
    popen = popen or (lambda: subprocess.Popen(tool_command(exe, pack, cache, "--serve"), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                               stderr=subprocess.PIPE, text=True, bufsize=1, **low_priority()))
    q = queue.Queue()
    for k in todo:
        q.put(k)
    weight = weights(todo, times)
    work_of = sum(weight.values())
    totals = collections.Counter()
    lock = threading.Lock()
    done = [0]
    work = [0.0]

    def report(key, outcome, ms):
        with lock:
            totals[outcome] += 1
            done[0] += 1
            work[0] += weight.get(key, 0.0)
            if outcome == "compiled":
                times[key] = ms
            if answered:
                answered(key, outcome)

    procs = [popen() for _ in range(jobs)]   # (all started before any thread: low_priority's preexec_fn)
    stop = threading.Event()

    def saving():   # (joined in the finally below, so that its last save is waited for, Ctrl+C or not)
        main = threading.main_thread()
        last = time.monotonic()
        while not stop.is_set() and main.is_alive():
            # (the time left, not a whole save_every: on Windows a wait may come back a few ms early - the timer's 15.6 ms
            # steps - and the save then waited one more round; a test of three saves in a second failed so, #567's CI)
            stop.wait(min(1.0, max(0.01, save_every - (time.monotonic() - last))))
            if not stop.is_set() and time.monotonic() - last >= save_every:
                with lock:
                    snapshot = dict(times)
                save(snapshot, False)
                last = time.monotonic()
        with lock:
            snapshot = dict(times)
        save(snapshot, True)
    saver = threading.Thread(target=saving) if save else None
    workers = [Worker(p) for p in procs]   # (each is given one key, and its next once that is answered: longest
                                           # first, so the longest compiles go to as many workers as there are)
    feeders = [threading.Thread(target=feed, args=(w, q, report, paused), daemon=True) for w in workers]
    was_paused, paused_at, doing = False, 0.0, ""
    stands = [Still() for _ in workers]
    try:
        if saver:
            saver.start()
        for t in feeders:
            t.start()
        while any(t.is_alive() for t in feeders):
            show([(done[0], len(todo))], work=(work[0], work_of))
            now_paused = bool(paused and not q.empty() and paused())
            if now_paused != was_paused:
                print("paused: the game is running; the compile goes on when it closes" if now_paused
                      else "the game has closed: the compile goes on", file=out, flush=True)
                was_paused = now_paused
                if RUN and now_paused:
                    paused_at, doing = time.time(), RUN.r["what"]
                elif RUN:
                    RUN.say(doing)
            if RUN and was_paused:
                RUN.waiting("Waiting until the game is closed", paused_at)
            for w, s in zip(workers, stands):
                at = tuple(w.pending)
                if still and s.of((at, w.sent)) >= still and at:
                    print(f"stuck for {still:.0f} s, ended: {at[0].line}", file=out, flush=True)
                    w.proc.kill()
            time.sleep(every)
        if was_paused:   # (the workers all finished between two looks: the game had closed)
            print("the game has closed: the compile goes on", file=out, flush=True)
        for w in workers:
            w.proc.wait()
            w.drain.join()
            w.proc.stdout.close()
            w.proc.stderr.close()
        show([(done[0], len(todo))], work=(work[0], work_of), final=True)
    finally:
        stop.set()   # (the saver's last save follows the bar's last line, or an interrupted bar's;
        while saver and saver.is_alive():   # a second Ctrl+C waits for it too, the file is written whole)
            try:
                saver.join()
            except KeyboardInterrupt:
                pass
    errors = [e for w in workers for e in w.errors]
    for e in errors[:20]:
        print(e, file=out)
    if len(errors) > 20:
        print(f"... and {len(errors) - 20} more compiler failures", file=out)
    return totals


# ---- progress: shaderaot's "progress <done> <of>" lines, from every part, as one bar ------------
def parse_progress(line):
    """(done, of) from a "progress <done> <of>" line, else None."""
    p = line.split()
    if len(p) == 3 and p[0] == "progress" and p[1].isdigit() and p[2].isdigit():
        return int(p[1]), int(p[2])
    return None


def progress_text(done, of, rate=None, width=30, work=None):
    """The bar, the share done, and the time left at `rate` shaders a second (None: not known yet, and said so).
    With `work` (done, of) in units of compile time, the share and the time left go by it, at
    `rate` units a second: the queue starts with its longest compiles, so the count says little."""
    wdone, wof = work if work and work[1] else (done, of)
    frac = share(done, of, work)
    text = f"{bar(frac, width)} {frac:4.0%}  {done:,} of {of:,} shaders"
    if rate and 0 < done < of and wdone < wof:
        text += ", " + time_left((wof - wdone) / rate)
    elif 0 < done < of:
        text += ", estimating the time left"
    return text


def share(done, of, work=None):
    """The share done, by work when there is any, else by count."""
    wdone, wof = work if work and work[1] else (done, of)
    return min(1.0, wdone / wof) if wof else 1.0


class Progress:
    """Shows the progress (the parts' combined, or the queue's): one line drawn over itself in a
    console, else a line every percent (for a log, and the launcher's bar), and one at least every
    LOG_EVERY seconds the count has moved: by work, the queue's first percent is its longest
    compiles, which a 4-core PC takes many minutes over (the launcher said "0 of 65,189" meanwhile)."""

    LOG_EVERY = 5.0   # seconds: the longest a log goes without a line while shaders are being done
    ENOUGH = 100
    WINDOW = 120  # seconds of recent pace the time left goes by (the parts' pace picks up after the start);
                   # None for the pace since the start (the queue's, by work: steadier than a window a long compile lands in)

    def __init__(self, out, console=None, window=WINDOW):
        self.out = out
        self.console = out.isatty() if console is None else console
        self.window = window
        self.samples = []   # (time, shaders done), once every part has said how much it has
        self.first = None   # (the shaders and the work that were done as it began)
        self.ready_said = False
        self.shown = -1     # (the last percent a log line was written for)
        self.last = None
        self.last_at = None   # (when the last log line was written, and its count)
        self.last_done = None
        self.width = 0

    def rate(self, now, done):
        """Shaders (or work) a second over the last `window` seconds, once there are 10 seconds of them. (__call__ shows it once ENOUGH
        shaders are done, or a hundredth of the work: a first one after 10 seconds read as hundreds of hours.)"""
        self.samples.append((now, done))
        while self.window is not None and len(self.samples) > 2 and self.samples[1][0] <= now - self.window:
            self.samples.pop(0)
        t0, d0 = self.samples[0]
        return (done - d0) / (now - t0) if now - t0 >= 10 and done > d0 else None

    def __call__(self, state, now=None, final=False, work=None):
        now = time.time() if now is None else now
        if any(of is None for _done, of in state):
            if not self.ready_said:
                self.out.write("getting ready: translating the vertex programs...\n")
                self.out.flush()
                self.ready_said = True
            return
        done, of = sum(d for d, _o in state), sum(o for _d, o in state)
        rate = self.rate(now, work[0] if work else done)
        if self.first is None:
            self.first = done, work[0] if work else 0
        if done - self.first[0] < self.ENOUGH and not (work and work[0] - self.first[1] >= work[1] / 100):
            rate = None
        text = progress_text(done, of, rate, work=work)
        if self.console:
            self.out.write("\r" + text.ljust(self.width) + ("\n" if final else ""))
            self.width = len(text)
            self.out.flush()
        else:
            wdone, wof = work if work and work[1] else (done, of)
            step = int(min(100, 100 * wdone // wof)) if wof else 100   # (100 * done // of: exact for counts)
            moved = self.last_at is not None and done != self.last_done and now - self.last_at >= self.LOG_EVERY
            if step > self.shown or (final and text != self.last) or moved:
                self.out.write(text + "\n")
                self.out.flush()
                self.shown, self.last = step, text
                self.last_at, self.last_done = now, done


def follow(procs, show, every=1.0):
    """Waits for the parts, showing their progress as it comes; returns their last lines ("part ...")."""
    state = [(0, None)] * len(procs)
    lasts = []

    def read(i, p):
        for line in p.stderr:
            got = parse_progress(line)
            if got:
                state[i] = got
            elif line.startswith("part "):
                lasts.append(line.rstrip())
    readers = [threading.Thread(target=read, args=(i, p), daemon=True) for i, p in enumerate(procs)]
    for r in readers:
        r.start()
    while any(r.is_alive() for r in readers):
        show(state)
        time.sleep(every)
    for p in procs:
        p.wait()
    show([(d, o if o is not None else d) for d, o in state], final=True)
    return lasts


def totals_from_parts(lines):
    """The parts' last lines (--parts) added up: the outcomes counted as serve() counts them, or
    None if a line doesn't read as expected."""
    fields = ("keys", "compiled", "existing", "tables", "failed", "untranslated")
    total = collections.Counter()
    for line in lines:
        m = re.search(r": (\d+) keys; (\d+) compiled, (\d+) already cached, (\d+) with jump tables \(left out\), "
                      r"(\d+) fxc failures, (\d+) not translated", line)
        if not m:
            return None
        for k, v in zip(fields, m.groups()):
            total[k] += int(v)
    return total


def summary(totals):
    """One line of what was done, from the outcomes counted (serve(), totals_from_parts())."""
    t = collections.Counter(totals)
    text = (f"{t['keys']:,} shaders: {t['compiled']:,} compiled, {t['existing']:,} already there, "
            f"{t['tables']:,} left out (jump tables), {t['failed']:,} that {'fxc or glslang' if SPIRV else 'fxc'} could not compile, "
            f"{t['untranslated']:,} not translated")
    extra = {k: v for k, v in t.items() if v and k in ("missing", "died")}
    if extra:
        text += " (" + ", ".join(f"{v:,} {'not in the pack' if k == 'missing' else 'lost when a worker stopped'}" for k, v in extra.items()) + ")"
    return text


def marker_text(version, spirv, dxbc=None):
    """complete.txt: the cache's version, "dxbc v<version>" for the D3D11 HLSL revision, and "spirv <names>"
    when the Vulkan renderer's SPIR-V was made too (the launcher asks for Prepare Shaders again when a
    required part is missing or older)."""
    return (f"version {version}\n"
            + (f"dxbc v{dxbc}\n" if dxbc is not None else "")
            + (f"spirv {spirv}\n" if spirv else ""))


def cache_version():
    text = open(os.path.join(ROOT, "runtime", "gpu_shader_cache.h"), encoding="utf-8").read()
    return int(re.search(r"#define SHADER_CACHE_VERSION (\d+)", text).group(1))


DXBC_VERSION = re.compile(r"#define SHADER_CACHE_DXBC_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)")


def dxbc_version(root=ROOT):
    with open(os.path.join(root, "runtime", "gpu_shader_cache.h"), encoding="utf-8") as f:
        text = f.read()
    ver = int(re.search(r"#define SHADER_CACHE_VERSION (\d+)", text).group(1))
    dxbc = DXBC_VERSION.search(text)
    return ver * 100 + int(dxbc.group(1)) if dxbc else ver


SPV_VERSION = re.compile(r"#define SHADER_CACHE_SPV_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)")


EXACT_F16 = re.compile(r"#define SHADER_CACHE_SPV_EXACT_F16 (\d+)")
VERTEX_INPUT = re.compile(r"#define SHADER_CACHE_SPV_VERTEX_INPUT (\d+)")


def spirv_expected(root=ROOT, exact=None, vertices=None):
    """The start of the SPIR-V files' names the built game reads, "g<version>.<library>" (runtime/gpu_shader_cache.h's
    shader_cache_file_spv), or None: no build\\ssbu_glslang.dll (no SPIR-V), or a header or DLL this can't read. The
    library is asked of the DLL as the game asks it (gpu_spirv.c: ssbu_glslang_version, 0 for a DLL without it)."""
    import ctypes
    dll = os.path.join(root, "build", "ssbu_glslang.dll")
    try:
        text = open(os.path.join(root, "runtime", "gpu_shader_cache.h"), encoding="utf-8").read()
        lib = ctypes.CDLL(dll) if os.name == "nt" and os.path.exists(dll) else None
    except OSError:
        return None
    spv, version = SPV_VERSION.search(text), re.search(r"#define SHADER_CACHE_VERSION (\d+)", text)
    if not lib or not spv or not version:
        return None
    try:
        ask = lib.ssbu_glslang_version
        ask.restype = ctypes.c_uint
        library = ask()
    except AttributeError:
        library = 0
    # (which translation: this run's, make_for, unless said)
    exact = C.by_hand("SSBU_EXACT_F16") if exact is None else exact
    vertices = C.by_hand("SSBU_VK_VERTEX_INPUT") if vertices is None else vertices
    extra = sum(int(m.group(1)) for on, m in ((exact, EXACT_F16.search(text)), (vertices, VERTEX_INPUT.search(text))) if on and m)
    return f"g{int(version.group(1)) * 100 + int(spv.group(1)) + extra}.{library:08x}"


def forget_stale_marker(root=ROOT, expected=None, log=print):
    """complete.txt says the SPIR-V was made, under other names than the built game reads (SHADER_CACHE_SPV_VERSION or
    glslang changed since): it is removed, so the launcher offers Prepare Shaders again, which makes only the files
    missing. The launcher only looks for a "spirv" line (LauncherForm.cs ShadersDone): after #330's g1001 -> g1002
    every prepared cache still counted, and every shader was made in play. install_opensmash.ps1 runs this after
    each build, and when no build was needed. True when it was removed. One that is current: what is left there and not read goes (drop_left_files)."""
    marker = os.path.join(root, "dump", "shadercache", "complete.txt")
    try:
        with open(marker, encoding="utf-8") as f:
            have = re.search(r"^spirv (\S+)$", f.read(), re.M)
    except OSError:
        return False
    current = {expected} if expected else {spirv_expected(root, exact=e, vertices=v) for e in (False, True) for v in (False, True)}
    expected = expected or spirv_expected(root)
    if not have or not expected or have.group(1) in current:   # (either translation's names: an AMD card's are its own)
        if have and expected:
            drop_left_files(root, log)
        return False
    os.remove(marker)
    log(f"shaders: the prepared Vulkan shaders are {have.group(1)}, the game reads {expected}: "
        "OpenSmash offers Prepare Shaders again (only the missing files are made)")
    return True


def build_ended():
    """Linux, a first install: what the build left to be done beside this preparation has ended, and is said here (tools/linux/after_link.py)."""
    if not HOST_LINUX or not os.path.exists(os.path.join(ROOT, "build-linux", "after_link.log")) or {"--early", "--state", "--by-game"} & set(sys.argv[1:]):
        return
    sys.path.insert(0, os.path.join(ROOT, "tools", "linux"))
    import after_link
    after_link.finish(ROOT, lambda line: print(line, flush=True))


class Said:
    """Linux: what this run prints goes to the launcher that began it. One that is ended by force leaves this run at work and nobody
    who reads: the first line then ended the thread that counts the pipelines, and the launcher opened next showed the same percent
    until the run was given up as stuck. From there on the lines go nowhere; the count goes on in prepared.json."""

    def __init__(self, out):
        self.out = out

    def __getattr__(self, name):
        return getattr(self.out, name)

    def nobody(self):
        nowhere = os.open(os.devnull, os.O_WRONLY)
        os.dup2(nowhere, self.out.fileno())
        os.close(nowhere)

    def write(self, text):
        try:
            return self.out.write(text)
        except BrokenPipeError:
            self.nobody()
            return len(text)

    def flush(self):
        try:
            self.out.flush()
        except BrokenPipeError:
            self.nobody()


if __name__ == "__main__":
    if HOST_LINUX:
        sys.stdout, sys.stderr = Said(sys.stdout), Said(sys.stderr)
    try:
        code = main()
    finally:   # (stopped or failed: that work goes on, and is waited for)
        build_ended()
    sys.exit(code)
