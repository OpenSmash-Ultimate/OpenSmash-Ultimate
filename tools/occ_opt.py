"""The optimising tier of our own code compiler (tools/occ_opt.c), driven from the lifter's analysis.

The C file is compiled once by the build's clang-cl into a DLL (build/occ/occ_opt_<digest>.dll) and does everything a
byte at a time; here is what the lifter knows and it does not: where a call's exception lands (the module's unwind
data), where each `br` of a jump table goes (Lifter.analyze_tables), and, for each distinct instruction word it has no
machine form for, the C statement the lifter writes (compiled by clang as a helper, `ow_<module>_<word>`), or that the
lifter traps there. See tools/occ.py for the contract between the two compilers' functions."""
import ctypes
import hashlib
import os
import re
import struct
import subprocess
import sys

from a64 import Unsupported
import lift
from lift import ANY_SP

TOOLS = os.path.dirname(os.path.abspath(__file__))
SOURCE = os.path.join(TOOLS, "occ_opt.c")
E_ENTRY, E_HOOKABLE, E_EXACT, E_SETJMP, E_EXACT_CALLER, E_DEFINED = 1, 2, 4, 8, 16, 32
u8, u32, u64 = ctypes.c_uint8, ctypes.c_uint32, ctypes.c_uint64
HOST_LINUX = sys.platform.startswith("linux")
# The convention and the object format, unless a Module is told (Module.sysv, .elf): the system's, or SSBU_OCC_SYSTEM=linux
# where the Linux build is made on Windows.
LINUX = os.environ.get("SSBU_OCC_SYSTEM", sys.platform).startswith("linux")


class In(ctypes.Structure):
    _fields_ = [("img", ctypes.c_void_p), ("img_len", u64), ("base", u64), ("fn", ctypes.c_void_p), ("nfn", u64),
                ("entry", ctypes.c_void_p), ("pad", ctypes.c_void_p), ("npad", u64), ("tab", ctypes.c_void_p), ("ntab", u64),
                ("targets", ctypes.c_void_p), ("word", ctypes.c_void_p), ("nword", u64), ("tag", ctypes.c_char_p),
                ("path", ctypes.c_char_p), ("result", ctypes.c_void_p), ("stats", u64 * 8),
                ("missing", ctypes.c_void_p), ("cmissing", u64), ("nmissing", u64), ("isa", u64), ("count", u64), ("xfer", u64), ("open", u64), ("enter", ctypes.c_void_p), ("nenter", u64), ("reach", ctypes.c_void_p), ("sysv", u64), ("elf", u64), ("marks", u64)]


def digest():
    with open(SOURCE, "rb") as f:
        return hashlib.sha256(f.read().replace(b"\r\n", b"\n")).hexdigest()[:16]


_dll = {}


def linux_clang():
    """The clang the Linux build compiles with (tools/linux/toolchain.py)."""
    folder = os.path.join(TOOLS, "linux")
    if folder not in sys.path:
        sys.path.append(folder)
    try:
        from toolchain import CLANG
    except SystemExit as e:   # (none on this PC: the build itself says so)
        raise RuntimeError(str(e)) from e
    return CLANG


def dll(folder=None, anew=False):
    """The compiler, built in `folder` (default build/occ) unless this source's is there. anew: made again even so (the
    one there did not load)."""
    folder = folder or os.path.join(os.path.dirname(TOOLS), "build", "occ")
    ext = ".so" if HOST_LINUX else ".dll"
    path = os.path.join(folder, f"occ_opt_{digest()}{ext}")
    if path not in _dll:
        if anew and os.path.exists(path):
            try:
                os.remove(path)
            except OSError:
                pass
        if not os.path.exists(path):
            import cc
            os.makedirs(folder, exist_ok=True)
            tmp = os.path.join(folder, f"tmp_{os.getpid()}")
            if HOST_LINUX:
                clang = linux_clang()
                from toolchain import TARGET   # (none, but for the build kit's: tools/linux/kit.py)
                command = [clang, *TARGET, *(["-fuse-ld=lld"] if TARGET else []), "-O2", "-shared", "-fPIC", "-fvisibility=hidden", "-w", SOURCE, "-o", tmp + ext]
            else:
                win = ["/winsysroot", cc.WINSYSROOT] if cc.WINSYSROOT else []
                command = [cc.CLANG, "/nologo", "/O2", "/MT", "/LD", "/D_CRT_SECURE_NO_WARNINGS", "/W3", *win, SOURCE,
                           "/Fo" + tmp + ".obj", "/Fe" + tmp + ext]
            r = subprocess.run(command, capture_output=True, text=True, errors="replace")
            if r.returncode:
                raise RuntimeError(f"tools/occ_opt.c did not compile:\n{r.stdout}{r.stderr}")
            try:
                os.replace(tmp + ext, path)
            except OSError:   # (another process put it there first)
                if not os.path.exists(path):
                    raise
            for more in (".obj", ".lib", ".exp"):
                if os.path.exists(tmp + more):
                    os.remove(tmp + more)
        d = ctypes.CDLL(path)
        d.occ_scan.restype = d.occ_compile.restype = u64
        d.occ_scan.argtypes = [ctypes.POINTER(In), ctypes.c_void_p, u64]
        d.occ_compile.argtypes = [ctypes.POINTER(In)]
        _dll[path] = d
    return _dll[path]


# ---------------------------------------------------------------------------------- what the lifter knows
_USE = re.compile(r"\bX\((\d+)\)")
_WRITE = re.compile(r"\bX\((\d+)\) = (?!=)")
_FLAG = {"nf": 1, "zf": 2, "cf": 4, "vf": 8}


def describe(lifter, w, img_pc=0):
    """(kind, use, def, flags read, flags written, uses the exclusive monitor, statement) of a word occ_opt.c has no form
    for: kind 0 a helper, 1 a trap (the lifter does not know it), 2 its function stays on the C path."""
    lifter.i = 0
    try:
        text, falls = lifter.insn(w, img_pc)
    except Unsupported:
        return 1, 0, 0, 0, 0, 0, None
    if not falls or "goto" in text or "return" in text or "RT_SETJMP" in text or (lifter.xfer and "c->fpsr =" in text):
        return 2, 0, 0, 0, 0, 0, None
    use = defs = 0
    for m in _USE.finditer(text):
        use |= 1 << int(m.group(1))
    for m in _WRITE.finditer(text):
        defs |= 1 << int(m.group(1))
    if re.search(r"\bSP\b", text):
        use |= 1 << 31
        defs |= (1 << 31) if re.search(r"\bSP = (?!=)", text) else 0
    # (a write under a condition, `if (...) X(n) = ...`, may leave the old value: that is a use too, and `use` has every
    # register the statement names)
    fuse = sum(b for f, b in _FLAG.items() if re.search(rf"\b{f}\b(?! = )", text))
    fdef = sum(b for f, b in _FLAG.items() if re.search(rf"\b{f} = (?!=)", text))
    return 0, use, defs, fuse, fdef, int("ex_" in text), text


class Module:
    """A module's tables for occ_opt.c, made once: the lifter must have been set up for it (recomp._init)."""

    def __init__(self, lifter, funcs, defined):
        """funcs: [(start, size)] of what may be compiled here; defined: every function offset the module defines."""
        L = self.L = lifter
        self.tag = f"{L.base:x}"
        img = L.img
        self.img = (ctypes.c_char * len(img)).from_buffer(img) if not isinstance(img, bytes) and _writable(img) else ctypes.create_string_buffer(bytes(img), len(img))
        entry = bytearray(len(img) // 4 + 1)
        for some, bit in ((L.entries, E_ENTRY), (L.hookable, E_HOOKABLE), (L.exact_callees, E_EXACT), (L.setjmp, E_SETJMP),
                          (L.exact_callers, E_EXACT_CALLER), (defined, E_DEFINED)):
            for a in some:
                if 0 <= a < len(img):
                    entry[a >> 2] |= bit
        self.entry = (ctypes.c_char * len(entry)).from_buffer(entry)
        pads, tabs, targets = [], [], []
        for start, size in funcs:
            words = None
            if start in L.pads:
                L.fstart, L.fend, L.sites, L._pad_at = start, start + size, L.pads[start], None
                at = L._pad_index()
                if at is False:
                    words = struct.unpack_from(f"<{size // 4}I", img, start)
                    at = {start + 4 * i: hit for i, w in enumerate(words) if w >> 26 == 0x25 or w & 0xFFFFFC1F == 0xD63F0000
                          for hit in [L.pad_at(start + 4 * i)] if hit}
                pads += [(pc, lp, int(any_sp), 0) for pc, (any_sp, lp) in at.items()]
            code = bytes(img[start:start + size])
            if b"\xD6" in code[3::4]:
                words = words or struct.unpack_from(f"<{size // 4}I", code)
                if any(w & 0xFFFFFC1F == 0xD61F0000 for w in words):
                    L.fstart, L.fend, L.words = start, start + size, words
                    before = len(L.unresolved)
                    L.analyze_tables()
                    for i, ts in L.table_at.items():
                        if ts:
                            tabs.append((start + 4 * i, len(targets), len(ts), 0))
                            targets += sorted(ts)
                    tabs += [(pc, 0, 0, 0) for pc in L.unresolved[before:]]
        pads.sort()
        tabs.sort()
        self.npad, self.ntab = len(pads), len(tabs)
        self.pads = struct.pack(f"<{4 * len(pads)}I", *(x for p in pads for x in p))
        self.tabs = struct.pack(f"<{4 * len(tabs)}I", *(x for p in tabs for x in p))
        self.targets = struct.pack(f"<{len(targets)}I", *targets)
        self.funcs = funcs
        probe = self._in(funcs)
        cap = 1 << 20
        out = (u32 * cap)()
        n = dll().occ_scan(ctypes.byref(probe), out, cap)
        if n > cap:
            raise RuntimeError("too many distinct words")
        self.text, rows = {}, []
        for w in sorted(out[:n]):
            kind, use, defs, fuse, fdef, ex, text = describe(L, w)
            rows.append(struct.pack("<8I", w, kind, use, defs, fuse, fdef, ex, 0))
            self.text[w] = text
        self.words, self.nword = b"".join(rows), n

    def _in(self, funcs, path="", result=None, missing=None):
        s = In()
        s.img, s.img_len, s.base = ctypes.addressof(self.img), len(self.img), self.L.base
        self._fn = struct.pack(f"<{2 * len(funcs)}I", *(x for f in funcs for x in f))
        keep = [ctypes.create_string_buffer(b, len(b) or 1) for b in (self._fn, self.pads, self.tabs, self.targets, getattr(self, "words", b""))]
        s.fn, s.pad, s.tab, s.targets, s.word = (ctypes.addressof(k) for k in keep)
        s.nfn, s.npad, s.ntab, s.nword = len(funcs), self.npad, self.ntab, getattr(self, "nword", 0)
        s.entry, s.tag, s.path = ctypes.addressof(self.entry), self.tag.encode(), os.fsencode(path) if HOST_LINUX else path.encode("mbcs")
        s._keep = keep
        import cc
        s.isa = 2 if cc.ISA == "avx2" else 1   # (tools/isa.py; the oldest it builds for is x86-64-v2)
        s.count = os.environ.get("SSBU_OCC_COUNT") == "1"   # (measuring: tools/dev/occcount.py reads the counters)
        s.xfer = self.L.xfer   # (a Skyline plugin: lift.FLAGS_IN, FLAGS_OUT)
        s.open = getattr(self, "open", False)
        s.sysv, s.elf = getattr(self, "sysv", LINUX), getattr(self, "elf", LINUX)
        s.marks = getattr(self, "marks", lift.store_marks())
        s.reach = getattr(self, "reach", None)
        enter = getattr(self, "enter", b"")
        if enter:   # (occsweep.py: sorted u32 offsets)
            s._enter = ctypes.create_string_buffer(enter, len(enter))
            s.enter, s.nenter = ctypes.addressof(s._enter), len(enter) // 4
        if result is not None:
            s.result, s.missing, s.cmissing = ctypes.addressof(result), ctypes.addressof(missing), len(missing)
        return s

    def compile(self, funcs, path):
        """The object of these functions. (done, left: their offsets; callees nothing defines; stats)"""
        result, missing = (u8 * max(1, len(funcs)))(), (u32 * 65536)()
        s = self._in(funcs, path, result, missing)
        n = dll().occ_compile(ctypes.byref(s))
        if n == (1 << 64) - 1:
            raise RuntimeError(f"{path} could not be written")
        left = [a for (a, _z), r in zip(funcs, result) if r]
        done = [a for (a, _z), r in zip(funcs, result) if not r]
        if s.nmissing > len(missing):
            raise RuntimeError("too many calls to nowhere")
        if s.stats[4]:
            print(f"occ_opt: {s.stats[4]} functions of {self.tag} failed the compiler's own check and stay on clang (the last: reason {s.stats[5]} at {s.stats[6]:x})", flush=True)
        return done, left, set(missing[:s.nmissing]), {**dict(zip(("insns", "bytes", "helper_calls", "traps", "failed_check"), s.stats)), "marks": s.stats[7]}

    def helpers(self):
        """{name: statement} of the words' helpers, for occ.helpers_c."""
        return {f"ow_{self.tag}_{w:08x}": t for w, t in self.text.items() if t is not None}


def _writable(img):
    try:
        memoryview(img).cast("B")
        return not memoryview(img).readonly
    except TypeError:
        return False
