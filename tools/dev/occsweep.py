#!/usr/bin/env python3
"""Every function of a module that occ (tools/occ_opt.c) compiles, checked against an interpreter that runs the lifter's
own C statements, with a record of what the runs reached.

Usage: occsweep.py <dump folder> --work DIR [--modules main,sdk,...|all] [--rounds 8] [--states 16] [--jobs 12]
                   [--source occ_opt.c] [--only addr,...] [--max N] [--minutes N] [--resume] [--clang 0|1] [--fault store|load] [--sysv 1]

tools/dev/occtest.py compares a sample of the functions with clang's code. This one leaves none out: the reference needs no
compile of the functions (occsweep.c interprets the guest code; only the distinct statements are compiled), so a module
takes seconds, not the game's whole build. A run stops at a bad access or never takes a branch, however many states it is
given; so in each further round a branch of each function that only went one way is turned round in the guest code (cbz for
cbnz, eq for ne: the same instruction to the compiler, the same way through its code), for both sides, with the branches
turned that were when a run got there, and the same states run again: they go the same way to it, and then the other one.
That does not get far into a long function. So from round --turning (6) on, runs also start in the middle: occ's code of the
round has an entry (occ_opt.c, In.enter) at some of the blocks not yet run and of the blocks before them, others each round,
taken with everything in the context and any flags, as the interpreter starts there too. An entry changes the code of its
own block's head and of the jumps to it, so what a run did in the block it started in does not count; the blocks after it are
as they are in the game.
--clang 1: not occ's code but clang's, of the C the build gives it (/O2, or --level Od: the files compiled unoptimised, occ_build.unplayed) with the generator's switches of the environment
(SSBU_VCACHE, SSBU_ICACHE); 0 the same with both off. Runs start at functions only (the rounds before --turning's), and one that
ends at a bad access without all being the same there says nothing: clang may drop a load nobody needs and move others. --fault: the C spoilt, one store or read back of
tools/vcache.py left out in each function that has one.
--sysv 1: the code of the Linux build, run here: occ_opt.c's System V convention in a Windows object, and every function it
calls or that calls it declared so (sysv_abi). What that leaves out is Linux's own: the ELF file, its unwind data and the way
an exception comes to a landing pad (tools/dev/occelf.py, occ_linux_eh.py).
--minutes: no new round after that long; what is known is kept in <work>/<module>/state.npz, and --resume goes on from it.
Printed: the functions run, the share of instructions and of branch ways that a run which agreed went over, and every
difference. A function the scripts have in common is checked once. Exit code 0: no difference, and every module done with. A program that ends in a function counts as a difference there; one
that ends before its first function is started again, and if it never begins its functions are NOT TESTED and the round does
not count."""
import ctypes
import glob
import hashlib
import json
import os
import re
import struct
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
HERE = os.path.dirname(os.path.abspath(__file__))
XFER = ("SSBU_REGCACHE", "SSBU_DYNAMIC_JUMPS", "SSBU_FLAGS_XFER")
import cc
import marks
import occ
import occ_opt
from occtest import as_built

NUMBER = re.compile(r"(?<![\w.])(?<![pP][+-])(0x[0-9A-Fa-f]+|\d+)(ull|ll|u|)(?![\w.])")
KIND = {"ull": "p[{}]", "ll": "(i64)p[{}]", "u": "(u32)p[{}]", "": "(int)p[{}]"}
HEAD = occ.HELPER_HEAD + occ.HELPER_MACROS
START = time.time()
CLANG = None if "--clang" not in sys.argv else sys.argv[sys.argv.index("--clang") + 1] == "1"
if CLANG is not None:
    os.environ["OCCSWEEP_CLANG"] = "1"
    if not CLANG:
        os.environ.pop("SSBU_VCACHE", None)
        os.environ.pop("SSBU_ICACHE", None)
SYSV = "--sysv" in sys.argv and sys.argv[sys.argv.index("--sysv") + 1] == "1"
templates, constant = {}, set()   # statement with its numbers as arguments -> name; those that must keep them


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def write(path, text):
    with open(path, "w", newline="\n") as f:
        f.write(text)


def nans(r):
    """The environment of round r's programs: in every fourth, half of the numbers are NaNs (occtest_calls.c, a_nan), so the NaN helper is
    entered with one or both operands so, from every place that calls it."""
    env = {k: v for k, v in os.environ.items() if k != "OCCSWEEP_NANS"}
    return dict(env, OCCSWEEP_NANS="1") if r % 4 == 3 else env


def shape(text):
    """(the statement with its numbers taken out, the numbers)."""
    nums = []

    def out(m):
        v = int(m.group(1), 0)
        kind = "u" if m.group(2) == "" and v > 0x7FFFFFFF else m.group(2)
        nums.append(v & (1 << 64) - 1)
        return KIND[kind].format(len(nums) - 1)
    return NUMBER.sub(out, text), nums


def abi_header(folder):
    """recomp.h with the functions occ's code calls, and those it writes, in the System V convention: before the runtime's own."""
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(cc.RUNTIME, "recomp.h"), encoding="utf-8") as f:
        text = f.read()
    for old in ("typedef void GuestFn(Cpu *);", "GuestFn *rt_lookup(u64 guest_addr);", "_Noreturn void rt_trap(Cpu *c, u64 pc, const char *why);",
                "void rt_svc(Cpu *c, u32 number);"):
        if text.count(old) != 1:
            raise SystemExit(f"recomp.h: {old} is not there once")
        text = text.replace(old, "__attribute__((sysv_abi)) " + old if not old.startswith("typedef") else "typedef void __attribute__((sysv_abi)) GuestFn(Cpu *);")
    write(os.path.join(folder, "recomp.h"), text)
    for flags in (cc.CFLAGS, cc.GAME_CFLAGS):
        flags[1:1] = ["/I", folder]


def abi_helpers(text):
    """occ.helpers_c's functions that occ's code calls, in the convention under test, each leaving nothing in the registers it may
    change (occspoil.h): the NaN helper, which returns in many places, from a function around it."""
    text, n = re.subn(r"^GuestFn \*(occ_\w+_target)\((.*?)\) \{ return (.*); \}$", r"OCC_CONV GuestFn *\1(\2) { GuestFn *t_ = \3; OCC_SPOIL_KEEP; return t_; }", text, flags=re.M)
    text, m = re.subn(r"^void (occ_\w+_fp)\(Cpu \*c, u32 w\) \{(.*?)^\}$", r"static void \1_in(Cpu *c, u32 w) {\2}\nOCC_CONV void \1(Cpu *c, u32 w) { \1_in(c, w); OCC_SPOIL; }", text, flags=re.M | re.S)
    text, k = re.subn(r"^void (ow_\w+\(.*?\)) \{ (.*) \}$", r"OCC_CONV void \1 { \2 OCC_SPOIL; }", text, flags=re.M)
    if (n, m) not in ((0, 0), (1, 1)) or re.search(r"^(void (ow_|occ_\w+_fp\()|GuestFn \*occ_)", text, flags=re.M) or re.search(r"^OCC_CONV void ow_.*\breturn\b", text, flags=re.M):
        raise SystemExit("occ.helpers_c's text is not the one abi_helpers knows")
    return '#include "occspoil.h"\n' + text


class Sweep:
    def __init__(self, path, image, base, work, seen, jobs):
        import recomp
        from eh import landing_pads
        from lift import Lifter
        from nso import Module
        self.on, self.holes, self.false_starts, self.over = False, [], 0, False
        self.name, self.image, self.base, self.jobs = os.path.basename(path).removesuffix(".nro"), image, base, jobs
        self.work = os.path.join(work, self.name)
        os.makedirs(self.work, exist_ok=True)
        mod = Module(path)
        found, funcs = recomp.functions(mod)
        pads = landing_pads(mod)
        self.plugin = recomp.plugin_like(mod, found, recomp.sizes_of(mod))
        if self.plugin:
            for f, sites in recomp.adr_landing_pads(mod, funcs).items():
                pads.setdefault(f, []).extend(sites)
        self.img = bytes(mod.image).ljust((len(mod.image) + 3) & ~3, b"\0")
        self.words = np.frombuffer(self.img, "<u4")
        self.total = len(funcs)
        only = arg("--only", "")
        only = {int(a, 16) - base for a in (open(only[1:]).read() if only[:1] == "@" else only).split(",") if a}
        same = self.words.copy()   # (what differs between two scripts' copies of a function: where its calls and pages are)
        same[(same & 0x7C000000) == 0x14000000] &= 0xFC000000
        pages = (same & 0x1F000000) == 0x10000000
        same[pages] &= 0x9F00001F
        more = {} if self.plugin else as_built(sys.argv[1], mod, self.name, base, found, funcs)
        call = np.nonzero((self.words & 0xFC000000) == 0x94000000)[0]
        to = call + (((self.words[call].astype("i8") & 0x3FFFFFF) ^ 0x2000000) - 0x2000000)
        self.special = np.zeros(len(self.words), "u1")   # (calls that are not compiled as others: copies may differ in them)
        for bit, some in enumerate(more.values()):
            self.special[call[np.isin(to, np.array([a // 4 for a in some], "i8"))]] |= 1 << bit
        self.same, self.pads, keep = same, pads, []
        for a, z in funcs:
            if z < 4 or (only and a not in only):
                continue
            key = self.key(same, a, z)
            if only or key not in seen:
                seen.add(key)
                keep.append((a, z // 4 * 4))
        self.funcs = keep[:int(arg("--max", "10000000"))]
        old = {k: os.environ.get(k) for k in XFER}
        if self.plugin:
            os.environ.update(SSBU_REGCACHE="0", SSBU_DYNAMIC_JUMPS="1", SSBU_FLAGS_XFER="1")
        import lift
        lift.DYNAMIC_JUMPS = self.plugin
        try:
            self.lift_as = (set(found), base), {"pads": pads, **more}
            self.lifter = Lifter(self.img, *self.lift_as[0], **self.lift_as[1])
            self.module = occ_opt.Module(self.lifter, self.funcs, [a for a, _z in funcs])
            self.module.open = True
            self.module.sysv, self.module.elf = SYSV, False
        finally:
            for k, v in old.items():
                os.environ.pop(k, None) if v is None else os.environ.__setitem__(k, v)
        self.entries, self.data = found, mod.data.mem
        self.inside = np.zeros(len(self.words), bool)
        for a, z in self.funcs:
            self.inside[a // 4:(a + z) // 4] = True
        self.blocks()

    def key(self, same, a, z):
        """What two copies of a function have in common: (its code, its size)."""
        at = slice(a // 4, (a + z) // 4)
        return hashlib.blake2b(same[at].tobytes() + (self.special[at].tobytes() if self.special[at].any() else b"") + bytes([a in self.pads]), digest_size=16).digest(), z // 4 * 4

    def blocks(self):
        """Where a run may start: the first instruction of every block and the one after every call (a script is thousands of
        calls in a row, and a run ends at the first bad pointer); and the blocks that lead to each."""
        w, n = self.words.astype("i8"), len(self.words)
        at = np.arange(n)
        off = np.zeros(n, "i8")
        wide = (w & 0x7C000000) == 0x14000000
        near = ((w & 0x7E000000) == 0x34000000) | ((w & 0xFF000010) == 0x54000000)
        bit = (w & 0x7E000000) == 0x36000000
        jump = wide & (w >> 31 == 0) | near | bit
        off[wide] = ((w[wide] & 0x3FFFFFF) ^ 0x2000000) - 0x2000000
        off[near] = ((w[near] >> 5 & 0x7FFFF) ^ 0x40000) - 0x40000
        off[bit] = ((w[bit] >> 5 & 0x3FFF) ^ 0x2000) - 0x2000
        func = np.full(n, -1)
        for k, (a, z) in enumerate(self.funcs):
            func[a // 4:(a + z) // 4] = k
        self.func = func
        lead, to = np.zeros(n + 1, bool), at + off
        good = jump & (func >= 0) & (to >= 0) & (to < n)
        good[good] = func[to[good]] == func[good]
        lead[to[good]] = True
        lead[1:][jump | ((w & 0xFC000000) == 0x94000000) | ((w & 0xFFFFFC1F) == 0xD63F0000) | ((w & 0xFFFFFC1F) == 0xD65F0000) | ((w & 0xFFFFFC1F) == 0xD61F0000)] = True
        tabs, targets = np.frombuffer(self.module.tabs, "<u4").reshape(-1, 4), np.frombuffer(self.module.targets, "<u4")
        arcs = [(at[good], to[good])]
        for pc, first, count, _p in tabs.tolist():
            if func[pc // 4] >= 0:
                t = targets[first:first + count] // 4
                lead[t] = True
                arcs.append((np.full(len(t), pc // 4), t))
        lead = lead[:n]
        for a, _z in self.funcs:
            lead[a // 4] = True
        self.block = np.cumsum(lead) - 1   # (of every word; outside a function it means nothing)
        self.leader = np.nonzero(lead)[0]
        self.arcs = [np.concatenate(x) for x in zip(*arcs)]

    def prepare(self, lib):
        """The files occsweep.c reads and the objects every round links."""
        from a64 import Unsupported
        L, w = self.lifter, self.words
        plain = self.inside.copy()
        for mask, value in ((0x7C000000, 0x14000000), (0x7E000000, 0x34000000), (0x7E000000, 0x36000000), (0xFF000010, 0x54000000),
                            (0xFF000000, 0xD4000000), (0xFFFFF01F, 0xD503201F), (0xFFFFFC1F, 0xD63F0000), (0xFFFFFC1F, 0xD65F0000),
                            (0xFFFFFC1F, 0xD61F0000), (0x1F000000, 0x10000000), (0x3B000000, 0x18000000)):
            plain &= (w & mask) != value
        distinct, back = np.unique(w[plain], return_inverse=True)
        word_of, unknown = np.zeros(len(w), "<u4"), []
        word_of[plain] = back
        rows, args, mine, new = [], [], {}, []
        for x in distinct.tolist():
            L.i = 0
            try:
                text = L.insn(x, 0)[0]
            except Unsupported:
                unknown.append(x)
                rows += [0xFFFFFFFF, 0]
                continue
            if "rt_trap" in text:
                rows += [0xFFFFFFFE, 0]
                continue
            if "goto" in text or "return" in text:
                raise SystemExit(f"{x:08x}: {text}")
            t, nums = shape(text)
            if t in constant:
                t, nums = text, []
            if t not in templates:
                templates[t] = f"T_{hashlib.sha1(t.encode()).hexdigest()[:16]}"
                new.append((t, text))
            k = mine.setdefault(templates[t], len(mine))
            rows += [k, len(args)]
            args += nums
        self.unknown = plain & np.isin(w, np.array(unknown, "<u4"))   # (the lifter does not know them: the game stops there, on the C path too)
        self.compile_templates(new, lib)
        dump = {"fns": struct.pack(f"<{2 * len(self.funcs)}I", *(x for f in self.funcs for x in f)), "pads": self.module.pads,
                "tabs": self.module.tabs, "targets": self.module.targets, "word_of": word_of.tobytes(),
                "words": np.array(rows, "<u4").tobytes(), "args": np.array(args, "<u8").tobytes(), "entry": bytes(self.module.entry)}
        for n, data in dump.items():
            with open(os.path.join(self.work, n + ".bin"), "wb") as f:
                f.write(data)
        obj = os.path.join(self.work, "round.obj")
        reach = ctypes.create_string_buffer(len(self.words))
        self.module.reach = ctypes.addressof(reach)
        self.done, self.left, _m, stats = self.module.compile(self.funcs, obj)
        self.module.reach = None
        self.inside &= np.frombuffer(reach.raw, "u1") > 0   # (what no way leads to is not in the code)
        done, tag, base = set(self.done), f"{self.base:x}", self.base
        near = {a for a in self.entries if 0 <= a < len(self.img)}
        table = [HEAD.replace("#define", "//"), '#include "occspoil.h"\n', "void occt_stub(Cpu *c, u64 addr);\n",
                 "OCC_CONV static __attribute__((noinline)) void spoiled(Cpu *c, u64 addr) { occt_stub(c, addr); OCC_SPOIL; }\n"]   # (once: a stub ends with a jump to it)
        table += [f"GuestFn f_{base + a:x}; void f_{base + a:x}(Cpu *c) {{ spoiled(c, 0x{base + a:X}ull); }}\n" for a in sorted(near)]
        table += [f"GuestFn g_{base + a:x};\n" for a in self.done]
        table.append("GuestFn *const sweep_code[] = {" + ", ".join(f"g_{base + a:x}" if a in done else "0" for a, _z in self.funcs) + "};\n")
        table.append("typedef void Stmt(Cpu *c, OccF *f, const u64 *p);\n" + "".join(f"Stmt {n};\n" for n in mine))
        table.append("Stmt *const sweep_fn[] = {" + ", ".join([*mine, "0"]) + "};\n")
        table.append("const struct RtFunc { u64 addr; GuestFn *fn; } rt_funcs[] = {{0, 0}};\n"
                     f"const u32 rt_func_count = {len(self.funcs)}, occt_plugin = {int(self.plugin)};\n")
        src = [os.path.join(self.work, "table.c")]
        write(src[0], "".join(table))
        helpers = sorted(self.module.helpers().items())
        for n in range(0, max(1, len(helpers)), 1500):
            src.append(os.path.join(self.work, f"help{n}.c"))
            write(src[-1], abi_helpers(occ.helpers_c(tag, dict(helpers[n:n + 1500]), support=not n)))
        self.objects = cc.compile_many(src, self.jobs, "/O1")
        return stats

    def compile_templates(self, new, lib):
        """New statements into the library all the modules share. One that takes no variable where it has a number keeps it."""
        def one(n, some):
            path = os.path.join(lib["dir"], f"t{n:04d}.c")
            while True:
                write(path, HEAD + "".join(f"void {templates[t]}(Cpu *c, OccF *f, const u64 *p) {{ {t} }}\n" for t, _o in some))
                r = subprocess.run([cc.CLANG, "/c", "/O2", *cc.CFLAGS, "-ferror-limit=0", path, "/Fo" + path[:-2] + ".obj"], capture_output=True, text=True)
                if not r.returncode:
                    return path[:-2] + ".obj"
                first = 1 + HEAD.count("\n")
                bad = {int(m) - first for m in re.findall(r"t\d{4}\.c\((\d+)", r.stdout + r.stderr)}
                bad = {b for b in bad if 0 <= b < len(some)}
                raise SystemExit("these statements take no variable: " + "\n".join(some[b][0] for b in sorted(bad)[:20]) + (r.stdout + r.stderr)[:1500])
        jobs = []
        for k in range(0, len(new), 400):
            jobs.append((lib["n"], new[k:k + 400]))
            lib["n"] += 1
        with ThreadPoolExecutor(self.jobs) as pool:
            lib["objects"] += pool.map(lambda j: one(*j), jobs)

    def build(self, lib, code, todo, enter=()):
        """The program with occ's code for these guest words, and entries at these."""
        path, obj, exe = (os.path.join(self.work, n) for n in ("code.bin", "round.obj", "sweep.exe"))
        if CLANG is not None:
            return self.by_clang(lib, code, todo, path, exe)
        code.tofile(path)
        todo.astype("u1").tofile(path + ".todo")
        self.module.enter = (np.asarray(enter, "<u4") * 4).astype("<u4").tobytes()
        with open(path + ".enter", "wb") as f:
            f.write(self.module.enter)
        ctypes.memmove(self.module.img, code.tobytes(), len(self.img))
        now, _left, _m, stats = self.module.compile(self.funcs, obj)
        if stats["failed_check"] or now != self.done:
            raise SystemExit(f"{self.name}: other functions left out than before ({stats})")
        cc.link([lib["harness"], *self.objects, *lib["objects"], obj], exe, ["/OPT:NOREF", "/HIGHENTROPYVA"])
        return exe, path

    def by_clang(self, lib, code, todo, path, exe):
        """The program with clang's code: the functions still to run, the others empty."""
        import lift
        import vcache
        from lift import Lifter
        code.tofile(path)
        todo.astype("u1").tofile(path + ".todo")
        open(path + ".enter", "wb").close()
        if self.plugin:   # (as recomp._init: a plugin's C has no register cache, and hands its flags on)
            lift.REGCACHE = False
            os.environ["SSBU_FLAGS_XFER"] = "1"
        try:
            lifter = Lifter(code.tobytes()[:len(self.img)], *self.lift_as[0], **self.lift_as[1])
        finally:
            if self.plugin:
                del os.environ["SSBU_FLAGS_XFER"]
        base, files, size = self.base, [[]], 0
        for (a, z), t in zip(self.funcs, todo):
            if size > 6000:
                files.append([])
                size = 0
            name = f"void f_{base + a:x}(Cpu *c)"
            if not t:
                files[-1].append((set(), f"void g_{base + a:x}(Cpu *c) {{ (void)c; }}\n"))
                continue
            text, _why, callees = lifter.lift_function(a, z)
            assert text.count(name) == 1, text[:200]
            text = text.replace(name, name.replace("f_", "g_"))
            if arg("--fault"):
                head, sep, body = text.partition("\n    V128 ")
                body = re.sub({"store": r"c->v\[(\d+)\] = v_\1; ", "load": r"(?<!V128 )\bv_(\d+) = c->v\[\1\]; "}[arg("--fault")], "", body, count=1)
                text = head + sep + body
            files[-1].append((callees | {a}, text))
            size += z // 4
        src = []
        for n, some in enumerate(files):
            src.append(os.path.join(self.work, f"clang{n:03d}.c"))
            write(src[-1], '#include "recomp.h"\n' + vcache.PRELUDE + "".join(f"GuestFn f_{base + c:x};\n" for c in sorted(set().union(*(c for c, _t in some)))) + "\n".join(t for _c, t in some))
        objects = cc.compile_many(src, self.jobs, "/" + arg("--level", "O2"))
        cc.link([lib["harness"], *self.objects, *lib["objects"], *objects], exe, ["/OPT:NOREF", "/HIGHENTROPYVA"])
        return exe, path

    def globals(self):
        """The module's image with pointers in nearly all the empty words of its data: a pointer the game sets up at run time is
        zero in the file, and every run ended at the first use of one."""
        path = os.path.join(self.work, "image.bin")
        raw = np.fromfile(self.image, "u1")
        a = (self.data + 7) // 8
        x = raw[:len(raw) // 8 * 8].view("<u8")
        at = a + np.nonzero(x[a:] == 0)[0]
        h = np.random.default_rng(7).integers(0, 1 << 40, len(at), dtype="u8")
        some = np.where(h % 16 < 13, 0x7D00000000 + (h >> 8 & 0x3FFF8), np.where(h % 16 < 15, h >> 8 & 7, 0))
        x[at] = some
        raw.tofile(path)
        return path

    def turn(self, turned, on=False):
        """The guest code with these branches the other way round. (on: and a nop for each instruction the lifter does not know,
        so that runs get to what is behind it)"""
        code, bcond = self.words.copy(), (self.words & 0xFF000010) == 0x54000000
        code[turned & bcond] ^= 1
        code[turned & ~bcond] ^= 1 << 24
        if on:
            at = np.nonzero((self.words & 0x3B000000) == 0x18000000)[0]   # (not a word that is data: occ takes a literal from this copy)
            off = ((self.words[at].astype("i8") >> 5 & 0x7FFFF) ^ 0x40000) - 0x40000
            data = np.zeros(len(code) + 1, bool)
            for k in range(4):
                data[np.clip(at + off + k, 0, len(code))] = True
            code[self.unknown & ~data[:-1]] = 0xD503201F
        return code

    def replay(self, lib, kept, times=6):
        """Each difference kept (and each run where the reference did not repeat itself), again: the same function, state and
        turned branches, alone, in a fresh process each time. All go to differences.json, with what came of it."""
        def save():
            with open(os.path.join(self.work, "differences.json"), "w") as f:
                json.dump(kept, f, indent=1)
        save()
        times_of = {}
        for d in kept:
            if "again" in d or "--noreplay" in sys.argv:   # (an earlier run's)
                continue
            times_of[d["address"]] = times_of.get(d["address"], 0) + 1
            if times_of[d["address"]] > 3:   # (three of a function)
                continue
            a = int(d["address"], 16) - self.base
            k = next(i for i, f in enumerate(self.funcs) if f[0] == a)
            turned, todo = np.zeros(len(self.words), bool), np.zeros(len(self.funcs), bool)
            turned[np.array(d["turned"], "i8") // 4] = True
            todo[k] = True
            exe, path = self.build(lib, self.turn(turned, d.get("on")), todo, [x // 4 for x in d["enter"]])
            out, d["again"] = os.path.join(self.work, "cov.replay"), []
            os.environ.pop("OCCSWEEP_POINTERS", None) if not d.get("pointers") else os.environ.__setitem__("OCCSWEEP_POINTERS", "1")
            for _ in range(times):
                q = subprocess.run([exe, self.filled if d.get("globals") else self.image, f"{self.base:x}", self.work, str(k), str(k + 1), str(max(17, d["state"] + 1)), str(d["seed"]), path, str(int(self.plugin)), out],
                                   capture_output=True, text=True, env=nans(d["round"]))
                hit = [ln.split()[0] for ln in q.stdout.splitlines() if ln.startswith(("DIFF", "ONCE", "SELF")) and int(ln.split()[2]) == d["state"]]
                d["again"].append(hit[0] if hit else "same" if not q.returncode else hex(q.returncode & 0xFFFFFFFF))
            print(f"   replay {d['kind']} {d['address']} round {d['round']} state {d['state']}: {d['again']}", flush=True)
        save()

    def go(self, exe, path, image, todo, enter, turned, states, seed, r, diffs, kept, runs):
        """One round's runs. (what they went over and agreed on, the functions a process ended in)"""
        func, order = self.func, (np.array([a // 4 for a, _z in self.funcs]), np.array([z // 4 for _a, z in self.funcs]))
        entered = np.bincount(func[enter], minlength=len(self.funcs)) if len(enter) else np.zeros(len(self.funcs), "i8")
        size = np.where(todo, order[1] + 40 + 200 * entered, 0).cumsum()
        cuts = np.unique(np.searchsorted(size, np.linspace(0, size[-1], min(self.jobs * 6, self.jobs + int(todo.sum()) // 60) + 1)[1:-1]))
        parts = list(zip([0, *cuts.tolist()], [*cuts.tolist(), len(self.funcs)]))
        fresh = np.zeros(len(self.words), "u1")

        def part(p):
            a, b = p
            while a < b:
                out = os.path.join(self.work, f"cov{p[0]}.bin")
                for t in range(30):   # (now and then Windows has put something of its own where the image or the heap must go: it ends before any function)
                    with open(out + ".at", "w") as err:
                        q = subprocess.run([exe, image, f"{self.base:x}", self.work, str(a), str(b), str(states), str(seed), path, str(int(self.plugin)), out],
                                           stdout=subprocess.PIPE, stderr=err, text=True, env=nans(r))
                    if os.path.exists(out):
                        break
                    self.false_starts += 1
                    time.sleep(0.02 * t)
                else:   # (never began: nothing of this range is tested, so the round does not count)
                    self.holes.append((r, a, b, q.returncode & 0xFFFFFFFF, open(out + ".at").read().strip()[-80:]))
                    print(f"  NOT TESTED: {self.name} round {r} functions {a} to {b}: the program ended with {q.returncode & 0xFFFFFFFF:#x} before its first function, 30 times ({self.holes[-1][4]})", flush=True)
                    return
                for line in q.stdout.splitlines():
                    if line.startswith(("trap", "call ", " x0")):
                        print("    " + line[:200])
                    elif line.startswith(("DIFF", "ONCE", "SELF")):
                        what, _k, state, addr = line.split()[:4]
                        a_ = int(addr, 16) - self.base
                        z_ = dict(self.funcs)[a_]
                        forced = (np.nonzero(turned[a_ // 4:(a_ + z_) // 4])[0] * 4 + a_).tolist()
                        kept.append({"module": self.name, "address": addr, "kind": what, "round": r, "globals": image != self.image, "on": self.on, "pointers": "OCCSWEEP_POINTERS" in os.environ, "state": int(state), "seed": seed, "turned": forced,
                                     "enter": [int(x) * 4 for x in enter if a_ <= x * 4 < a_ + z_] if len(enter) else [], "line": line})
                        if what != "SELF":
                            diffs.setdefault(int(addr, 16), f"round {r}: {line}")
                    elif line.startswith("RUNS"):
                        runs[:] += [int(x) for x in line.split()[1::2]]
                data, at = np.fromfile(out, "u1"), 0
                stop = b
                if q.returncode:   # (it ended: a stray write into the program itself; on with the one after it)
                    last = open(out + ".at").read().split()
                    stop = int(last[-1]) if last and last[-1].isdigit() else a
                    ended.append((self.funcs[stop][0] + self.base, q.returncode & 0xFFFFFFFF))
                    diffs.setdefault(self.funcs[stop][0] + self.base, f"round {r}: {self.funcs[stop][0] + self.base:x}: the program ended with {q.returncode & 0xFFFFFFFF:#x}")
                for k in range(a, stop):
                    s, n = order[0][k], order[1][k]
                    if at + n > len(data):
                        self.holes.append((r, k, stop, q.returncode & 0xFFFFFFFF, "a short record"))
                        print(f"  NOT TESTED: {self.name} round {r} functions {k} to {stop}: the record is short ({len(data)} bytes, exit code {q.returncode & 0xFFFFFFFF:#x})", flush=True)
                        break
                    fresh[s:s + n] |= data[at:at + n]
                    at += n
                os.remove(out)
                a = stop + 1 if q.returncode else b
        ended = []
        with ThreadPoolExecutor(self.jobs) as pool:
            list(pool.map(part, parts))
        return fresh, ended

    def run(self, lib, rounds, states, seed):
        w, t0 = self.words, time.time()
        cond = self.inside & (((w & 0x7E000000) == 0x34000000) | ((w & 0x7E000000) == 0x36000000) | (((w & 0xFF000010) == 0x54000000) & ((w & 15) < 14)))
        anywhere, got, turned = np.zeros(len(w), "u1"), np.zeros(len(w), "u1"), np.zeros(len(w), bool)
        diffs, runs, kept, first = {}, np.zeros(6, "i8"), [], 0
        history, met, func = np.zeros(len(w), "u8"), np.zeros(len(w), "u1"), self.func
        turning, starts = int(arg("--turning", "6")), np.array([a // 4 for a, _z in self.funcs])
        order = np.array([a // 4 for a, _z in self.funcs]), np.array([z // 4 for _a, z in self.funcs])
        done = np.isin(order[0] * 4, np.array(self.done))
        state, self.filled = os.path.join(self.work, "state.npz"), self.globals()
        if "--resume" in sys.argv and os.path.exists(state):
            with np.load(state) as state_file:   # (closed again: Windows does not replace an open file)
                old = dict(state_file)
            if len(old["got"]) != len(w) or int(old["seed"]) != seed:
                raise SystemExit(f"{state}: another module's or seed's")
            got, anywhere, history, met, runs, first = old["got"], old["anywhere"], old["history"], old["met"], old["runs"], int(old["round"])
            if os.path.exists(os.path.join(self.work, "differences.json")):
                kept = json.load(open(os.path.join(self.work, "differences.json")))
                diffs = {int(d["address"], 16): f"round {d['round']}: {d['line']}" for d in kept if d["kind"] != "SELF"}
        for r in range(first, rounds):
            if time.time() - START > 60 * float(arg("--minutes", "1e9")):
                break
            rng = np.random.default_rng((seed, r))
            strong = got | got >> 4 if r < turning + 4 else got & 15   # (later: what no run to the end of the function has been over)
            full = (strong & 1 > 0) & (~cond | ((strong & 6) == 6))
            unfull = self.inside & ~full
            need = np.concatenate([[0], np.cumsum(unfull)])
            todo = done & (need[order[0] + order[1]] > need[order[0]])
            if not todo.any():   # (every instruction and both ways of every branch: nothing is left to do)
                self.over = True
                break
            enter = ()
            if r >= turning:   # starts at blocks not done with and at those before them, and the ways not seen
                turned = cond & (strong & 1 > 0) & ((strong & 6) != 6) & (rng.random(len(w)) < 0.5)
                turned |= cond & (strong & 1 == 0) & (rng.random(len(w)) < 0.3)
                wanted = np.zeros(len(self.leader) + 1, bool)
                wanted[self.block[unfull]] = True
                before = wanted.copy()
                before[:-1] |= wanted[1:]
                before[self.block[self.arcs[0]]] |= wanted[self.block[self.arcs[1]]]
                pick = before[:-1] & (rng.random(len(self.leader)) < (0.3, 0.12, 0.5, 0.05)[r % 4])
                enter = self.leader[pick]
                enter = enter[self.inside[enter] & ~np.isin(enter, starts) & (func[enter] >= 0)]
                enter = enter[todo[func[enter]]]
            elif r:
                one_way = cond & (strong & 1 > 0) & ((strong & 6) != 6)
                at = np.nonzero(one_way)[0]
                at = at[np.lexsort((rng.random(len(at)), func[at]))]
                pick = at[np.concatenate([[True], func[at][1:] != func[at][:-1]])] if len(at) else at   # (one a function)
                when = np.zeros(len(self.funcs), "u1")
                when[func[pick]] = met[pick]
                turned = cond & ((history >> when[func].astype("u8")) & 1 > 0)
                turned[pick] ^= True
                turned ^= one_way & (rng.random(len(w)) < (0.0, 0.15, 0.04, 0.4)[r % 4])   # (and some more: a long function has hundreds)
            history |= turned.astype("u8") << np.uint64(r)
            exe, path = self.build(lib, self.turn(turned), todo, enter)
            image = self.filled if (r >= turning and r & 2 if CLANG is None else r & 1) else self.image
            fresh, ended = self.go(exe, path, image, todo, enter, turned, states, seed, r, diffs, kept, runs)
            if self.holes:   # (state.npz is as before this round: --resume does it again, the same)
                break
            met[((fresh | fresh >> 4) & 1 > 0) & ((got | got >> 4) & 1 == 0)] = r
            anywhere |= fresh
            if "--keep-rounds" in sys.argv:   # (for occways.py: the code of this round, and what its agreeing runs went over)
                at = np.nonzero(fresh)[0]
                np.savez_compressed(os.path.join(self.work, f"round{r}.npz"), at=at.astype("u4"), mark=fresh[at], enter=np.asarray(enter, "u4"),
                                    turned=np.nonzero(turned)[0].astype("u4"), seed=seed)
            if len(enter):   # (the block a run started in)
                own = np.zeros(len(self.leader), bool)
                own[self.block[enter]] = True
                fresh[own[self.block]] = 0
            got |= fresh
            np.savez(state[:-4] + ".new.npz", got=got, anywhere=anywhere, history=history, met=met, runs=runs, round=r + 1, seed=seed)
            os.replace(state[:-4] + ".new.npz", state)   # (ended while it writes: the round before stays whole)
            strong = got | got >> 4
            ways = cond & (strong & 1 > 0)
            line = (f"  round {r}: {int(todo.sum()):,} functions; {len(enter):,} entries; so far {100 * (strong[self.inside] & 1).mean():.2f} % of instructions "
                    f"({100 * (((anywhere | anywhere >> 4)[self.inside] & 1) > 0).mean():.2f} % with the blocks started in), "
                    f"{50 * (((strong[cond] >> 1) & 1).mean() + ((strong[cond] >> 2) & 1).mean()):.2f} % of branch ways (to the end of a run {100 * (got[self.inside] & 1).mean():.2f}, {50 * ((got[cond] >> 1 & 1).mean() + (got[cond] >> 2 & 1).mean()):.2f}); {len(diffs)} functions differ; {time.time() - t0:.0f} s"
                    + (f"; ended {len(ended)}: {[(hex(a), hex(c)) for a, c in ended[:3]]}" if ended else ""))
            print(line, flush=True)
        ran = np.concatenate([[0], np.cumsum(((got | got >> 4) & 1) > 0)])
        never = [a for (a, z), d in zip(self.funcs, done) if d and ran[(a + z) // 4] == ran[a // 4]]
        self.replay(lib, kept)
        ctypes.memmove(self.module.img, self.img, len(self.img))
        return diffs, runs, got, cond, never


def main():
    dump, work = sys.argv[1], arg("--work")
    jobs, rounds, states, seed = int(arg("--jobs", "12")), int(arg("--rounds", "8")), int(arg("--states", "16")), int(arg("--seed", "1"))
    if CLANG is not None:
        rounds = min(rounds, int(arg("--turning", "6")))   # (from there on runs start in the middle)
    if rounds > 64:
        raise SystemExit("--rounds: 64 at most")
    if arg("--source"):
        occ_opt.SOURCE = arg("--source")
    import occcases
    with open(occ_opt.SOURCE, encoding="utf-8") as f:   # (occcases.py ROOM)
        text = occcases.roomy(f.read())
    os.makedirs(work, exist_ok=True)
    occ_opt.SOURCE = os.path.join(os.path.abspath(work), "occ_opt_roomy.c")
    with open(occ_opt.SOURCE, "w", encoding="utf-8") as f:
        f.write(text)
    import recomp
    from occtest import nro_base
    paths = [os.path.join(dump, "exefs", n) for n in ("main", "subsdk0", "sdk")] + sorted(glob.glob(os.path.join(dump, "nro", "*.nro")))
    want = set(arg("--modules", "all").split(","))
    paths = [p for p in paths if "all" in want or os.path.basename(p).removesuffix(".nro") in want or os.path.basename(p).removesuffix(".nro").removeprefix("lua2cpp_") in want
             or ("scripts" in want and "lua2cpp_" in p)]
    os.makedirs(os.path.join(work, "lib"), exist_ok=True)
    lib = {"dir": os.path.join(work, "lib"), "n": 0, "objects": [], "harness": os.path.join(work, "occsweep.obj")}
    if SYSV:
        abi_header(os.path.join(os.path.abspath(work), "abi"))
    for flags in (cc.CFLAGS, cc.GAME_CFLAGS):
        flags[1:1] = ["/I", HERE, *(["/DOCC_SYSV"] if SYSV else []), *cc.STORE_MARKS]
    cc.compile_one(os.path.join(HERE, "occsweep.c"), lib["harness"])
    with open(lib["harness"], "rb") as f:
        judged = b"no mark for the write at" in f.read()
    if judged != marks.on():   # (code with marks and nobody who looks at them would pass as good)
        raise SystemExit("the code under test sets marks, and occsweep.c was compiled without its check of them" if marks.on() else
                         "occsweep.c checks marks that the code under test does not set")
    print("the marks of the stores: " + ("judged" if judged else "none set, none judged (SSBU_STORE_MARKS=0)"), flush=True)
    seen, unfinished, bad, holes, t0, sums = set(), [], 0, 0, time.time(), np.zeros(8, "i8")
    for p in paths:
        name, base = os.path.basename(p).removesuffix(".nro"), 0
        base = recomp.MODULES.get(name) or nro_base(p)
        s = Sweep(p, os.path.join(dump, "modules", name + ".reloc.bin"), base, work, seen, jobs)
        if not s.funcs:
            continue
        summary = os.path.join(s.work, "summary.json")
        if "--resume" in sys.argv and os.path.exists(summary):
            old = json.load(open(summary))
            if old["rounds"] >= rounds:
                sums += old["sums"]
                bad += old["sums"][7]
                continue
        if time.time() - START > 60 * float(arg("--minutes", "1e9")):
            print(f"== {name}: not begun, no time", flush=True)
            unfinished.append(name)
            continue
        stats = s.prepare(lib)
        print(f"== {name}: {s.total:,} functions, {len(s.funcs):,} to run ({len(s.left)} left to clang{', a plugin' if s.plugin else ''}), {stats['insns']:,} instructions, "
              f"{len(templates):,} statements; {time.time() - t0:.0f} s", flush=True)
        diffs, runs, got, cond, never = s.run(lib, rounds, states, seed)
        strong = got | got >> 4
        mine = [len(s.done), int(s.inside.sum()), int((strong[s.inside] & 1).sum()), int((got[s.inside] & 1).sum()), 2 * int(cond.sum()),
                 int((strong[cond] >> 1 & 1).sum() + (strong[cond] >> 2 & 1).sum()), len(never), len(diffs)]
        sums += mine
        holes += len(s.holes)
        state = os.path.join(s.work, "state.npz")
        reached = 0
        if os.path.exists(state):
            with np.load(state) as state_file:
                reached = int(state_file["round"])
        if reached >= rounds or s.over:
            with open(summary, "w") as f:
                json.dump({"rounds": rounds, "sums": mine}, f)
        else:
            unfinished.append(f"{name} after round {reached}")
        print(f"   {runs[0]:,} runs: agreed to the end {runs[1]:,}, to the same bad access {runs[2]:,}, no verdict {runs[3]:,}, differ {runs[4]:,}, own memory {runs[5]:,}; "
              f"functions no run went into {len(never)}: {[hex(base + a) for a in never[:4]]}"
              + (f"; false starts {s.false_starts}" if s.false_starts else ""), flush=True)
        for a, line in sorted(diffs.items())[:int(arg("--show", "12"))]:
            print("   " + line[:420], flush=True)
        bad += len(diffs)
    if sums[1]:
        print(f"TOTAL {sums[0]:,} functions, {sums[1]:,} instructions: run {100 * sums[2] / sums[1]:.2f} % (to the end of an agreeing run {100 * sums[3] / sums[1]:.2f} %), "
              f"branch ways {100 * sums[5] / max(1, sums[4]):.2f} %; never entered {sums[6]:,}; DIFFERENT {sums[7]:,} functions; {time.time() - t0:.0f} s")
    if unfinished:
        print(f"NOT FINISHED ({len(unfinished)}): {', '.join(unfinished[:8])}")
    if holes:
        print(f"NOT TESTED: {holes} ranges (above)")
    return 1 if bad or holes or unfinished else 0


if __name__ == "__main__":
    sys.exit(main())
