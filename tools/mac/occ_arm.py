"""Our own code compiler for macOS on Apple silicon (tools/mac/occ_arm.c), driven from the lifter's analysis.

The C file is compiled once by the build's clang into a library (build/occ/occ_arm_<digest>.dylib) and does everything an
instruction at a time; here is what the lifter knows and it does not: where a call's exception lands (the module's unwind
data), where each `br` of a jump table goes (Lifter.analyze_tables), and which words of the FP / SIMD space the lifter does
not know (it traps there, and so does the code made here). tools/occ_opt.py is Windows' counterpart.

tools/mac/gen_mac.py joins it to the build."""
import array
import ctypes
import hashlib
import os
import platform
import struct
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.path.dirname(HERE)
sys.path[:0] = [p for p in (HERE, TOOLS) if p not in sys.path]
import marks  # noqa: E402
from a64 import Unsupported  # noqa: E402

SOURCES = ("occ_arm.c", "occ_macho.h", "occ_arm.py", "gen_mac.py")
E_ENTRY, E_HOOKABLE, E_EXACT, E_SETJMP, E_EXACT_CALLER, E_CAREFUL, E_DEFINED = 1, 2, 4, 8, 16, 32, 64
LEFT = {1: "calls setjmp", 2: "calls a hookable function", 3: "flags over a call", 4: "a form it does not do",
        5: "a branch out of the module"}   # (occ_arm.c LEFT_*)
u8, u32, u64, ptr = ctypes.c_uint8, ctypes.c_uint32, ctypes.c_uint64, ctypes.c_void_p


class In(ctypes.Structure):
    _fields_ = [("img", ptr), ("img_len", u64), ("base", u64), ("fn", ptr), ("nfn", u64), ("entry", ptr), ("pad", ptr),
                ("npad", u64), ("tab", ptr), ("ntab", u64), ("targets", ptr), ("bad", ptr), ("nbad", u64),
                ("path", ctypes.c_char_p), ("prefix", ctypes.c_char_p), ("result", ptr), ("stats", u64 * 8),
                ("missing", ptr), ("cmissing", u64), ("nmissing", u64), ("fault", u64), ("way", ptr), ("cway", u64), ("nway", u64), ("stops", u64), ("xfer", u64), ("marks", u64)]


STATS = ("insns", "host", "functions", "slots", "frames", "context", "traps", "again")


def supported():
    return sys.platform == "darwin" and platform.machine() == "arm64"


def digest(names=SOURCES):
    h = hashlib.sha256()
    for n in names:
        with open(os.path.join(HERE, n), "rb") as f:
            h.update(f.read().replace(b"\r\n", b"\n") + b"\0")
    return h.hexdigest()[:16]


_dll = {}


def dll(folder=None, test=False):
    """The compiler, built in `folder` (default build/occ) unless this source's is there. test: the tests' own, which
    plants a mistake when asked to and gives each block a way in (OCC_TEST)."""
    folder = folder or os.path.join(os.path.dirname(TOOLS), "build", "occ")
    path = os.path.join(folder, f"occ_arm{'_test' * test}_{digest(SOURCES[:2])}.dylib")
    if path not in _dll:
        if not os.path.exists(path):
            import toolchain as tc
            os.makedirs(folder, exist_ok=True)
            tmp = f"{path}.{os.getpid()}"
            r = subprocess.run([tc.CLANG, "-target", "arm64-apple-macos14", "-isysroot", tc.SDK, "-O2", "-w", "-shared",
                                *(["-DOCC_TEST"] if test else []), "-o", tmp, os.path.join(HERE, "occ_arm.c")],
                               capture_output=True, text=True, errors="replace")
            if r.returncode:
                raise RuntimeError(f"tools/mac/occ_arm.c did not compile:\n{r.stdout}{r.stderr}")
            os.replace(tmp, path)
        d = ctypes.CDLL(path)
        d.occ_words.restype = d.occ_compile.restype = u64
        d.occ_words.argtypes = [ctypes.POINTER(In), ptr, u64]
        d.occ_compile.argtypes = [ctypes.POINTER(In)]
        d.occ_tail_calls.restype, d.occ_tail_calls.argtypes = u64, [ctypes.c_char_p, ptr, u64, ptr, u64, ptr, u64]
        _dll[path] = d
    return _dll[path]


def tail_calls(image, funcs, entries):
    """tools/lift.py's tail_calls, by the C file: main's two million jumps took Python two seconds, which the whole build
    waited for. None where it does not serve (a function that is not all in the image)."""
    if any(a < 0 or size < 0 or a + size > len(image) for a, size in funcs):
        return None
    fn, ent = array.array("q", [x for f in funcs for x in f]), array.array("q", sorted(entries))
    count, room = dll().occ_tail_calls, len(funcs) + 1024
    while True:
        out = (ctypes.c_int64 * (2 * room))()
        n = count(bytes(image), fn.buffer_info()[0], len(funcs), ent.buffer_info()[0], len(ent), out, room)
        if n <= room:
            break
        room = n
    calls, flat = {}, out[:2 * n]
    for a, t in zip(flat[::2], flat[1::2]):
        calls.setdefault(a, set()).add(t)
    return calls


class _View(ctypes.Structure):   # (Python's Py_buffer)
    _fields_ = [("buf", ptr), ("obj", ptr), ("len", ctypes.c_ssize_t), ("itemsize", ctypes.c_ssize_t), ("readonly", ctypes.c_int),
                ("ndim", ctypes.c_int), ("format", ptr), ("shape", ptr), ("strides", ptr), ("suboffsets", ptr), ("internal", ptr)]


class _Bytes:
    """Where an object's bytes are (an mmap of a module's image, or bytes), without a copy of them: main's image is 120 MB, and each
    of the generator's processes had its own."""

    def __init__(self, data):
        self.view, self.len = _View(), 0
        ctypes.pythonapi.PyObject_GetBuffer(ctypes.py_object(data), ctypes.byref(self.view), 0)   # (raises where it cannot)
        self.at, self.len = self.view.buf, self.view.len

    def release(self):
        """(an mmap cannot be closed before)"""
        if self.len:
            self.at, self.len = None, 0
            ctypes.pythonapi.PyBuffer_Release(ctypes.byref(self.view))

    __del__ = release


class Shared:
    """What every object of a module shares, made once a module in each process: the image, what each function start is, and
    which FP / SIMD words the lifter does not know."""
    last = None

    @classmethod
    def of(cls, L, defined):
        """The one of the lifter before this, when this one is of the same module: given the same tables."""
        made_of = (L.img, L.entries, L.hookable, L.exact_callees, L.setjmp, L.exact_callers, L.pads, defined)
        if not cls.last or not all(a is b or not a and not b for a, b in zip(cls.last.made_of, made_of)):
            cls.last = cls(L, defined)
            cls.last.made_of = made_of
        return cls.last

    @classmethod
    def forget(cls):
        """The module is done with: its image may be closed."""
        if cls.last:
            cls.last.img.release()
            cls.last = None

    def __init__(self, L, defined):
        self.img = _Bytes(L.img)
        size = len(L.img)
        entry = bytearray(size // 4 + 1)
        for some, bit in ((L.entries, E_ENTRY), (L.hookable, E_HOOKABLE), (L.exact_callees, E_EXACT), (L.setjmp, E_SETJMP),
                          (L.exact_callers, E_EXACT_CALLER), (L.pads, E_CAREFUL), (defined, E_DEFINED)):
            for a in some:
                if 0 <= a < size:
                    entry[a >> 2] |= bit
        self.entry = ctypes.create_string_buffer(bytes(entry), len(entry))
        self.known = {}   # word -> whether the lifter knows it


class Module:
    """The tables of some of a module's functions for occ_arm.c: the lifter must have been set up for it (recomp._init)."""

    def __init__(self, lifter, funcs, defined, test=False):
        """funcs: [(start, size)] of what may be compiled here; defined: every function offset the module's build defines."""
        L = self.L = lifter
        self.funcs, self.test, self.ways = funcs, test, []
        if not hasattr(L, "occ_arm"):
            L.occ_arm = Shared.of(L, defined)
        img, pads, tabs, targets = L.img, [], [], []
        for start, size in funcs:
            code, words = bytes(img[start:start + size]), None
            if start in L.pads:
                L.fstart, L.fend, L.sites, L._pad_at = start, start + size, L.pads[start], None
                at = L._pad_index()
                if at is False:
                    words = struct.unpack(f"<{size // 4}I", code)
                    at = {start + 4 * i: hit for i, w in enumerate(words) if w >> 26 == 0x25 or w & 0xFFFFFC1F == 0xD63F0000
                          for hit in [L.pad_at(start + 4 * i)] if hit}
                pads += [(pc, lp, int(any_sp), 0) for pc, (any_sp, lp) in at.items()]
            if b"\x1F\xD6" in code:   # (a br's upper half, wherever it lies)
                words = words or struct.unpack(f"<{size // 4}I", code)
                if any(w & 0xFFFFFC1F == 0xD61F0000 for w in words):
                    L.fstart, L.fend, L.words, L.table_at = start, start + size, words, {}
                    before = len(L.unresolved)
                    L.analyze_tables()
                    for i, ts in L.table_at.items():
                        if ts:
                            tabs.append((start + 4 * i, len(targets), len(ts), 0))
                            targets += sorted(ts)
                    tabs += [(pc, 0, 0, 0) for pc in L.unresolved[before:]]
        self.npad, self.ntab = len(pads), len(tabs)
        flat = [[x for f in funcs for x in f], [x for p in sorted(pads) for x in p], [x for t in sorted(tabs) for x in t], targets]
        self.tables = [struct.pack(f"<{len(v)}I", *v) for v in flat]
        bad = self.unknown()
        self.nbad = len(bad)
        self.tables.append(struct.pack(f"<{len(bad)}I", *bad))

    def unknown(self):
        """The FP / SIMD words of the functions that the lifter does not know, sorted."""
        L, known, cap = self.L, self.L.occ_arm.known, 1 << 18
        s = self._in("", b"")
        while True:
            out = (u32 * cap)()
            n = dll(test=self.test).occ_words(ctypes.byref(s), out, cap)
            if n <= cap:
                break
            cap = n
        L.fstart, L.fend, L.i, L.leaders, L.table_at = 0, 4, 0, set(), {}
        for w in out[:n]:
            if w not in known:
                try:
                    L.insn(w, 0)
                    known[w] = True
                except Unsupported:
                    known[w] = False
        return sorted(w for w in out[:n] if not known[w])

    def _in(self, path, prefix):
        s, shared = In(), self.L.occ_arm
        s._keep = [ctypes.create_string_buffer(b, len(b) or 1) for b in (self.tables + [b""] * 5)[:5]]
        s.fn, s.pad, s.tab, s.targets, s.bad = map(ctypes.addressof, s._keep)
        s.img, s.img_len, s.base, s.entry = shared.img.at, shared.img.len, self.L.base, ctypes.addressof(shared.entry)
        s.nfn, s.npad, s.ntab, s.nbad = len(self.funcs), self.npad, self.ntab, getattr(self, "nbad", 0)
        s.path, s.prefix, s.xfer = os.fsencode(path), prefix, int(self.L.xfer)
        _mk = marks.on()
        # SSBU_MARK_STORE=strb is NOT safe with SSBU_RB_LOOK=1 (Arm ordering); default stlrb is required for LOOK=1.
        s.marks = 0 if not _mk else (1 if os.environ.get("SSBU_MARK_STORE", "").strip() == "strb" else 2)
        return s

    def compile(self, path, prefix="f_", fault=0, stops=False):
        """The object of the functions, at path. (done: their offsets; left: {offset: why}; the functions called that the
        module's build does not define; stats: STATS)"""
        s = self._in(path, prefix.encode())
        result, missing = (u8 * max(1, len(self.funcs)))(), (u32 * 65536)()
        if self.test:
            way = (u32 * (6 * (sum(z for _a, z in self.funcs) // 4 + 1)))()
            s.stops, s.way, s.cway = stops, ctypes.addressof(way), len(way) // 6
        s.result, s.missing, s.cmissing, s.fault = ctypes.addressof(result), ctypes.addressof(missing), len(missing), fault
        if dll(test=self.test).occ_compile(ctypes.byref(s)) == (1 << 64) - 1:
            raise RuntimeError(f"{path} could not be written")
        if self.test:   # (each block's: occ_arm.c In.way)
            self.ways = [tuple(way[6 * i:6 * i + 6]) for i in range(s.nway)]
        if s.nmissing > len(missing):
            raise RuntimeError("too many calls to nowhere")
        done = [a for (a, _z), r in zip(self.funcs, result) if not r]
        left = {a: LEFT[r] for (a, _z), r in zip(self.funcs, result) if r}
        return done, left, set(missing[:s.nmissing]), dict(zip(STATS, s.stats))
