#!/usr/bin/env python3
"""macOS: the texts of the shaders the game is known to draw with, made before its first start.

  python3 tools/mac/shader_ahead.py [--tree <folder with dump/>] [--cache <folder>] [--keep-pack]

The programs are looked for in the player's own data.arc and executables (tools/shader_aot.py), translated to Metal's
language by tools/shaderaot.c, which is the renderer's translator, and written into one file of the shader cache,
"ahead_m<version>.pack" (each text compressed: some 660 MB of them). Which programs: those of the pipelines that
media/vulkan_pipelines.warm and metal_pipelines.more list, by their hashes - no game data is in them. The game (runtime/macos/gpu_metal_warm.h) has Metal
make those pipelines before it draws with them: the menus' first, then the chosen fighters' and stage's. Without this file it
makes each program at its first draw, and leaves that draw out until it is ready.
"""
import argparse
import atexit
import contextlib
import errno
import fcntl
import lzma
import os
import queue
import shutil
import struct
import subprocess
import sys
import threading
import time
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path[:0] = [os.path.join(ROOT, "tools", "mac"), os.path.join(ROOT, "tools")]
import arc as A           # noqa: E402
import disk_room as D     # noqa: E402
import shader_aot as S    # noqa: E402

STAGES = ("vs", "ps", "cs")
LIST = os.path.join(ROOT, "media", "vulkan_pipelines.warm")
MORE = os.path.join(ROOT, "media", "metal_pipelines.more")


def listed():
    """The listed pipelines' programs, each once: [(line for shaderaot --serve, None for a compute program, cache file's part, key as the renderer has it)]."""
    with open(LIST, "rb") as f:
        data = f.read()
    size, key_size = struct.unpack_from("<2I", data, 8)
    if data[:7] != b"OSVKWRM" or (size, key_size) != (440, 384):
        raise SystemExit("media/vulkan_pipelines.warm: another form than gpu_vk.c's WarmRecord as this tool knows it")
    out, seen, keys = [], set(), []
    for at in range(32, len(data) - size + 1, size):
        keys += (data[at + 8:at + 32], data[at + 32:at + 56])
    if os.path.exists(MORE):                            # (runtime/macos/gpu_metal_warm.h, OwnHead and WarmRec)
        with open(MORE, "rb") as f:
            data = f.read()
        size = struct.unpack_from("<I", data, 8)[0]
        for at in range(16, len(data) - size + 1, size):
            keys += (data[at + 8:at + 32], data[at + 32:at + 56])
    for key in keys:
        h, tables, outputs, stage = struct.unpack("<2Q2I", key)
        if key in seen or stage > 2 or (tables and stage):   # (no pixel program; jump tables: a vertex program's, made for the ones listed)
            continue
        seen.add(key)
        out.append((None if stage == 2 else f"vs {h:016x}" if stage == 0 else f"ps {h:016x} {outputs:08x}", f"{STAGES[stage]}_{h:016x}_{outputs:08x}_{tables:016x}", key))
    return out


SOURCES = [os.path.join(ROOT, "tools", "shaderaot.c"), os.path.join(ROOT, "runtime", "gpu_shader.c")]
HEADERS = [os.path.join(ROOT, "runtime", n) for n in ("host.h", "gpu_shader.h", "gpu_shader_cache.h")]


def newer(path, inputs):
    return os.path.exists(path) and os.path.getmtime(path) > max(map(os.path.getmtime, inputs))


def build(exe):
    """shaderaot for this Mac (the renderer's translator and nothing of Metal)."""
    sources = SOURCES
    if newer(exe, SOURCES + HEADERS):
        return
    import build_mac as B
    os.makedirs(os.path.dirname(exe), exist_ok=True)
    inc = [a for i in ("runtime", os.path.join("runtime", "macos", "include"), os.path.join("runtime", "linux", "include")) for a in ("-I", os.path.join(ROOT, i))]
    r = subprocess.run([B.CLANG, *B.TARGET, "-O2", "-w", *inc, *sources, "-o", exe], capture_output=True, text=True)
    if r.returncode:
        raise SystemExit("cannot build shaderaot:\n" + r.stderr[-3000:])


LOST_MOST = 8   # (programs that stop the translator each time: with more, the fault is not theirs)


def make(exe, pack, cache, keys, jobs):
    """Every key through `jobs` processes: {outcome: how many}."""
    left, count, lock = queue.Queue(), {}, threading.Lock()
    tables = ",".join(sorted({"%016x:%016x" % struct.unpack_from("<2Q", key) for _, _, key in keys if any(key[8:16])}))   # (S.listed_tables)
    env = dict(os.environ, SSBU_SHADER_TABLES=tables)
    for line, _, _ in keys:
        if line:
            left.put(line)

    twice, lost = set(), []

    def some():
        """Keys through one process, to the last (False) or until it ends by itself (True: another goes on)."""
        p = subprocess.Popen([exe, pack, cache, "--serve"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, env=env)
        try:
            while len(lost) <= LOST_MOST:
                try:
                    line = left.get_nowait()
                except queue.Empty:
                    return False
                try:
                    p.stdin.write(line + "\n")
                    p.stdin.flush()
                    words = p.stdout.readline().split()
                except OSError:                         # (it has ended)
                    words = []
                with lock:
                    if len(words) > 3:
                        count[words[-2]] = count.get(words[-2], 0) + 1
                    elif line in twice:                 # (this program stops any translator: the game's first draw says)
                        lost.append(line)
                    else:
                        twice.add(line)
                        left.put(line)
                if len(words) <= 3:
                    return True
            return False
        finally:
            with contextlib.suppress(OSError):
                p.stdin.close()
            p.stdout.close()
            p.wait()

    def worker():
        while some():
            pass
    threads = [threading.Thread(target=worker) for _ in range(jobs)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    if lost:
        count["stopped" if len(lost) > LOST_MOST else "untranslated"] = count.get("untranslated", 0) + len(lost)
    if not left.empty():
        count["stopped"] = count.get("stopped", 0) + left.qsize()
    return count


def all_there(count, compute, folder):
    """Ends the step when a text could not be written, or a translator was stopped: a pack without them would be taken for
    a whole one by --if-needed from then on. ("missing": not in this game's files; "untranslated": the game's first draw says.)"""
    lost = count.get("unwritten", 0) + count.get("failed", 0) + count.get("stopped", 0)
    if not lost and not compute.returncode and "could not be written" not in compute.stderr:
        return
    free = D.free_gb(folder)
    if "No space left" in compute.stderr or free is not None and free < 0.5:
        raise OSError(errno.ENOSPC, os.strerror(errno.ENOSPC))
    raise SystemExit(f"{lost} shaders could not be translated (the translator was stopped, or its files could not be written)"
                     + (": " + compute.stderr.strip()[-300:] if compute.stderr.strip() else ""))


def write_texts(folder, names, path, jobs, game=0):
    """The pack: a count, game (game_mark), {key, place, size, text's size} for each, the texts (xz). Written whole or not at all."""
    sizes, left, lock, wrong = [None] * len(names), iter(range(len(names))), threading.Lock(), []
    atexit.register(leave_nothing, folder, path + ".tmp")
    with open(path + ".tmp", "wb") as f:
        f.write(b"\0" * (16 + 40 * len(names)))

        def worker():
            for i in iter(lambda: next(left, None), None):
                with open(os.path.join(folder, names[i][0]), "rb") as g:
                    text = g.read()
                small = lzma.compress(text, preset=0, check=lzma.CHECK_NONE)
                with lock:
                    sizes[i] = (f.tell(), len(small), len(text))
                    try:
                        f.write(small)
                    except OSError as e:
                        wrong.append(e)
                        return
        threads = [threading.Thread(target=worker) for _ in range(jobs)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        if wrong:
            raise wrong[0]
        f.seek(0)
        f.write(b"OSMSLPK1" + struct.pack("<2I", len(names), game) + b"".join(names[i][1] + struct.pack("<Q2I", *sizes[i]) for i in range(len(names))))
    os.replace(path + ".tmp", path)


def game_mark(cfg):
    """romfs.cfg's words, and how big the files are that it names, as a number: what the game's data is read from."""
    with open(cfg, encoding="utf-8", errors="surrogateescape") as f:
        lines = f.read().splitlines()
    return zlib.crc32(repr([(x, os.path.getsize(x) if os.path.isfile(x) else 0) for x in lines]).encode("utf-8", "surrogateescape"))


def up_to_date(made, cfg):
    """Whether the one pack there is still the game's, the lists' and the translator's. romfs.cfg by its mark, not its date: the
    mods' step writes it again at every start, mostly with the same words, and it may change while a pack is being made."""
    if len(made) != 1 or not newer(made[0], SOURCES + HEADERS + [LIST, *([MORE] if os.path.exists(MORE) else [])]):
        return False
    with open(made[0], "rb") as f:
        head = f.read(16)
    return len(head) == 16 and struct.unpack_from("<I", head, 12)[0] == game_mark(cfg)


def packs(cache, ending=".pack"):
    return [os.path.join(cache, n) for n in (os.listdir(cache) if os.path.isdir(cache) else []) if n.startswith("ahead_m") and n.endswith(ending)]


HELD = []


def alone(work):
    """The step's lock, held past the clean-up at the program's end: another one's files are not taken away (two setups at once: the
    second waits)."""
    HELD.append(open(os.path.join(work, "shader_ahead.lock"), "w"))
    with contextlib.suppress(OSError):                  # (a disk without locks)
        fcntl.flock(HELD[-1], fcntl.LOCK_EX)


def leave_nothing(folder, *files):
    """(as a run ends that failed too: on a full disk 1.2 GB more would stay taken)"""
    shutil.rmtree(folder, ignore_errors=True)
    for path in files:
        with contextlib.suppress(OSError):
            os.remove(path)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--tree", default=ROOT)
    ap.add_argument("--cache")
    ap.add_argument("--jobs", type=int, default=max(1, (os.cpu_count() or 2) // 2))
    ap.add_argument("--keep-pack", action="store_true")
    ap.add_argument("--if-needed", action="store_true", help="nothing to do when the file is newer than the game's files, the list and the translator")
    a = ap.parse_args()
    cache = a.cache or os.path.join(a.tree, "dump", "shadercache")
    work = os.path.join(a.tree, "dump", "aot")
    pack, exe = os.path.join(work, "programs.pack"), os.path.join(ROOT, "build-mac", "shaderaot")
    cfg = os.path.join(a.tree, "dump", "modules", "romfs.cfg")
    texts = os.path.join(work, "texts.noindex")
    own = [texts, pack, S.compute_pack(pack), pack + ".tmp", S.compute_pack(pack) + ".tmp", *packs(cache, ".pack.tmp")]
    if a.if_needed and up_to_date(packs(cache), cfg) and not any(map(os.path.exists, own)):
        return 0
    os.makedirs(work, exist_ok=True)
    os.makedirs(cache, exist_ok=True)
    alone(work)
    if not a.keep_pack:
        atexit.register(leave_nothing, *own)            # (also what a run that was killed has left)
    made, mark = packs(cache), game_mark(cfg)
    if a.if_needed and up_to_date(made, cfg):           # (made by the one waited for)
        return 0
    t0 = time.time()
    build(exe)
    if not newer(pack, [cfg]) or not newer(S.compute_pack(pack), [cfg]):   # (there: a run was stopped; each is written whole or not at all)
        compute = {}
        programs, unread = S.find_programs(A.Arc(cfg), [], modules=S.module_images(a.tree), cfg=cfg, compute=compute)
        # (a run killed at any point here leaves no pair that the next one takes for whole: the second pack is there last)
        with contextlib.suppress(FileNotFoundError):
            os.remove(S.compute_pack(pack))
        S.write_pack(programs, pack)
        if unread:                                      # (what can be made is made, and the next setup looks again)
            mark = 0
            os.utime(pack, (0, 0))
        S.write_compute_pack(compute, S.compute_pack(pack) + ".tmp")
        os.replace(S.compute_pack(pack) + ".tmp", S.compute_pack(pack))
        print(f"{len(programs)} programs in the game's files, {unread} files could not be read, {time.time() - t0:.1f} s", flush=True)
    keys = listed()
    t1 = time.time()
    shutil.rmtree(texts, ignore_errors=True)
    os.makedirs(texts)
    count = make(exe, pack, texts, keys, a.jobs)
    r = subprocess.run([exe, S.compute_pack(pack), texts, "--compute"], capture_output=True, text=True)
    print(r.stdout.strip() or r.stderr.strip()[-500:], flush=True)
    all_there(count, r, texts)
    t2 = time.time()
    files = {n.split("_", 1)[1][:-6]: n for n in os.listdir(texts) if n.startswith("m") and n.endswith(".metal")}
    names = [(files[part], key) for _, part, key in keys if part in files]
    version = names[0][0].split("_")[0] if names else ""
    if names:
        path = os.path.join(cache, f"ahead_{version}.pack")
        write_texts(texts, names, path, a.jobs, mark)
        for old in made:                   # (an earlier translator's)
            if old != path:
                os.remove(old)
    shutil.rmtree(texts)
    size = os.path.getsize(os.path.join(cache, f"ahead_{version}.pack")) / 1e6 if names else 0
    print(f"{len(names)} of the {len(keys)} listed shaders: translated in {t2 - t1:.1f} s, packed in {time.time() - t2:.1f} s, {size:.0f} MB ("
          + ", ".join(f"{v} {k}" for k, v in sorted(count.items())) + ")", flush=True)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except OSError as e:
        if e.errno != errno.ENOSPC:
            raise
        sys.exit("The disk is full: preparing the shaders takes 1.5 GB for a moment. Free some space, then run Install OpenSmash.command again.")
