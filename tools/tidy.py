"""The disk a build no longer needs given back while it runs, not after it ("Save disk space"; Windows).

tools/trim.py and tools/compact.py do this once a build has worked. Until then all of it lay on the disk at once: at the
link of a first install 1.2 GB of objects as they came out of the compilers, 0.2 GB of C and 0.3 GB of module images that
nothing reads any more, 8.0 GB in all with the rest of the install (22/12/2026). recomp.py build_all now hands each piece
over as soon as it is done with:

  - an object once it is compiled and recorded: stored compressed by Windows (to about 0.3 of its size);
  - a module's C once every object of the module is recorded: removed, as trim.py c does (the same function: the record
    keeps each source's digest, so nothing is compiled again for it);
  - the images the C generator's workers read, once the last module's C is written (compile_and_link);
  - when clang gets all of the game (our own compiler does not run on that PC: 5.7 GB of C): each module's C stored
    compressed as soon as it is written.

A thread of its own does it, in compact.exe processes below normal priority. A file being stored can be opened and read by
the others all the while (measured: 316 of 316 opens), so nobody waits for it but finish(), before the link.
finish() waits PATIENCE seconds when the disk has room (ROOMY_GB); then the files in hand are finished, nothing new is begun
and the link starts. What is left is stored once the game can be played and the shaders are made (tools/compact.py LATER):
one player's disk took 274 s for this before the link (23/12/2026), 1.7 to 9.5 s on others. With less room it waits to the end.
What it does not get to, the run after the build does (tools/build_game.py), as before. It never fails a build: a problem
is said once and it does no more. SSBU_TIDY=0: all of it after the build, as before 0.6.4.

macOS: the C is written whole first (recomp.py all --generate-only), then compiled by tools/mac/build_mac.py. Each has a
Tidy of its own: the first stores each module's C compressed as it is written and removes the images, the second stores the
objects compressed as they are recorded (APFS: tools/compact.py). Nothing does it after the build there."""
import os
import queue
import sys
import threading
import time

import bigdir
import disk_room

STORE_AT = 128 << 20   # (objects handed over one at a time are stored in batches of this many bytes: a compact.exe for each
                       # of 500 small ones would cost more than the storing)


SLICE = 16 << 20       # (what one go at the storing takes: how long "the files in hand" can last)
PATIENCE = 10.0        # (seconds finish() waits on a disk with room)
# Plain objects take 0.9 GB more than stored ones, the library and the compiler left plain another 0.9; from its start on a build
# with nothing stored takes 4 GB (disk_room.OURS_PLAIN), and a whole install 6.4 at its peak (measured 23/12/2026). 10 leaves 6.
ROOMY_GB = 10.0


def names_in(value):
    return {w.strip().lower() for w in (value or "").replace(",", " ").split()}


def from_env(tree, log=print):
    """The build's Tidy for what SSBU_TRIM and tools/compact.py's setting name; one that does nothing on Linux, with
    SSBU_TIDY=0, without a tree or when neither names anything (Save disk space off)."""
    trims, stores = set(), set()
    if tree and sys.platform in ("win32", "darwin") and os.environ.get("SSBU_TIDY", "").strip() != "0":
        trims = names_in(os.environ.get("SSBU_TRIM"))
        if "all" in trims:
            trims |= {"c", "img"}
        try:
            import compact
            stores = compact.setting(tree)
        except Exception as e:   # (an update cut short that left it out)
            log(f"  (nothing stored compressed while it builds: {e})")
    return Tidy(tree, "c" in trims, "img" in trims, "obj" in stores, log)


class Tidy:
    def __init__(self, tree, c=False, images=False, objects=False, log=print):
        self.tree, self.c, self.images, self.objects, self.log = tree, c, images, objects, log
        self.work, self.thread, self.problem = queue.Queue(), None, None
        self.lock, self.pending, self.pending_bytes = threading.Lock(), [], 0
        self.stop, self.left = threading.Event(), False
        self.stored, self.before, self.after, self.freed, self.removed = 0, 0, 0, 0, 0

    # ---- what the build hands over (from any thread; returns at once)
    def written(self, folder):
        """A module's C is written, and clang is to compile all of it."""
        if self.c or self.objects:
            self._do(self._store_c, folder)

    def compiled(self, obj):
        """An object is compiled and recorded."""
        if not self.objects:
            return
        try:
            size = os.path.getsize(obj)
        except OSError:
            return
        with self.lock:
            self.pending.append(obj)
            self.pending_bytes += size
            if self.pending_bytes < STORE_AT:
                return
            files, self.pending, self.pending_bytes = self.pending, [], 0
        self._do(self._store, files)

    def finished(self, folder):
        """Every object of a module is compiled and recorded, and its stamp is written."""
        if self.c or self.objects:
            self._do(self._folder, folder)

    def all_written(self):
        """The last module's C is written: the images its workers read go (boot_module makes main's again)."""
        if self.images and not self.problem:
            try:
                import trim
                self.freed += trim.trim_img(self.tree)[0]
            except OSError as e:
                self._failed(e)

    # ---- waiting for it
    def wait(self):
        """Until everything handed over so far is done."""
        if self.thread:
            self.work.join()

    def finish(self):
        """The rest, then the thread's end - on a disk with room at most PATIENCE seconds of it; what it came to is said."""
        with self.lock:
            files, self.pending, self.pending_bytes = self.pending, [], 0
        if files:
            self._do(self._store, files)
        if self.thread:
            t0 = time.time()
            self.work.put(None)
            free = disk_room.free_gb(self.tree) if self.objects else None
            self.thread.join(PATIENCE if free is not None and free >= ROOMY_GB else None)
            if self.thread.is_alive():
                self.stop.set()
                self.thread.join()   # (the files in hand: nothing is stored beside the link)
            self.thread = None
            if self.left:
                import compact
                compact.leave_for_later(self.tree)
            if self.stored or self.removed or self.freed:
                self.log(f"disk given back while building: {self.stored:,} files stored in {self.after / 2**30:.2f} GB instead of "
                         f"{self.before / 2**30:.2f}, {self.freed / 2**30:.2f} GB of C and images removed (waited {time.time() - t0:.1f} s"
                         + ("; this disk is slow, the rest is stored when the game can be played)" if self.left else ")"))

    # ---- the thread
    def _do(self, what, arg):
        if self.problem:
            return
        with self.lock:
            if self.thread is None:
                self.thread = threading.Thread(target=self._run, daemon=True)
                self.thread.start()
        self.work.put((what, arg))

    def _run(self):
        while True:
            item = self.work.get()
            try:
                if item is None:
                    return
                if self.stop.is_set():
                    self.left = True   # (its C, if any, is removed after the build)
                elif not self.problem:
                    item[0](item[1])
            except Exception as e:
                self._failed(e)
            finally:
                self.work.task_done()

    def _failed(self, e):
        if not self.problem:
            self.problem = str(e) or type(e).__name__
            self.log(f"  (the disk is given back after the build instead: {self.problem})")

    def _store(self, files):
        import compact
        files = [p for p in files if os.path.getsize(p) >= compact.MIN_SIZE and not compact.stored(p)]
        if not files:
            return
        algo = os.environ.get("SSBU_COMPACT_ALGO", "").strip().lower() or compact.DEFAULT_ALGO
        while files:
            if self.stop.is_set():
                self.left = True
                return
            n, size = 0, 0
            while n < len(files) and (not n or size < SLICE):
                size += os.path.getsize(files[n])
                n += 1
            now, files = files[:n], files[n:]
            before = compact.sizes(now)[1]
            compact.compress(now, algo)
            self.stored, self.before, self.after = self.stored + n, self.before + before, self.after + compact.sizes(now)[1]

    def _in(self, folder, ending):
        return [os.path.join(folder, n) for n in bigdir.listdir(folder) if n.endswith(ending)]

    def _store_c(self, folder):
        self._store(self._in(folder, ".c"))

    def _folder(self, folder):
        if self.c and self._in(folder, ".c"):
            import trim
            freed, count, _why = trim.trim_c(folder)   # (one it leaves whole keeps its C: trim.py says why after the build)
            self.freed, self.removed = self.freed + freed, self.removed + count
        if self.objects:
            self._store(self._in(folder, ".obj"))
