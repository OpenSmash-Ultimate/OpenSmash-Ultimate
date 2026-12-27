#!/usr/bin/env python3
"""The Linux build's objects kept compressed between two builds ("Save disk space").

Usage: objstore.py pack|unpack [<tree>]

Only a link reads them, at an update or when a plugin comes or goes: 1.3 GB in build/<module>/*_occ.o and build-linux/**/*.o, about a
fifth of that compressed. Windows and macOS store them compressed themselves (tools/compact.py); most Linux file systems cannot, so
each lies beside its name as <object>.zst after a link that worked (build_linux.py), and is there again, with its date, before
the next build looks at any (build_game.py build_linux_program, build_linux.py). Written aside, flushed and put in place before the
other one goes (unpacking: all of them aside, one flush, then their names, then the packed ones go), so that one of the two is whole on the disk at any moment; where both are, the plain one counts. One that cannot be read back is
removed: the build makes that object again. SSBU_STORE_OBJECTS=0: not packed (what is packed is still unpacked)."""
import os
import sys
import time
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
MIN_SIZE = 4096   # (a smaller file saves nothing)
END = ".zst"


def codec():
    """(compress, decompress) of bytes: the zstandard package (tools/arc.py needs it too), or Python 3.14's own."""
    try:
        import zstandard
        return (lambda data: zstandard.ZstdCompressor(level=1).compress(data),
                lambda data: zstandard.ZstdDecompressor().decompress(data))
    except ImportError:
        from compression import zstd
        return (lambda data: zstd.compress(data, level=1)), zstd.decompress


def files(tree, end):
    """The objects (end ".o") or packed ones (".o.zst") of a tree's build folders."""
    for top, mine in ((os.path.join(tree, "build"), "_occ" + end), (os.path.join(tree, "build-linux"), end)):
        for at, _folders, names in os.walk(top):
            for n in names:
                if n.endswith(mine):
                    yield os.path.join(at, n)


def write(path, data, stat, whole):
    """These bytes with `stat`'s dates: as `path`, on the disk before it gets that name (whole), or left as <path>.new. Else nothing."""
    new = path + ".new"
    try:
        with open(new, "wb") as f:
            f.write(data)
            if whole:
                f.flush()
                os.fsync(f.fileno())
        os.utime(new, ns=(stat.st_atime_ns, stat.st_mtime_ns))
        if whole:
            os.replace(new, path)
    except OSError:
        if os.path.exists(new):
            os.remove(new)
        raise


def each(work, paths):
    """work(path) of each, several at a time: the sum of what they return; the first problem is raised once all are through."""
    with ThreadPoolExecutor(max(1, min(8, os.cpu_count() or 1))) as pool:
        return sum(f.result() for f in [pool.submit(work, p) for p in paths])


def sync():
    """What was written and renamed so far on the disk itself (Linux; once for all: a flush of each took far longer)."""
    if hasattr(os, "sync"):
        os.sync()


def drop_half_written(tree):
    """What a run killed while it packed or unpacked left aside: the object is whole under one of its two names."""
    for left in [*files(tree, ".o.new"), *files(tree, ".o" + END + ".new")]:
        os.remove(left)


def pack(tree=ROOT, log=print):
    """Every object packed: the bytes given back. Never a reason to fail the build that made them."""
    try:
        compress = codec()[0]

        def one(path):
            st = os.stat(path)
            if st.st_size < MIN_SIZE:
                return 0
            with open(path, "rb") as f:
                data = compress(f.read())
            write(path + END, data, st, True)
            os.remove(path)
            return st.st_size - len(data)
        t0, some = time.time(), sorted(files(tree, ".o"))
        freed = each(one, some)
        if freed:
            log(f"{len(some):,} objects stored compressed until the next build: {freed / 2**20:,.0f} MB given back ({time.time() - t0:.0f} s)")
        return freed
    except Exception as e:
        log(f"(the objects stay as they are: {e})")
        return 0


def packed_beside(tree, log, redo=False):
    """The packing begun beside the shaders (after_link.py) waited for: two at once would take the files from each other."""
    if HERE not in sys.path:
        sys.path.insert(0, HERE)
    import after_link
    after_link.finish(tree, log, redo)   # (redo: not before a build, which takes both kinds and records its files again)


def unpack(tree=ROOT, log=print):
    """Every packed object there again: how many. A full disk is raised (nothing is lost); a packed one that cannot be read goes."""
    packed_beside(tree, log)
    drop_half_written(tree)
    some = sorted(files(tree, ".o" + END))
    if not some:
        return 0
    decompress = codec()[1]

    def aside(path):
        plain, st = path[:-len(END)], os.stat(path)
        if not os.path.exists(plain):
            with open(path, "rb") as f:
                data = f.read()
            try:
                data = decompress(data)
            except Exception as e:   # (cut short by a power cut, say: the build makes the object again)
                log(f"({os.path.basename(plain)} cannot be read back, it is made again: {e})")
                data = None
            if data is not None:
                write(plain, data, st, False)
        return 1
    t0 = time.time()
    try:
        n = each(aside, some)
    except OSError:   # (their room given back)
        for left in list(files(tree, ".o.new")):
            os.remove(left)
        raise
    sync()   # (no name before its bytes are on the disk: an empty object under a key that fits would stay for good)
    for new in list(files(tree, ".o.new")):
        os.replace(new, new[:-len(".new")])
    sync()   # (nor may the packed ones go before those names are)
    for path in some:
        os.remove(path)
    log(f"{n:,} objects unpacked for the build ({time.time() - t0:.0f} s)")
    return n


def tidy(tree=ROOT, log=print, wait=True):
    """A build with nothing to do (build_game.py): what one killed on the way left goes, and packing that was cut short is finished;
    where neither is, only the folders are read. Never a reason to fail."""
    try:
        if wait:
            packed_beside(tree, log, True)
        drop_half_written(tree)
        return after_link(tree, log)
    except Exception as e:
        log(f"(the objects stay as they are: {e})")
        return 0


def after_link(tree, log=print):
    """build_linux.py, once the program is linked."""
    if os.environ.get("SSBU_STORE_OBJECTS", "").strip() == "0":
        return 0
    if os.path.dirname(HERE) not in sys.path:
        sys.path.insert(0, os.path.dirname(HERE))
    import save_disk
    return pack(tree, log) if save_disk.saving(tree, write=False) else 0


if __name__ == "__main__":
    what, tree = (sys.argv + ["", ""])[1], os.path.abspath((sys.argv + ["", "", ""])[2] or ROOT)
    if what not in ("pack", "unpack"):
        sys.exit(__doc__)
    {"pack": pack, "unpack": unpack}[what](tree)
