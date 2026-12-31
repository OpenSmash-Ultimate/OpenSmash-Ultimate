"""Our own macOS compiler (tools/mac/occ_arm.c) against the lifter's C, function by function, from made-up states.

  occarm.py corpus|words|mix|pads|plugin [--seed N] [--count N] [--size N] [--states N] [--each N] [--fault N] [--level -O0|-O2]
            [--today] [--work DIR]
  occarm.py faults            every planted mistake (occ_arm.c FAULT): each must be found
  occarm.py show <sample's folder> <function address> [state]     one function's differences

The reference is the lifter's C as it is written, statement by statement: no register cache, clang -O0 (--level: another),
with Arm's NaNs checked everywhere (RT_EXACT_NAN=1). --today: as the macOS build compiles it today instead (-O2 and the
build's flags, the register cache, NaNs left to the instructions).

Each function runs from its start (--states) and from each of its blocks (--each: the context holds the state there), and
only runs that came to the function's end count: the instructions those ran through are the ones compared. What is never
reached is listed: a function of the game with such an instruction stays on clang."""
import json
import os
import re
import struct
import subprocess
import sys
import time
from collections import Counter
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
os.environ["SSBU_NAN_OPS"] = "0"   # (the reference: the shared lifter's own C)
import occarm_programs as programs  # noqa: E402  (tools/, tools/mac and tools/dev on the path)
import lift  # noqa: E402
import nan_ops  # noqa: E402
import occ_arm  # noqa: E402
import toolchain as tc  # noqa: E402
from a64 import Unsupported  # noqa: E402
from lift import ANY_SP  # noqa: E402

ROOT = programs.ROOT
WORK = os.environ.get("OCCARM_WORK") or os.path.join(ROOT, "build", "occ", "compare")
PARTS = max(2, (os.cpu_count() or 4) // 2)
PRELUDE = """#include "recomp.h"
#ifdef __cplusplus
extern "C" {
#endif
extern u32 enter_, steps_, ran_n, budget_, *ran_list; extern unsigned char *ran_; void too_long(void); void occ_stopped(Cpu *, u64, u64);
#define E_STOP(k) if (--budget_ == 0) occ_stopped(c, (u64)(nf << 31 | zf << 30 | cf << 29 | vf << 28), k)
#define S_(k) do { if (!ran_[k]) { ran_[k] = 1; ran_list[ran_n++] = k; } if (++steps_ > 200000) too_long(); } while (0)
#ifdef __cplusplus
}
#endif
"""
FAULTS = {1: "a callee-saved register is not written back before a call", 2: "an address kept after its register changed",
          3: "a register changed in one block is right in the context in the next", 4: "the flags at the entry are not zero",
          5: "a call counts as writing back every register", 6: "the return address", 7: "SP not at hand at a landing pad",
          8: "a piece of a constant", 9: "a pair's writeback", 10: "SP's writeback not in the context",
          11: "a register out of two loaded, both without a host register", 12: "a jump table's empty place",
          13: "a far conditional jump's condition", 14: "cbz looks at half the register", 15: "ldrsw of a constant: the sign",
          16: "adrp from the instruction, not its page", 17: "vector registers not read back after a call",
          18: "a vector register written in part, not read first", 19: "stxr always stores", 20: "dc zva clears 48 bytes",
          21: "the host's d8 and d9 not kept", 22: "FPCR and FPSR swapped on a write", 23: "a landing pad that sets its own SP",
          24: "the registers a runtime call destroys not read back", 25: "a trap's address", 26: "SP read as a host address",
          27: "clrex does nothing", 28: "blr x30", 29: "an index register's extension", 30: "a system call's number",
          31: "a return without x19-x28", 32: "a register the next block wants in the context is not", 33: "a landing pad's address",
          34: "x19-x28 not read back after a hooked call", 35: "arithmetic on a constant", 36: "a register without a host register not stored", 37: "a store-exclusive narrower than its load compares the whole of what was loaded",
          38: "the flags not put back after a call", 39: "the flags not put back at a landing pad",
          40: "a plugin's flags not handed on", 41: "a plugin's flags not taken back"}


def write(path, text):
    if not os.path.exists(path) or open(path).read() != text:
        with open(path, "w") as f:
            f.write(text)


def compile_one(src, flags):
    """src's object, unless a newer one is there compiled with the same flags."""
    obj, said = os.path.splitext(src)[0] + ".o", " ".join(flags)
    if os.path.exists(obj) and os.path.getmtime(obj) >= os.path.getmtime(src) and os.path.exists(obj + ".how") and open(obj + ".how").read() == said:
        return obj
    r = subprocess.run([tc.CLANG, *flags, *(["-fcxx-exceptions", "-fexceptions"] if src.endswith(".cpp") else []), "-c", src, "-o", obj],
                       capture_output=True, text=True)
    if r.returncode:
        raise SystemExit(f"{src}:\n{r.stderr[:4000]}")
    write(obj + ".how", said)
    return obj


class Reference(lift.Lifter):
    """The lifter, each statement marked with its instruction's place among all (S_), and a way in at the blocks (E_)."""
    first, ways = 0, ()

    def insn(self, w, pc):
        try:
            text, falls = super().insn(w, pc)
        except Unsupported:   # (as lift_function has it)
            text, falls = f'rt_trap(c, {lift.const(self.base + pc)}, "unsupported");', True
        k = self.first + self.i
        return (f"E_{k}:; E_STOP({self.i}); " if k in self.ways else "") + f"S_({k}); {text}", falls


def reference(sample, done, ways, today, exact=None):
    """[(offset, its C, its callees)], g_<address> each. ways: {offset: [instruction]}."""
    lift.REGCACHE, lift.VCACHE, lift.ICACHE = today and not sample.xfer, False, False
    L = sample.lifter(Reference)
    out, first = [], 0
    for a, size in done:
        L.first, L.ways = first, set() if today else {first + q for q in ways[a]}
        try:
            if today:
                code, _why, callees = lift.Lifter.lift_function(Plain(L, exact), a, size)
            else:
                code, _why, callees = L.lift_function(a, size)
        finally:
            first += size // 4
        code = re.sub(r"(?m)^void f_([0-9a-f]+)\(Cpu \*c\)", r"void g_\1(Cpu *c)", code)
        if not today:
            head, rest = code.split("\n", 2)[:2], code.split("\n", 2)[2]
            jump = " ".join(f"case {k}: goto E_{k};" for k in sorted(L.ways))
            code = "\n".join(head + [f"    if (enter_ != ~0u) {{ {lift.FLAGS_IN} {f'if (enter_ != {first - size // 4}) ' if L.xfer else ''}c->fpsr &= 0x0FFFFFFFu; switch (enter_) {{ {jump} }} }}", rest])
        out.append((a, code, callees))
    return out


def Plain(L, exact=None):
    """exact: a name of nan_ops.SETS, those instructions as themselves."""
    p = (nan_ops.patch(lift.Lifter, nan_ops.SETS[exact]) if exact in nan_ops.SETS else lift.Lifter)(L.img, L.entries, L.base, pads=L.pads, exact_callees=L.exact_callees, exact_callers=L.exact_callers)
    p.xfer = L.xfer
    return p


def bases(words):
    m = 0
    for w in words:
        if w >> 25 & 5 == 4 and w >> 5 & 31 != 31 and (w >> 27 & 7 != 3 or w >> 24 & 3):
            m |= 1 << (w >> 5 & 31)
    return m


def wants(words):
    """(registers a block takes addresses from, registers it adds to them), before it writes them: found backwards through
    its additions and copies. Only a hint for the states (occarm.c begin)."""
    ptr = small = 0
    for w in reversed(words):
        d, n, m = w & 31, w >> 5 & 31, w >> 16 & 31
        was_ptr, was_small = ptr >> d & 1, small >> d & 1
        for r in lift.gpr_defs(w):
            ptr, small = ptr & ~(1 << r), small & ~(1 << r)
        if w >> 25 & 5 == 4 and (w >> 27 & 7 != 3 or w >> 24 & 3):
            ptr |= 1 << n
            if w >> 27 & 7 == 7 and not w >> 24 & 1 and w >> 21 & 1 and w >> 10 & 3 == 2:
                small |= 1 << m
        elif w >> 23 & 0x3F == 0x22 and w >> 31:            # add, sub immediate
            ptr, small = ptr | was_ptr << n, small | was_small << n
        elif w >> 24 & 0x1F == 0x0B and w >> 31 and (was_ptr or was_small):   # add, sub of registers
            ptr, small = ptr | was_ptr << n, small | 1 << m | was_small << n
        elif w & 0x7FE0FFE0 == 0x2A0003E0:                  # mov
            ptr, small = ptr | was_ptr << m, small | was_small << m
    return ptr & 0x7FFFFFFF & ~(1 << 29), small & 0x7FFFFFFF & ~ptr & ~(1 << 29)


def build(sample, work, fault=0, level="-O0", today=False, per=20000, stops=False, exact=None):
    """The program that compares, and what it is about: {"exe", "done": [(offset, size)], "left": {offset: why}, ...}."""
    was_marks = os.environ.pop("SSBU_STORE_MARKS", None)   # (occarm.c does not map the mark table)
    os.environ["SSBU_STORE_MARKS"] = "0"
    try:
        return _build(sample, work, fault, level, today, per, stops, exact)
    finally:
        if was_marks is None:
            os.environ.pop("SSBU_STORE_MARKS", None)
        else:
            os.environ["SSBU_STORE_MARKS"] = was_marks


def _build(sample, work, fault=0, level="-O0", today=False, per=20000, stops=False, exact=None):
    os.makedirs(work, exist_ok=True)
    img, L, BASE = sample.img, sample.lifter(), sample.base
    with open(os.path.join(work, "image.bin"), "wb") as f:
        f.write(sample.memory)
    defined = sample.defined
    module, ours = occ_arm.Module(L, sample.funcs, defined, test=True), os.path.join(work, f"ours{'s' * stops}{fault or ''}.o")
    t0 = time.time()
    some, left, _missing, stats = module.compile(ours, "h_", fault, stops)
    took, some = time.time() - t0, set(some)
    done = [f for f in sample.funcs if f[0] in some]
    ways, at, firsts, first = {a: [] for a, _ in done}, {}, {}, 0
    for i, q, *rest in module.ways:
        ways[sample.funcs[i][0]].append(q)
        at[sample.funcs[i][0], q] = rest
    for a, size in done:
        firsts[a], first = first, first + size // 4
    flags = ["-target", "arm64-apple-macos14", "-isysroot", tc.SDK, "-w", "-I", tc.RUNTIME, "-fno-strict-aliasing", "-ffp-contract=off"]
    flags += ["-mcpu=apple-m1", "-O2", *(["-DRT_EXACT_NAN=1"] if exact == "checked" or "--exact-nan" in sys.argv else [])] if today else [level, "-DRT_EXACT_NAN=1"]
    files, chunk, count, called = [], [], 0, set()
    parts = []
    for x, (a, size) in zip(reference(sample, done, ways, today, exact), done):
        if chunk and count + size // 4 > per:
            parts.append(chunk)
            chunk, count = [], 0
        chunk.append(x)
        count += size // 4
    parts.append(chunk)
    for n, chunk in enumerate(parts):
        ext = set().union(*[x[2] for x in chunk])
        called |= ext
        cxx = any("__try" in x[1] for x in chunk)
        decl = "".join(f"GuestFn f_{BASE + a:x};\n" for a in sorted(ext)) + "".join(f"GuestFn g_{BASE + x[0]:x};\n" for x in chunk)
        path = os.path.join(work, f"g{n}{'t' if today else ''}." + ("cpp" if cxx else "c"))
        write(path, PRELUDE + (f'extern "C" {{\n{decl}}}\n' if cxx else decl) + "\n".join(x[1] for x in chunk) + "\n")
        files.append((path, flags))
    nm = subprocess.run([tc.NM, "-u", ours], capture_output=True, text=True).stdout
    called |= {int(x, 16) - BASE for x in re.findall(r"\b_f_([0-9a-f]+)", nm)}
    write(os.path.join(work, "stubs.s"), ".text\n" + "".join(
        f".globl _f_{v:x}\n.p2align 2\n_f_{v:x}:\nmovz x1, #{v & 0xFFFF}\nmovk x1, #{v >> 16 & 0xFFFF}, lsl #16\nmovk x1, #{v >> 32}, lsl #32\nb _stub_named\n"
        for v in (BASE + a for a in sorted(called))))
    rows, table, sites, n = [], [], [], 0
    for a, size in done:
        mine = []
        if a in L.pads:   # (each call and where the lifter's C lands from it)
            L.fstart, L.fend, L.sites, L._pad_at = a, a + size, L.pads[a], None
            for i, w in enumerate(struct.unpack_from(f"<{size // 4}I", img, a)):
                hit = L.pad_at(a + 4 * i) if w >> 26 == 0x25 or w & 0xFFFFFC1F == 0xD63F0000 else None
                if hit:
                    mine.append(f"{{0x{BASE + a + 4 * i + 4:x}ull, 0x{BASE + hit[1]:x}ull}}")
        lps = sorted({x[2] & ~ANY_SP for x in L.pads.get(a, [])})[:8]
        rows.append(f"{{0x{BASE + a:x}ull, g_{BASE + a:x}, h_{BASE + a:x}, {int(a in L.pads)}, {int(a in L.exact_callers or L.xfer)}, "
                    f"{bases(struct.unpack_from(f'<{size // 4}I', img, a))}u, {firsts[a]}, {size // 4}, {n}, {0 if today else len(ways[a])}, {len(sites)}, {len(mine)}, "
                    f"{len(lps)}, {{{', '.join(f'0x{BASE + x:x}ull' for x in lps) or 0}}}}},\n")
        sites += mine
        if not today:
            ws = struct.unpack_from(f"<{size // 4}I", img, a)
            for q, end in zip(ways[a], ways[a][1:] + [size // 4]):
                table.append("{%s}" % ", ".join(f"{x}u" for x in (firsts[a] + q, *at[a, q], *wants(ws[q:end]))))
            n += len(ways[a])
    exacts = sorted(L.exact_callees)
    write(os.path.join(work, f"rows{'s' * stops}{fault or ''}{'t' if today else ''}.c"), '#include "recomp.h"\ntypedef struct { u32 k, at, x, v, fl, ptr, small; } Way;\n'
          "typedef struct { u64 addr; GuestFn *g, *h; int careful, exact; u32 bases, first, n, way, nway, site, nsite, nlp; u64 lp[8]; } Row; typedef struct { u64 ret, lp; } Site;\n"
          + "".join(f"GuestFn g_{BASE + a:x}, h_{BASE + a:x};\n" for a, _ in done)
          + f'const u64 IMG_BASE = {BASE}ull; const char *IMG_PATH = "{work}/image.bin"; const u32 nrows = {len(done)}, ninsns = {first};\n'
          + f"const u64 exacts[] = {{{', '.join(f'0x{BASE + a:x}ull' for a in exacts) or 0}}}; const u32 nexacts = {len(exacts)}, stops = {int(stops)}, today = {int(today)};\n"
          + f"const Site sites[] = {{{', '.join(sites) or '{0}'}}};\n" + f"const Way ways[] = {{{', '.join(table) or '{0}'}}};\nconst Row rows[] = {{\n" + "".join(rows) + "};\n")
    own = flags[:flags.index("-fno-strict-aliasing") + 1] + ["-O2"]
    for name in ("occarm.c", "occarm_eh.cpp", "occ_landed.cpp"):   # (copies, so that each sample's objects are its own)
        with open(os.path.join(os.path.join(programs.TOOLS, "mac") if name == "occ_landed.cpp" else HERE, name)) as f:
            write(os.path.join(work, name), f.read())
        files.append((os.path.join(work, name), own))
    files += [(os.path.join(work, f"rows{'s' * stops}{fault or ''}{'t' if today else ''}.c"), own), (os.path.join(work, "stubs.s"), own[:4])]
    with ThreadPoolExecutor(PARTS) as pool:
        objs = list(pool.map(lambda j: compile_one(*j), files))
    exe = os.path.join(work, f"compare{'s' * stops}{fault or ''}{'t' if today else ''}")
    r = subprocess.run([tc.CLANG, *flags[:4], *objs, ours, "-lc++", "-o", exe], capture_output=True, text=True)
    if r.returncode:
        raise SystemExit(r.stderr[:4000])
    return {"exe": exe, "done": done, "left": left, "stats": stats, "took": took, "sample": sample, "firsts": firsts}


def run(b, states, each, marks=None):
    """marks: go on from them, only where nothing was compared to the function's end yet, in up to that many new states.
    (totals: Counter, how the runs ended: Counter, the first differences, for each instruction whether it was compared)"""
    exe, env = b["exe"], dict(os.environ)
    if marks:
        env["MORE"] = f"{exe}.more"
        with open(env["MORE"], "wb") as f:
            f.write(marks)
    ps = [subprocess.Popen([exe, str(states), str(each), str(i), str(PARTS), f"{exe}.{i}.marks"], stdout=subprocess.PIPE, text=True, env=env)
          for i in range(PARTS)]
    total, how, lines, marks = Counter(), Counter(), [], None
    for i, p in enumerate(ps):
        out = p.communicate()[0].splitlines()
        if p.returncode or not out or not out[-1].startswith("SUM"):
            raise SystemExit(f"{exe}: part {i} stopped with {p.returncode}: {out[-3:]}")
        lines += out[:-1]
        total.update({k: int(v) for k, v in re.findall(r"(\w+) (\d+)", out[-1].split(" threw ")[0])})
        total.update(threw=int(re.search(r"threw (\d+)", out[-1]).group(1)))
        how.update({k: int(v) for k, v in re.findall(r"(\w+/\w+) (\d+)", out[-1])})
        with open(f"{exe}.{i}.marks", "rb") as f:
            data = f.read()
        os.remove(f"{exe}.{i}.marks")
        marks = data if marks is None else bytes(x | y for x, y in zip(marks, data))
    return total, how, lines, marks


def merge(x, y):
    return x[0] + y[0], x[1] + y[1], x[2] + y[2], bytes(p | q for p, q in zip(x[3], y[3]))


def moves(w):
    """Whether an instruction only goes somewhere (branches, hints), and computes, loads or stores nothing."""
    return w >> 26 & 7 == 5 and w >> 20 not in (0xD53, 0xD51, 0xD50)


def unreached(b, marks):
    """{function: [(offset, word)]} of what no run that counts went through."""
    out, img = {}, b["sample"].img
    for a, size in b["done"]:
        miss = [(a + 4 * q, w) for q, w in enumerate(struct.unpack_from(f"<{size // 4}I", img, a)) if not marks[b["firsts"][a] + q]]
        if miss:
            out[a] = miss
    return out


def report(name, b, got, seconds, log=print):
    total, how, lines, marks = got
    n, miss, whole, any_ = len(marks), unreached(b, marks), sum(m & 1 for m in marks), sum(m > 0 for m in marks)
    computing = sum(not moves(w) for m in miss.values() for _pc, w in m)
    log(f"{name}: {len(b['done']):,} functions, {n:,} instructions, {100 * whole / max(1, n):.2f} % compared to the function's end, "
        f"{100 * any_ / max(1, n):.2f} % to an end or a stop; not reached: {n - any_:,}, of them {computing:,} that compute or touch memory, in {len(miss):,} functions")
    log(f"  runs: {total['same']:,} the same, {total['wrong']:,} different (in {total['functions']:,} functions), {total['cut']:,} cut short; "
        f"{total['threw']:,} exceptions; {seconds:.1f} s; ours made in {1000 * b['took']:.0f} ms; left to clang: {dict(Counter(b['left'].values()))}")
    log("  ends (C/ours): " + ", ".join(f"{k} {v:,}" for k, v in how.most_common()))
    for line in lines[:4]:
        log("  " + line[:400])


def option(name, default):
    return type(default)(sys.argv[sys.argv.index(name) + 1]) if name in sys.argv else default


SAMPLES = (("pads", 1), ("mix", 1), ("words", 1), ("plugin", 1), ("corpus", 1))   # (faults: the quickest first)


def faults(work, only=()):
    """Each planted mistake on the samples until one shows it: {fault: (sample, runs that differ) or None}."""
    found = {}
    made = {k: programs.sample(k, s, 400 if k in ("mix", "pads", "plugin") else 40, work=WORK) for k, s in SAMPLES}
    for k, s in SAMPLES:   # (the reference's objects, once)
        b = build(made[k], os.path.join(work, f"faults-{k}"))
        total = run(b, 2, 2)[0]
        if total["wrong"]:
            raise SystemExit(f"{k}: {total['wrong']} runs differ without a planted mistake")
    for n in only or sorted(FAULTS):
        found[n] = None
        for k, s in SAMPLES:
            b = build(made[k], os.path.join(work, f"faults-{k}"), n)
            total = run(b, 2, 2)[0]
            for p in (b["exe"], os.path.join(work, f"faults-{k}", f"ours{n}.o")):
                os.remove(p)
            if total["wrong"]:
                found[n] = k, total["wrong"], total["functions"]
                break
        print(f"  {n:2} {FAULTS[n]}: " + (f"found on {found[n][0]}, {found[n][1]:,} runs in {found[n][2]:,} functions" if found[n] else "NOT FOUND"), flush=True)
    return found


def main():
    what = sys.argv[1] if len(sys.argv) > 1 else ""
    work = os.path.abspath(option("--work", WORK))
    if what == "faults":
        got = faults(work, [int(x) for x in sys.argv[2:] if x.isdigit()])
        print(f"{sum(v is not None for v in got.values())} of {len(got)} planted mistakes found")
        return all(got.values())
    if what == "show":
        exe = next(os.path.join(sys.argv[2], n) for n in (("compares", ) if "--stops" in sys.argv else ("compare", "comparet")) if os.path.exists(os.path.join(sys.argv[2], n)))
        subprocess.run([exe, "24", "8", "0", "1", os.devnull, *[x for x in sys.argv[3:] if x != "--stops"]])
        return True
    if what not in ("corpus", "words", "mix", "pads", "plugin"):
        sys.exit(__doc__)
    seed, today, level, fault = option("--seed", 1), "--today" in sys.argv, option("--level", "-O0"), option("--fault", 0)
    name = f"{what}-{seed}" + ("-today" + "-exact" * ("--exact-nan" in sys.argv) + (f"-{option('--ops', '')}" if "--ops" in sys.argv else "") if today else level if level != "-O0" else "") + (f"-{option('--size', 0)}" if "--size" in sys.argv else "")
    s = programs.sample(what, seed, option("--count", 0), option("--size", 0), WORK)
    b = build(s, os.path.join(work, name), fault, level, today, exact=option("--ops", "") or None)
    t0 = time.time()
    got = run(b, option("--states", 6), option("--each", 4))
    if not today:
        got = merge(got, run(build(s, os.path.join(work, name), fault, level, stops=True), 8, 8))
    report(name, b, got, time.time() - t0)
    with open(os.path.join(work, name, "unreached.json"), "w") as f:
        json.dump({f"{s.base + a:x}": [f"{pc - a:x} {w:08x}" for pc, w in m] for a, m in unreached(b, got[3]).items()}, f, indent=0)
    return not got[0]["wrong"]


if __name__ == "__main__":
    sys.exit(0 if main() else 1)
