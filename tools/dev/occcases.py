#!/usr/bin/env python3
"""Which ways through our compiler (tools/occ_opt.c) a sweep has tested.

Usage: occcases.py <dump folder> --work DIR[,DIR] [--show N] [--out FILE]

DIR: the --work of tools/dev/occsweep.py, with the marks of its runs (state.npz) for each module in it. The same functions are
compiled again by a build of the compiler that numbers its own branches (occcases.c) and notes which it goes through for each
guest instruction. A fault sits in a way through the compiler, not in one function of the game: a way that no agreeing run
has been over is untested wherever it is used. Printed: the branches of the compiler that the game's functions use and how many
of them are tested, the same for the distinct sets of them one instruction takes (a case), and the untested ones by line."""
import collections
import ctypes
import glob
import hashlib
import os
import re
import subprocess
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)
import cc
import occ_opt

KINDS = ["the function as a whole", "decoding", "code", "into the next block", "code out of line", "out of line, a NaN result or a missed table"]
u32p, u64p = ctypes.POINTER(ctypes.c_uint32), ctypes.POINTER(ctypes.c_uint64)


class Case(ctypes.Structure):
    _fields_ = [("key", ctypes.c_uint64), ("pc", ctypes.c_uint64), ("used", ctypes.c_uint32), ("tested", ctypes.c_uint32), ("kind", ctypes.c_uint32), ("size", ctypes.c_uint32), ("some", ctypes.c_uint64 * 4), ("op", ctypes.c_uint32), ("word", ctypes.c_uint32)]


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


# What has no say in the code that is written: names' numbers, and the compiler's check of itself (it only refuses). Counted,
# the same way through the rest would be a case for each of theirs: a callee named before in the object or not, or
# (occcover.py --only) one that is not among the chosen functions.
NO_SAY = ("symbol", "fsym", "callee", "str_sym", "loses", "wrote_x", "gpr_op", "ctx_op", "did_m", "did_r", "did_ri", "contract", "arrive", "wants", "flags_ok",
          "pad_at", "tab_at", "word_info")   # (searches in sorted tables: which half came first; what they found or not, their callers' branches show)
# --values: only what says which operation is done on which values. Which register or slot has a value, and its way there, is
# what the compiler checks itself in every function (occ_opt.c WRONG); the bytes of one x86 instruction depend on nothing around it.
PLACES = ("unmap", "alloc", "put", "evict", "wants_cs", "map", "use", "def", "defk", "over", "take", "fresh", "copy", "vput", "vflush", "vdrop", "vfind", "valloc",
          "vuse", "vdef", "vkeep", "vtemp", "vfree", "newst", "empty", "setstate", "join_state", "same", "conform", "fixup", "jump", "settle", "reserve", "flush")
BYTES = ("b1", "b4", "b8", "M", "G", "slot", "opbytes", "rm_m", "rm_r", "mov_rr", "fits32", "mov_ri", "load", "store", "store_imm", "lea", "alu_rr", "alu_ri", "alu_mi8", "test_rr",
         "sh_ri", "unary", "setcc_r", "setcc_m", "sym_ref", "call_sym", "jmp_sym", "rip_sym", "movaps")
# What the counted compiler has in the place of a line of its own, so that a branch that decides nothing has no number (occcases.c):
INSTEAD = ((r"^#define GROW\(.*$", "#define GROW(p, n, c, more) ((p) = enlarged((p), sizeof *(p), (size_t)(n) + (more), &(c)))"),
           (r"^    int sf = w >> 31, rd = w & 31, rn = w >> 5 & 31, rm = w >> 16 & 31, op0 =", "    int sf = w >> 31, rd = field(w, 0), rn = field(w, 5), rm = field(w, 16), op0 ="),
           # (which system the code is for: not a branch, clang takes one of two numbers. asked: this instruction's code has to do with it)
           (r"^#define SYSV \(j->in->sysv != 0\)$", "#define SYSV (asked(j->in->sysv != 0))"),
           (r"^    const u8 \(\*order\)\[15\] = order_ \+ \(SYSV \? 2 : 0\);$", "    const u8 (*order)[15] = order_ + (j->in->sysv ? 2 : 0);"),   # (alloc: which register is free first)
           (r"^static Mem slot\(J \*j, int k\) \{ return M\(RSP, j->slots", "static Mem slot(J *j, int k) { return M(RSP, asked(0) + j->slots"))
FRAME = r"M\((RSP|RDX), j->fb", r"M(\1, asked(0) + j->fb"   # (the function's own room on the stack is elsewhere on each system)
# Room for the start of a function whose runs can begin at many places (In.enter, only a sweep's): occ_opt.c reserves for its prologue once, and
# the jumps to those places use it up. What came after was written past the table's end (24/12/2026: other code each time, or a crash). No
# game function has such places, and none comes near the end without them (occgrow.py), so the compiler itself stays as it is. Not part of
# rule(): a reservation has no number, so no count changes.
ROOM = "    /* the first block, when a jump leads back to it: a state of its own */\n"


def roomy(text):
    if text.count(ROOM) != 1:
        raise SystemExit("occcases.py ROOM: not in the compiler as it was")
    return text.replace(ROOM, "    reserve(j, 4096);\n" + ROOM)


ARITHMETIC = {"I_" + n for n in ("ADDI ADDR ADDX LOGI LOGR MOVK BFM EXTR MADD MADDL MULH ADC CCMP CSEL REV SHV FARITH VARITH FCMP FCSEL FABS FNEG SCVTF VLOGIC VCVT VNOT").split()}


def op_names():
    """The names of the compiler's own instruction numbers (its enum I_...)."""
    text = re.search(r"enum \{\s*(I_NOP,.*?)\}", open(occ_opt.SOURCE, encoding="utf-8").read(), re.S).group(1)
    return [n.strip() for n in text.split(",") if n.strip()]


def rule():
    """What is counted, as a number: ways counted by another rule are not to be put together (occways.py, occuntested.py)."""
    h = hashlib.sha256(repr((INSTEAD, FRAME, NO_SAY, PLACES + BYTES if "--values" in sys.argv else ())).encode())
    with open(os.path.join(HERE, "occcases.c"), "rb") as f:
        h.update(f.read().replace(b"\r\n", b"\n"))
    return h.hexdigest()[:16]


def build(folder):
    path, ignore = os.path.join(folder, "occcases.dll"), os.path.join(folder, "nosay.txt")
    if not arg("--every-branch"):
        source = open(occ_opt.SOURCE, encoding="utf-8").read()
        gone = [n for n in NO_SAY + PLACES + BYTES if not re.search(rf"^static [\w *]*\b{n}\(", source, re.M)]
        if gone:
            raise SystemExit(f"occcases.py NO_SAY: not in the compiler: {gone}")
    with open(ignore, "w") as f:
        f.write("" if arg("--every-branch") else "".join(f"fun:{n}\n" for n in NO_SAY + (PLACES + BYTES if "--values" in sys.argv else ())))
    os.makedirs(os.path.join(folder, "counted"), exist_ok=True)
    counted = os.path.join(folder, "counted", "occ_opt.c").replace("\\", "/")   # (the compiler, with INSTEAD)
    text = open(occ_opt.SOURCE, encoding="utf-8").read()
    for old, new in INSTEAD:
        text, n = re.subn(old, lambda _m, new=new: new, text, flags=re.M)
        if n != 1:
            raise SystemExit(f"occcases.py INSTEAD: not in the compiler as it was: {old}")
    text, n = re.subn(*FRAME, text)
    if n < 10:
        raise SystemExit("occcases.py FRAME: not in the compiler as it was")
    with open(counted, "w", encoding="utf-8") as f:
        f.write(roomy(text))
    win = ["/winsysroot", cc.WINSYSROOT] if cc.WINSYSROOT else []
    obj = path[:-4] + ".obj"   # (compiled and linked apart: the driver would ask for a sanitizer's library, the functions it calls are in occcases.c)
    for cmd in (["/c", "/Od", "/Z7", "/MT", "/D_CRT_SECURE_NO_WARNINGS", "/W0", "-fsanitize-coverage=trace-pc-guard,pc-table", "-fsanitize-coverage-ignorelist=" + ignore, f'/DOCC_SOURCE="{counted}"', os.path.join(HERE, "occcases.c"), "/Fo" + obj],
                ["/c", "/MT", "/DENDS", os.path.join(HERE, "occcases.c"), "/Fo" + path[:-4] + "_ends.obj"],
                ["/MT", "/LD", obj, path[:-4] + "_ends.obj", "/Fe" + path, "/link", "/DEBUG", "/NODEFAULTLIB:clang_rt.ubsan_standalone.lib", "/PDB:" + path[:-4] + ".pdb"]):
        r = subprocess.run([cc.CLANG, "/nologo", *win, *cmd], capture_output=True, text=True, errors="replace")
        if r.returncode:
            raise SystemExit(r.stdout + r.stderr)
    d = ctypes.CDLL(path)
    d.occ_scan.restype = d.occ_cases.restype = d.occ_case_list.restype = ctypes.c_uint64
    d.occ_scan.argtypes = [ctypes.POINTER(occ_opt.In), ctypes.c_void_p, ctypes.c_uint64]
    d.occ_cases.argtypes = [ctypes.POINTER(occ_opt.In), ctypes.c_void_p]
    return d


class Lines:
    """The source line of an address in the library (dbghelp)."""
    class Line(ctypes.Structure):
        _fields_ = [("size", ctypes.c_uint32), ("key", ctypes.c_void_p), ("line", ctypes.c_uint32), ("file", ctypes.c_char_p), ("addr", ctypes.c_uint64)]

    def __init__(self, folder):
        self.h, self.p = ctypes.WinDLL("dbghelp"), ctypes.c_void_p(-1)
        self.h.SymSetOptions(0x10)
        self.h.SymInitialize(self.p, folder.encode(), True)
        self.h.SymGetLineFromAddr64.argtypes = [ctypes.c_void_p, ctypes.c_uint64, ctypes.c_void_p, ctypes.c_void_p]

    def __call__(self, a):
        x, d = self.Line(), ctypes.c_uint32()
        x.size = ctypes.sizeof(x)
        return (os.path.basename(x.file.decode()), x.line) if self.h.SymGetLineFromAddr64(self.p, a, ctypes.byref(d), ctypes.byref(x)) else ("?", 0)


def main():
    import recomp
    from eh import landing_pads
    from lift import Lifter
    from nso import Module
    from occtest import nro_base
    dump, works = sys.argv[1], arg("--work").split(",")
    lib = build(works[0])

    class Counting:
        marks = None
        occ_scan = lib.occ_scan

        @staticmethod
        def occ_compile(s):
            return lib.occ_cases(s, Counting.marks)
    occ_opt.dll = lambda folder=None: Counting
    for state in sorted(x for w in works for x in glob.glob(os.path.join(w, "*", "state.npz"))):
        name, folder = os.path.basename(os.path.dirname(state)), os.path.dirname(state)
        path = next(p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p))
        mod, base = Module(path), recomp.MODULES.get(name) or nro_base(path)
        found, funcs = recomp.functions(mod)
        pads = landing_pads(mod)
        plugin = recomp.plugin_like(mod, found, recomp.sizes_of(mod))
        if plugin:
            for f, sites in recomp.adr_landing_pads(mod, funcs).items():
                pads.setdefault(f, []).extend(sites)
        for k, v in (("SSBU_REGCACHE", "0"), ("SSBU_DYNAMIC_JUMPS", "1"), ("SSBU_FLAGS_XFER", "1")):
            os.environ.pop(k, None) if not plugin else os.environ.__setitem__(k, v)
        import lift
        lift.DYNAMIC_JUMPS = plugin
        mine = [tuple(x) for x in np.fromfile(os.path.join(folder, "fns.bin"), "<u4").reshape(-1, 2).tolist()]
        got = np.load(state)["got"]
        got = (got | got >> 4) & 15
        m = occ_opt.Module(Lifter(bytes(mod.image).ljust((len(mod.image) + 3) & ~3, b"\0"), set(found), base, pads=pads), mine, [a for a, _z in mine])
        Counting.marks = got.ctypes.data
        done, left, _n, stats = m.compile(mine, os.path.join(works[0], "cases.obj"))
        print(f"{name}: {len(done):,} functions, {stats['insns']:,} instructions", flush=True)
    used, tested, at, pcs = u32p(), u32p(), u64p(), u64p()
    n = lib.occ_numbers(ctypes.byref(used), ctypes.byref(tested), ctypes.byref(at), ctypes.byref(pcs))
    used, tested, at = (np.ctypeslib.as_array(x, (len(KINDS), n + 1)).copy() for x in (used, tested, at))
    pcs, where = np.ctypeslib.as_array(pcs, (n, 2)), Lines(works[0])
    line = [None] + [where(int(pcs[k][0])) for k in range(n)]
    print(f"\nBranches of the compiler: {n:,}; used by these functions {int((used.sum(0) > 0).sum()):,}, and of those tested {int((tested.sum(0) > 0).sum()):,}")
    for k, what in enumerate(KINDS):
        u, t = used[k] > 0, tested[k] > 0
        print(f"  {what}: {int(u.sum()):,} used, {int(t.sum()):,} tested ({100 * t.sum() / max(1, u.sum()):.1f} %)")
    p = ctypes.POINTER(Case)()
    total = lib.occ_case_list(ctypes.byref(p))
    c = np.ctypeslib.as_array(ctypes.cast(p, ctypes.POINTER(ctypes.c_uint8)), (total * ctypes.sizeof(Case),)).view([("key", "u8"), ("pc", "u8"), ("used", "u4"), ("tested", "u4"), ("kind", "u4"), ("size", "u4"), ("some", "u8", 4)])
    c = c[c["key"] > 0]
    print("Cases (distinct sets):")
    for k, what in enumerate(KINDS):
        x = c[c["kind"] == k]
        if len(x):
            y = x["tested"] > 0
            print(f"  {what}: {len(x):,}, tested {int(y.sum()):,} ({100 * y.mean():.1f} %); by use {100 * x['used'][y].sum() / x['used'].sum():.2f} %")
    text = open(occ_opt.SOURCE, encoding="utf-8").read().split("\n")
    out = [f"used, never tested ({'all kinds'})"]
    show, seen = int(arg("--show", "40")), collections.Counter()
    for k, what in enumerate(KINDS):
        for e in np.nonzero((used[k] > 0) & (tested.sum(0) == 0))[0].tolist():
            seen[(line[e][1], what)] += int(used[k][e])
            out.append(f"{line[e][0]}:{line[e][1]} [{what}] used {used[k][e]} at {int(at[k][e]):x}: {text[line[e][1] - 1].strip()[:150] if line[e][0] == 'occ_opt.c' else ''}")
    out.append("never used by these functions")
    out += [f"{line[e][0]}:{line[e][1]}: {text[line[e][1] - 1].strip()[:150] if line[e][0] == 'occ_opt.c' else ''}" for e in range(1, n + 1) if not used[:, e].any()]
    print("\n".join(out[:show]))
    if arg("--out"):
        with open(arg("--out"), "w", encoding="utf-8") as f:
            f.write("\n".join(out) + "\n")


if __name__ == "__main__":
    main()
