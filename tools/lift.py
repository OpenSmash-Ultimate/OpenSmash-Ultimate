"""AArch64 -> C lifter. One guest function becomes one C function over a Cpu context.

Addresses inside this module are module-relative offsets; BASE is added only when a
value is materialised into guest-visible state (adr/adrp, link register, table cases).
"""
import bisect
import os
import re
import struct
import sys
from collections import Counter

import regcache
import vcache
from a64 import BASE, CONDS, M64, Unsupported, const, gpr_defs, reg, sx, ty, wr  # noqa: F401 (re-exported)
from lift_simd import SimdMixin


def decode_bit_masks(n, imms, immr, size):
    length = ((n << 6) | (~imms & 0x3F)).bit_length() - 1
    if length < 1:
        raise Unsupported("reserved logical immediate")
    levels = (1 << length) - 1
    s, r, esize = imms & levels, immr & levels, 1 << length
    if s == levels:
        raise Unsupported("reserved logical immediate")
    welem = (1 << (s + 1)) - 1
    welem = ((welem >> r) | (welem << (esize - r))) & ((1 << esize) - 1)
    mask = 0
    for i in range(0, size, esize):
        mask |= welem << i
    return mask


def shifted(expr, kind, amount, sf):
    t, s, size = ty(sf)
    if amount == 0:
        return expr
    if kind == 0:
        return f"({expr} << {amount})"
    if kind == 1:
        return f"({expr} >> {amount})"
    if kind == 2:
        return f"({t})(({s}){expr} >> {amount})"
    return f"(({expr} >> {amount}) | ({expr} << {size - amount}))"


def extended(rm, option, shift, sf):
    v = reg(rm, 1)
    e = [f"(u64)(u8){v}", f"(u64)(u16){v}", f"(u64)(u32){v}", v,
         f"(u64)(i64)(i8){v}", f"(u64)(i64)(i16){v}", f"(u64)(i64)(i32){v}", v][option]
    e = f"(({e}) << {shift})" if shift else f"({e})"
    return e if sf else f"(u32){e}"


def addsub(sf, sub, setflags, a, b, rd, rd_sp):
    t, _, size = ty(sf)
    if not setflags:
        return wr(rd, sf, f"{a} {'-' if sub else '+'} {b}", sp=rd_sp)
    if sub:
        fl = f"cf = a_ >= b_; vf = ((a_ ^ b_) & (a_ ^ r_)) >> {size - 1};"
    else:
        fl = f"cf = r_ < a_; vf = (~(a_ ^ b_) & (a_ ^ r_)) >> {size - 1};"
    return (f"{{ {t} a_ = {a}, b_ = {b}, r_ = a_ {'-' if sub else '+'} b_; nf = r_ >> {size - 1}; zf = r_ == 0; "
            f"{fl} {wr(rd, sf, 'r_')} }}")


def addcarry(sf, setflags, a, b, rd):
    t, _, size = ty(sf)
    if not setflags:
        return wr(rd, sf, f"{a} + {b} + cf")
    return (f"{{ {t} a_ = {a}, b_ = {b}, r_ = a_ + b_ + cf; nf = r_ >> {size - 1}; zf = r_ == 0; "
            f"vf = (~(a_ ^ b_) & (a_ ^ r_)) >> {size - 1}; cf = r_ < a_ || (cf && r_ == a_); {wr(rd, sf, 'r_')} }}")


def logical(sf, opc, a, b, rd, rd_sp):
    t, _, size = ty(sf)
    if opc == 3:
        return f"{{ {t} r_ = {a} & {b}; nf = r_ >> {size - 1}; zf = r_ == 0; cf = 0; vf = 0; {wr(rd, sf, 'r_')} }}"
    return wr(rd, sf, f"{a} {'&|^'[opc]} {b}", sp=rd_sp)


# Guest registers in C locals, the context brought up to date only where something else reads
# it (tools/regcache.py). SSBU_REGCACHE=0: every register in the context, as before.
REGCACHE = os.environ.get("SSBU_REGCACHE", "1") != "0"
DYNAMIC_JUMPS = os.environ.get("SSBU_DYNAMIC_JUMPS") == "1"   # (recomp.py: for Skyline plugins; analyze_tables)
# Not for giant functions (a 200,000-instruction one in lua2cpp_item): their locals tie the
# optimiser in knots for half an hour; they stay as they were (the two forms call each other
# freely: the context is right at every call and return either way).
REGCACHE_MAX = 20000
# SSBU_VCACHE=1 (default off): the vector registers in C locals too (tools/vcache.py), where the register cache is on.
# =2: v8-v15 kept in their locals across a plain call, as regcache keeps x19-x28 (vcache.apply's abi).
VCACHE = {"", "0"}.isdisjoint({os.environ.get("SSBU_VCACHE", "0")}) and (2 if os.environ.get("SSBU_VCACHE") == "2" else 1)
# SSBU_ICACHE=1 (default off): every blr and every br that is not a jump table keeps its last target in a cache of its
# own (recomp.h RtCache / rt_target, as the import stubs already do): a hit calls the function with no rt_lookup. The
# cache holds what rt_lookup returned for that address. That changes only where host.c empties its lookup_cache (a
# Skyline hook installed: the hooked address then gives the hook; a module mapped); modules are never unloaded. So each
# such cache starts as {1, 0} (host.c RT_SITE_TAG): the runtime records it at its first fill and empties it there too.
# rt_lookup_cached does not keep `unresolved` (it reads which import it was each time).
ICACHE = os.environ.get("SSBU_ICACHE", "0") not in ("", "0")
PAD_INDEX = os.environ.get("SSBU_LIFT_PAD_INDEX", "1").strip() != "0"   # (Lifter.pad_at)
ANY_SP = 1 << 62   # (a landing pad's flag: it takes any sp - recomp.adr_landing_pads)
# Skyline plugins (recomp.build sets SSBU_FLAGS_XFER): LLVM's machine outliner makes helpers a `bl`
# reaches that end in a compare the caller then branches on (Rust's integer formatting does), so
# the flags go out of a function at its returns and calls and come back in after a call and at an
# entry, in bits 28-31 of the context's FPSR (RES0 on AArch64: AArch32 kept NZCV there). Not for the
# game's own modules.
FLAGS_IN = "{ u32 f_ = c->fpsr; nf = f_ >> 31; zf = f_ >> 30 & 1; cf = f_ >> 29 & 1; vf = f_ >> 28 & 1; }"
FLAGS_OUT = "c->fpsr = (c->fpsr & 0x0FFFFFFFu) | nf << 31 | zf << 30 | cf << 29 | vf << 28;"

# (a call or tail call to a hookable function loads its slot: Lifter.callee)
_RE_CALL = re.compile(r"(X\(30\) = 0x[0-9A-F]+ull; )((?:f_[0-9a-f]+|RT_HOOK\(rt_hook_[0-9a-f]+\))\(c\);)")
_RE_SVC = re.compile(r"(rt_svc\(c, 0x[0-9a-f]+\);)")
_RE_PAD = re.compile(r"if \(lp_\) (goto L_[0-9a-f]+;)")
_RE_TAIL = re.compile(r"TAIL\((f_[0-9a-f]+|RT_HOOK\(rt_hook_[0-9a-f]+\))\)")
_RE_TRAP = re.compile(r"(rt_trap\(c, [^;]*;)")


def store_marks():
    """SSBU_STORE_MARKS (default on on macOS, off on Windows): the game's stores mark the guest memory they are to (runtime/recomp.h rt_mark)."""
    default = "1" if sys.platform == "darwin" else "0"
    val = os.environ.get("SSBU_STORE_MARKS", default).strip()
    on = val != "0" if sys.platform == "darwin" else val == "1"
    if on and sys.platform not in ("win32", "darwin"):   # (only Windows and macOS make the marks' table: host.c marks_reserve)
        raise SystemExit("SSBU_STORE_MARKS=1 is for Windows and macOS only: this system's runtime has no place for the marks. Remove the setting.")
    return on


MARK_REACH = 128   # (runtime/recomp.h RT_MARK_REACH)
_RE_STORE, _RE_DEF, _RE_TO = re.compile(r"\bst(v?\d+)\("), re.compile(r"\bX\((\d+)\) = (?!=)"), re.compile(r"\bgoto L_([0-9a-f]+)\b")


def based_access(w):
    """(base, first byte from it, bytes, what is added to the base after it or None, whether it is a store) of an integer or
    vector load or store at a base register and a constant, else None."""
    group, vec, size, rn = (w >> 27) & 7, (w >> 26) & 1, w >> 30, (w >> 5) & 31
    if group == 5:
        mode, step = (w >> 23) & 3, (2 + size if vec else 3 if size == 2 else 2)
        imm = sx((w >> 15) & 0x7F, 7) << step
        return rn, 0 if mode == 1 else imm, 2 << step, imm if mode in (1, 3) else None, not (w >> 22) & 1
    if group != 7:
        return None
    opc = (w >> 22) & 3
    step, store = (4 if opc >= 2 else size, not opc & 1) if vec else (size, opc == 0)
    if (w >> 24) & 1:
        return rn, ((w >> 10) & 0xFFF) << step, 1 << step, None, store
    if (w >> 21) & 1:
        return None
    mode, imm = (w >> 10) & 3, sx((w >> 12) & 0x1FF, 9)
    return rn, 0 if mode == 1 else imm, 1 << step, imm if mode in (1, 3) else None, store


def plan_marks(words, body, leaders, pads, start, exact=()):
    """The function's statements with their write marks as few as tools/occ_opt.c plan_marks makes them (see there): one for
    the stores of a basic block that lie within MARK_REACH bytes of each other from the same base, after the last of them,
    with no call between; none for a store at the stack pointer plus a constant (exact: the offsets of calls whose callee may
    change every register). The other stores (an index register,
    atomics, structures) mark for themselves (recomp.h)."""
    n = len(words)
    firsts = [0] + [i for i in range(1, n) if start + 4 * i in leaders or "goto L_" in body[i - 1][1] or not body[i - 1][2]]
    firsts = sorted(set(firsts))
    block_at = {start + 4 * f: b for b, f in enumerate(firsts)}
    ends = firsts[1:] + [n]
    facts = []
    for i, w in enumerate(words):
        text = body[i][1]
        call = w >> 26 == 0x25 or w & 0xFFFFFC1F == 0xD63F0000 or w & 0xFFE0001F == 0xD4000001
        defs = {int(r) for r in _RE_DEF.findall(text)}
        if call:
            defs |= {*range(31)} if start + 4 * i in exact else {*range(19), 30}
        access = based_access(w)
        if access and not (_RE_STORE.search(text) if access[4] else True):
            access = None   # (not lifted as that)
        moved = (access[0], access[3]) if access and access[3] is not None and (access[4] or text.count(f"X({access[0]}) = ") == 1) else None
        add = None
        if w & 0x9F000000 == 0x91000000:   # (add, sub of 64 bits with a constant)
            imm = ((w >> 10) & 0xFFF) << (12 if (w >> 22) & 1 else 0)
            rd = w & 31
            add = (rd if rd < 31 else None, (w >> 5) & 31, -imm if (w >> 30) & 1 else imm)
        facts.append((call, defs, access, moved, add))

    def on_stack(i, m):
        _call, defs, _access, moved, add = facts[i]
        keep = {moved[0]} if moved else set()
        out = m - (defs - keep)
        if add and add[1] in m and add[0] is not None:
            out = out | {add[0]}
        return out

    every, sp = frozenset(range(32)), frozenset([31])
    ins = [sp if not b or start + 4 * f in pads else every for b, f in enumerate(firsts)]
    again = True
    while again:
        again = False
        for b, (f, e) in enumerate(zip(firsts, ends)):
            m = ins[b]
            for i in range(f, e):
                m = on_stack(i, m)
            text, falls = body[e - 1][1], body[e - 1][2]
            to = [block_at[int(x, 16)] for x in _RE_TO.findall(text) if int(x, 16) in block_at]
            if falls and b + 1 < len(firsts):
                to.append(b + 1)
            for t in to:
                v = ins[t] & m
                if v != ins[t]:
                    ins[t], again = frozenset(v), True
    marks, plain = {}, set()
    for b, (f, e) in enumerate(zip(firsts, ends)):
        m, age, cum, groups = ins[b], [0] * 32, [0] * 32, []
        for i in range(f, e):
            call, defs, access, moved, add = facts[i]
            hit = None
            if access and access[4]:
                rn, off, size = access[:3]
                plain.add(i)
                if rn not in m:
                    lo = cum[rn] + off
                    hi = lo + size
                    for g in groups:
                        if g[0] == rn and g[1] == age[rn] and max(g[3], hi) - min(g[2], lo) <= MARK_REACH:
                            g[2], g[3], hit = min(g[2], lo), max(g[3], hi), g
                            break
                    else:
                        hit = [rn, age[rn], lo, hi, i, 0]
                        groups.append(hit)
            m = on_stack(i, m)
            if call:
                age, cum = [a + 1 for a in age], [0] * 32
            else:
                for r in defs:
                    if moved and moved[0] == r:
                        cum[r] += moved[1]
                    elif add and add[0] == r == add[1]:
                        cum[r] += add[2]
                    else:
                        age[r], cum[r] = age[r] + 1, 0
            if hit:
                hit[4], hit[5] = i, cum[hit[0]]
        for rn, _age, lo, _hi, at, moved_by in groups:
            marks.setdefault(at, []).append(f"rt_mark({reg(rn, 1, sp=True)} + {const(lo - moved_by)});")
    out = list(body)
    for i in plain:
        pc, text, falls = body[i]
        out[i] = (pc, " ".join([_RE_STORE.sub(r"nst\1(", text), *marks.get(i, [])]), falls)
    return out


def mark_syncs(s, exact=False):
    """The places regcache.apply brings the context up to date, marked in a statement. exact: the
    statement's direct call is to an exact-callee (tools/hooks.txt)."""
    s = _RE_CALL.sub(r"\1@E@@S@ \2 @R@" if exact else r"\1@S@ \2 @R@", s)
    s = s.replace("rt_lookup(t_)(c);", "@S@ rt_lookup(t_)(c); @R@")
    s = s.replace("rt_target(t_, &k_)(c);", "@S@ rt_target(t_, &k_)(c); @R@")   # (ICACHE)
    s = _RE_SVC.sub(r"@S@ \1 @R@", s)
    s = s.replace("if (!RT_SETJMP(*rt_setjmp(c))) X(0) = 0;", "@F@ if (!RT_SETJMP(*rt_setjmp(c))) X(0) = 0; else { @A@ }")
    s = _RE_PAD.sub(r"if (lp_) { @A@ \1 }", s)
    s = _RE_TAIL.sub(r"{ @X@ TAIL(\1) }", s)
    s = s.replace("__attribute__((musttail)) return t_(c);", "@X@ __attribute__((musttail)) return t_(c);")
    s = _RE_TRAP.sub(r"{ @X@ \1 }", s)
    if s == "return;":
        s = "{ @X@ return; }"
    elif "@X@" not in s and "return;" in s:
        s = s.replace("return;", "@X@ return;")
    return s


def jump_target(w, pc):
    """Where the b, b.cond, cbz/cbnz or tbz/tbnz at pc goes (the branches Lifter.goto lifts), or None."""
    if w >> 26 == 5:
        return pc + (sx(w & 0x3FFFFFF, 26) << 2)
    if (w >> 25) & 0x3F == 0x1A or (w >> 24 == 0x54 and not (w >> 4) & 1):
        return pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
    if (w >> 25) & 0x3F == 0x1B:
        return pc + (sx((w >> 5) & 0x3FFF, 14) << 2)
    return None


def tail_calls(image, funcs, entries):
    """{function: the functions it jumps to without a call}, as the Lifter lifts them (TAIL): a
    b, b.cond, cbz/cbnz or tbz/tbnz to another function's entry (goto), and a last instruction
    that runs on into the next function (lift_function). funcs: [(offset, size)]; entries: the
    Lifter's. Not a br through a register: where that goes is known only when it runs."""
    out = {}
    for a, size in funcs:
        end = a + size
        code = bytes(image[a:end])
        for m in re.finditer(rb"[\x14-\x17\x34-\x37\x54\xb4-\xb7]", code[3::4]):   # those branches' top bytes
            t = jump_target(struct.unpack_from("<I", code, m.start() * 4)[0], a + m.start() * 4)
            if t is not None and not a <= t < end and t in entries:
                out.setdefault(a, set()).add(t)
        if size < 4 or end not in entries:
            continue
        last = (size & ~3) - 4
        w = struct.unpack_from("<I", code, last)[0]
        if w >> 26 == 5 or (w >> 24 == 0x54 and not (w >> 4) & 1 and w & 15 >= 14):   # b, b.al
            t = jump_target(w, a + last)
            ends = a <= t < end or t in entries   # (into another function's body: a trap, which runs on)
        else:   # ret, br, an exception-generating instruction, udf
            ends = (w & 0xFFFFFC1F in (0xD65F0000, 0xD61F0000) or (w >> 24 == 0xD4 and w & 0xFFE0001F != 0xD4000001)
                    or w >> 16 == 0 or w == 0xE7FFDEFE)
        if not ends:
            out.setdefault(a, set()).add(end)
    return out


def fp_imm8(imm8):
    b6 = (imm8 >> 6) & 1
    exp = ((b6 ^ 1) << 10) | ((0xFF if b6 else 0) << 2) | ((imm8 >> 4) & 3)
    bits = ((imm8 >> 7) << 63) | (exp << 52) | ((imm8 & 0xF) << 48)
    return struct.unpack("<d", struct.pack("<Q", bits))[0]


class Lifter(SimdMixin):
    def __init__(self, image, entries, base=BASE, forward=None, setjmp=None, pads=None, exact_callees=None,
                 exact_callers=None, hookable=None, patches=None, inline=None):
        self.img = image
        self.inline = inline or set()   # offsets of Skyline inline hooks: rt_inline_hook before the instruction (recomp.hookable)
        self.base = base         # guest address the module is loaded at
        self.forward = forward or {}   # entry offset -> native function that replaces it
        self.setjmp = setjmp or set()  # offsets of setjmp (or its import stub): calls become host setjmp
        self.pads = pads or {}   # function offset -> [(call range start, end, landing pad)] (eh.py)
        # tools/hooks.txt (recomp.resolve_hooks): offsets of functions whose direct callers bring
        # every register to the context before the call and read every one back after it, and
        # of functions that do so at each of their calls
        self.exact_callees = exact_callees or set()
        self.exact_callers = exact_callers or set()
        # and of the hookable functions: each is reached only through its slot (runtime/hookable.h)
        self.hookable = hookable or set()
        self.patches = patches or {}   # offset -> [words] lifted in place of the instruction (recomp.CODE_PATCHES)
        self.entries = entries   # set of known function entry offsets
        self.tables = 0          # jump tables resolved
        self.indirect_tail = 0   # br sites treated as indirect tail calls
        self.table_like = 0      # br sites fed by a table load, resolved or not
        self.table_at = {}       # per function: index of `br` -> set of target offsets
        self.unresolved = []     # table-style `br` sites whose table could not be found
        self.assumed = 0         # tables accepted by validation rather than proof
        self.vcached = 0         # functions with their vector registers in locals (VCACHE)
        self.xfer = os.environ.get("SSBU_FLAGS_XFER") == "1"   # (FLAGS_IN / FLAGS_OUT)

    # ------------------------------------------------------------------ function
    def lift_function(self, start, size):
        self.fstart, self.fend = start, start + size
        self.leaders, self.callees, self.exact_sites = set(), set(), set()
        native = self.forward.get(start)
        if isinstance(native, str):   # replaced by a native implementation: every caller reaches it
            return (f"GuestFn {native};\n{self.entry(start)} {{ {native}(c); }}",
                    Counter(), set())
        name, wrapper = f"f_{self.base + start:x}", ""
        if isinstance(native, tuple) and native[0] == "hook":
            # a Skyline plugin's hook target (recomp.py hookable): direct callers go through the
            # dispatch table, as indirect ones do, which has this function's body - or the hook
            wrapper = f"void {name}(Cpu *c) {{ rt_lookup(0x{self.base + start:X}ull)(c); }}\n"
            name += "_orig"
        elif isinstance(native, tuple) and native[2:3] == ("export",):   # wrapped by name: handed this original
            chain, inner = (native[1], *native[3:]), f"{name}_orig"   # (several names: each handed the next)
            wrapper = "".join(f"void {w}(Cpu *c, GuestFn *orig);\n" for w in chain) + f"GuestFn {inner};\n"
            for i in range(len(chain) - 1, 0, -1):
                wrapper += f"static void {name}_w{i}(Cpu *c) {{ {chain[i]}(c, {inner}); }}\n"
                inner = f"{name}_w{i}"
            wrapper += f"{self.entry(start)} {{ {chain[0]}(c, {inner}); }}\n"
            name += "_orig"
        elif isinstance(native, tuple):   # wrapped natively: callers reach the wrapper, which may call this one
            wrapper = f"GuestFn {native[1]};\n{self.entry(start)} {{ {native[1]}(c); }}\n"
            name += "_orig"
        self.words = struct.unpack_from(f"<{size // 4}I", self.img, start)
        here = {off: ws for off, ws in self.patches.items() if start <= off < self.fend}
        # ("switch", words) or ("switch", words, guard): a code patch the game turns on or off at runtime:
        # rt_code_patches_on() by default; guard ("words", ((offset, word), ...)) (a Skyline plugin's patch): on while
        # the guest's code holds those words, i.e. while a plugin has written them this run (sky_memcpy writes guest
        # memory), so a listed patch its plugin did not write - no plugin loaded, or one that patches only in some
        # set-ups (the CSK Collection's added-character tables) - runs the game's own instructions. Both forms are lifted, the
        # original's words analysed, so with it off the code is the unpatched game's
        switch = {off: (ws[1], ws[2] if len(ws) > 2 else "rt_code_patches_on")
                  for off, ws in here.items() if isinstance(ws, tuple) and ws[:1] == ("switch",)}
        here = {off: ws for off, ws in here.items() if off not in switch}
        if here:   # (the last word in the instruction's place, so the jump table analysis sees it)
            self.words = tuple(here[start + i * 4][-1] if start + i * 4 in here else w for i, w in enumerate(self.words))
        self.sites = self.pads.get(start, [])
        self._pad_at = None   # (landing's index of self.sites: pad_at)
        self.leaders.update(lp & ~ANY_SP for _s, _e, lp in self.sites)   # entered from an exception
        self.analyze_tables()
        reasons = Counter()
        body, falls = [], True
        for i, w in enumerate(self.words):
            self.i = i
            pc = start + i * 4
            try:
                stmt, falls = self.insn(w, pc)
                if pc in here:   # the words before the last run first
                    stmt = " ".join([self.insn(x, pc)[0] for x in here[pc][:-1]] + [stmt])
                if pc in switch:
                    swords, guard = switch[pc]
                    alt = [self.insn(x, pc) for x in swords]
                    if isinstance(guard, tuple) and guard[:1] == ("words",):
                        cond = " && ".join(f"ld32({const(self.base + o)}) == 0x{w:08X}u" for o, w in guard[1])
                    else:
                        cond = f"{guard}()"
                    stmt = f"if ({cond}) {{ {' '.join(a for a, _f in alt)} }} else {{ {stmt} }}"
                    falls = falls or alt[-1][1]
                if pc in self.inline:   # (every register in the context here: no register cache in this function)
                    stmt = (f"{{ extern void rt_inline_hook(Cpu *, u64); rt_inline_hook(c, {const(self.base + pc)}); }} " + stmt)
            except Unsupported as e:
                reasons[(str(e), w)] += 1
                stmt, falls = f'rt_trap(c, {const(self.base +pc)}, "unsupported");', True
            body.append((pc, stmt, falls))
        if falls and self.fend in self.entries:   # assembly routines may run on into the next one
            self.callees.add(self.fend)
            body.append((None, (f"{{ {FLAGS_OUT} TAIL({self.callee(self.fend)}) }}" if self.xfer else f"TAIL({self.callee(self.fend)})"), False))
        elif falls:
            body.append((None, f'rt_trap(c, {const(self.base + self.fend)}, "fell off the end of a function");', False))
        if store_marks() and not here and not switch and not any(start <= o < self.fend for o in self.inline):   # (else each store for itself)
            body = plan_marks(self.words, body, self.leaders, {lp & ~ANY_SP for _s, _e, lp in self.sites}, start,
                              range(start, self.fend) if self.xfer or start in self.exact_callers else self.exact_sites)
        decl = []
        if REGCACHE and len(self.words) <= REGCACHE_MAX and not any(start <= o < self.fend for o in self.inline) and not switch:
            # (not where a code patch switches: the register cache reads one instruction a statement)
            marked = [(pc, mark_syncs(s, pc in self.exact_sites), f) for pc, s, f in body]
            vdecl = []
            if VCACHE:
                careful = bool(self.sites) or any("rt_setjmp" in s for _pc, s, _f in body)
                v = vcache.apply(marked, careful, start in self.exact_callers, VCACHE == 2)
                if v is not None:
                    vdecl, marked = v
                    self.vcached += 1
            decl, cached = regcache.apply(marked, self.leaders,
                                          bool(self.sites) or any("rt_setjmp" in s for _pc, s, _f in body),
                                          start in self.exact_callers)
            decl = vdecl + decl
            body = [(pc, s, f) for (pc, s), (_pc, _s, f) in zip(cached, body)]
        head = f"void {name}(Cpu *c)" if wrapper else self.entry(start)
        pair = any("ex_w" in s for _pc, s, _f in body)   # (ldxp / stxp of X registers: the second doubleword)
        out = [f"{head} {{",
               f"    u32 nf = 0, zf = 0, cf = 0, vf = 0; u64 ex_a = 0, ex_v = 0{', ex_w = 0' if pair else ''};"]
        out += ["    " + d for d in decl]
        if self.xfer:
            out.append("    " + FLAGS_IN)
        for pc, stmt, _falls in body:
            if pc in self.leaders:
                out.append(f"L_{pc:x}:;")
            out.append("    " + stmt)
        out.append("}")
        return wrapper + "\n".join(out), reasons, self.callees

    def entry(self, start):
        """The head of the definition that guest code reaching start runs: f_<address>, or for a
        hookable function its slot, f_<address> calling through it, and the function itself,
        f_<address>_body, out of line (runtime/hookable.h)."""
        if start not in self.hookable:
            return f"void f_{self.base + start:x}(Cpu *c)"
        a = f"{self.base + start:x}"
        return (f"GuestFn f_{a}_body;\nRtHook rt_hook_{a} = {{{const(self.base + start)}, f_{a}_body, f_{a}_body}};\n"
                f"RT_HOOK_ADD(rt_hook_{a})\nvoid f_{a}(Cpu *c) {{ TAIL(RT_HOOK(rt_hook_{a})) }}\n"
                f"RT_HOOKABLE void f_{a}_body(Cpu *c)")

    def callee(self, target):
        """What a call or tail call to the function at target calls: f_<address>, or what a
        hookable function's slot holds."""
        return f"RT_HOOK(rt_hook_{self.base + target:x})" if target in self.hookable else f"f_{self.base + target:x}"

    def goto(self, target):
        if self.fstart <= target < self.fend:
            self.leaders.add(target)
            return f"goto L_{target:x};"
        if not 0 <= target < len(self.img):   # (a plugin's patch: a branch into its own code)
            return f"{{ GuestFn *t_ = rt_lookup({const(self.base + target)}); __attribute__((musttail)) return t_(c); }}"
        if target in self.entries:
            self.callees.add(target)
            return (f"{{ {FLAGS_OUT} TAIL({self.callee(target)}) }}" if self.xfer else f"TAIL({self.callee(target)})")
        raise Unsupported("branch into another function's body")

    def call(self, target, ret):
        if target in self.setjmp:
            # setjmp returns twice: the second time by longjmp, into this very frame. The
            # host's setjmp does that for the C function; rt_setjmp saves the guest's
            # callee-saved registers, which the native longjmp restores (and sets X(0)).
            # (RT_SETJMP: the host's cheapest setjmp, recomp.h)
            return "if (!RT_SETJMP(*rt_setjmp(c))) X(0) = 0;"
        if not 0 <= target < len(self.img):   # (a plugin's patch: a call into its own code)
            return self.landing(ret, f"X(30) = {const(self.base + ret)}; rt_lookup({const(self.base + target)})(c);")
        self.callees.add(target)
        if target in self.exact_callees:
            # (recomp.resolve_hooks adds the functions that reach one by a tail call and the
            # import stubs other modules call it through. A call through rt_lookup cannot be
            # known to reach one: its caller is listed as an exact-caller instead.)
            self.exact_sites.add(ret - 4)
        called = self.callee(target)
        if self.xfer:
            return self.landing(ret, f"{FLAGS_OUT} X(30) = {const(self.base +ret)}; {called}(c); {FLAGS_IN}")
        return self.landing(ret, f"X(30) = {const(self.base +ret)}; {called}(c);")

    def call_indirect(self, rn, ret):
        if ICACHE and not self.xfer:
            return self.landing(ret, f"{{ static RtCache k_ = {{1, 0}}; u64 t_ = {reg(rn)}; X(30) = {const(self.base +ret)}; rt_target(t_, &k_)(c); }}")
        if self.xfer:
            return self.landing(ret, f"{{ u64 t_ = {reg(rn)}; {FLAGS_OUT} X(30) = {const(self.base +ret)}; rt_lookup(t_)(c); {FLAGS_IN} }}")
        return self.landing(ret, f"{{ u64 t_ = {reg(rn)}; X(30) = {const(self.base +ret)}; rt_lookup(t_)(c); }}")

    def landing(self, ret, call):
        """A call an exception may unwind through into a landing pad of this function: the
        native unwinder (rt_unwind_jumpto) raises a host exception naming the pad and the stack
        pointer of the frame it resumes, and the frame whose call that is takes it."""
        hit = self.pad_at(ret - 4)
        if hit is None:
            return call
        any_sp, lp = hit
        return (f"{{ u64 sp_ = {'~0ull' if any_sp else 'SP'}; int lp_ = 0; __try {{ {call} }} "
                f"__except (rt_eh_filter(GetExceptionInformation(), sp_, {const(self.base + lp)})) {{ lp_ = 1; }} "
                f"if (lp_) goto L_{lp:x}; }}")

    def pad_at(self, pc):
        """(any_sp, pad) of the first of self.sites (in their order) whose call range holds the call at pc and whose
        landing pad is in this function, or None. An index by pc, made once a function (SSBU_LIFT_PAD_INDEX=0: the
        sites searched one by one at every call, as before: lua2cpp_item's 210,157-instruction function has 55,075
        calls and as many sites, ~320 s of its ~330 s of C generation). The same answer either way."""
        if self._pad_at is None:
            self._pad_at = self._pad_index() if PAD_INDEX else False
        if self._pad_at is False:
            for s, e, lp in self.sites:
                any_sp, lp = lp & ANY_SP, lp & ~ANY_SP   # (a pad that sets its own sp: recomp.adr_landing_pads)
                if s <= pc + 3 < e and self.fstart <= lp < self.fend:
                    return bool(any_sp), lp
            return None
        return self._pad_at.get(pc)

    def _pad_index(self):
        """{pc: (any_sp, pad)} for pad_at, or False when the sites' ranges add up to much more than the function
        (overlapping ranges: the search one by one is cheaper there)."""
        mine = [(s, e, bool(lp & ANY_SP), lp & ~ANY_SP) for s, e, lp in self.sites if self.fstart <= lp & ~ANY_SP < self.fend]
        if sum(max(0, e - s) for s, e, _a, _l in mine) > 4 * (self.fend - self.fstart) + 4096:
            return False
        at = {}
        for s, e, any_sp, lp in reversed(mine):   # (the first site wins: written last)
            first = s - 3
            first += -first % 4
            for pc in range(first, e - 3, 4):   # (s <= pc + 3 < e, pc a multiple of 4)
                at[pc] = (any_sp, lp)
        return at

    def ret(self, rn):
        return f"{{ {FLAGS_OUT} return; }}" if self.xfer else "return;"

    # ------------------------------------------------------------------ dispatch
    def insn(self, w, pc):
        """Return (C statement, falls_through)."""
        if w == 0xD503201F:
            return ";", True
        op0 = (w >> 25) & 0xF
        if op0 in (8, 9):
            return self.dp_imm(w, pc), True
        if op0 in (10, 11):
            return self.branch(w, pc)
        if op0 & 5 == 4:
            return self.load_store(w, pc), True
        if op0 & 7 == 5:
            return self.dp_reg(w), True
        if op0 & 7 == 7:
            return self.fp(w), True
        if w >> 16 == 0 or w == 0xE7FFDEFE:   # udf, and the SDK's permanently-undefined abort word
            return f'rt_trap(c, {const(self.base +pc)}, "udf");', False
        raise Unsupported("unallocated encoding")

    # ------------------------------------------------------------------ data processing (immediate)
    def dp_imm(self, w, pc):
        op = (w >> 23) & 7
        sf, rd, rn = w >> 31, w & 31, (w >> 5) & 31
        t, s, size = ty(sf)
        if op in (0, 1):
            imm = sx((((w >> 5) & 0x7FFFF) << 2) | ((w >> 29) & 3), 21)
            val = (pc & ~0xFFF) + (imm << 12) if sf else pc + imm
            return wr(rd, 1, const(self.base +val))
        if op == 2:
            imm = ((w >> 10) & 0xFFF) << (12 if (w >> 22) & 1 else 0)
            setflags = (w >> 29) & 1
            return addsub(sf, (w >> 30) & 1, setflags, reg(rn, sf, sp=True), const(imm, sf), rd, not setflags)
        immr, imms, n = (w >> 16) & 63, (w >> 10) & 63, (w >> 22) & 1
        if op == 4:
            opc = (w >> 29) & 3
            if n and not sf:
                raise Unsupported("reserved logical immediate")
            mask = decode_bit_masks(n, imms, immr, size)
            return logical(sf, opc, reg(rn, sf), const(mask, sf), rd, opc != 3)
        if op == 5:
            opc, shift, imm16 = (w >> 29) & 3, ((w >> 21) & 3) * 16, (w >> 5) & 0xFFFF
            if shift >= size or opc == 1:
                raise Unsupported("reserved move-wide")
            if opc == 0:
                return wr(rd, sf, const(~(imm16 << shift), sf))
            if opc == 2:
                return wr(rd, sf, const(imm16 << shift, sf))
            return wr(rd, sf, f"({reg(rd, sf)} & {const(~(0xFFFF << shift), sf)}) | {const(imm16 << shift, sf)}")
        if op == 6:
            opc = (w >> 29) & 3
            if n != sf or opc == 3 or (not sf and (immr > 31 or imms > 31)):
                raise Unsupported("reserved bitfield")
            src, dst = reg(rn, sf), reg(rd, sf)
            if imms >= immr:
                width = imms - immr + 1
                m = (1 << width) - 1
                field = f"(({src} >> {immr}) & {const(m, sf)})"
                if opc == 2:
                    return wr(rd, sf, field)
                if opc == 0:
                    return wr(rd, sf, f"({t})(({s})(({t}){src} << {size - 1 - imms}) >> {size - width})")
                return wr(rd, sf, f"({dst} & {const(~m, sf)}) | {field}")
            width, lsb = imms + 1, size - immr
            m = (1 << width) - 1
            field = f"(({src} & {const(m, sf)}) << {lsb})"
            if opc == 2:
                return wr(rd, sf, field)
            if opc == 0:
                return wr(rd, sf, f"({t})(({s})(({t}){src} << {size - width}) >> {size - width - lsb})")
            return wr(rd, sf, f"({dst} & {const(~(m << lsb), sf)}) | {field}")
        if op == 7:
            rm = (w >> 16) & 31
            if (w >> 29) & 3 or (w >> 21) & 1 or n != sf or imms >= size:
                raise Unsupported("reserved extract")
            if imms == 0:
                return wr(rd, sf, reg(rm, sf))
            return wr(rd, sf, f"({reg(rm, sf)} >> {imms}) | ({reg(rn, sf)} << {size - imms})")
        raise Unsupported("dp-imm: tagged add/sub")

    # ------------------------------------------------------------------ data processing (register)
    def dp_reg(self, w):
        sf, rm, rn, rd = w >> 31, (w >> 16) & 31, (w >> 5) & 31, w & 31
        t, s, size = ty(sf)
        a = reg(rn, sf)
        if not (w >> 28) & 1:
            kind, imm6 = (w >> 22) & 3, (w >> 10) & 63
            if not (w >> 24) & 1:
                if imm6 >= size:
                    raise Unsupported("reserved shift amount")
                b = shifted(reg(rm, sf), kind, imm6, sf)
                if (w >> 21) & 1:
                    b = f"~{b}"
                return logical(sf, (w >> 29) & 3, a, b, rd, False)
            sub, setflags = (w >> 30) & 1, (w >> 29) & 1
            if not (w >> 21) & 1:
                if kind == 3 or imm6 >= size:
                    raise Unsupported("reserved shift")
                return addsub(sf, sub, setflags, a, shifted(reg(rm, sf), kind, imm6, sf), rd, False)
            if kind:
                raise Unsupported("reserved add/sub extended")
            b = extended(rm, (w >> 13) & 7, (w >> 10) & 7, sf)
            return addsub(sf, sub, setflags, reg(rn, sf, sp=True), b, rd, not setflags)

        b = reg(rm, sf)
        if (w >> 24) & 1:   # three-source
            op31, o0, ra = (w >> 21) & 7, (w >> 15) & 1, (w >> 10) & 31
            if (w >> 29) & 3:
                raise Unsupported("reserved dp3")
            acc, sign = reg(ra, sf), "-" if o0 else "+"
            if op31 == 0:
                return wr(rd, sf, f"{acc} {sign} {a} * {b}")
            if not sf:
                raise Unsupported("reserved dp3")
            if op31 in (1, 5):
                c = "(u64)(i64)(i32)" if op31 == 1 else "(u64)(u32)"
                return wr(rd, 1, f"{reg(ra)} {sign} {c}{reg(rn)} * {c}{reg(rm)}")
            if op31 in (2, 6) and not o0:
                return wr(rd, 1, f"{'smulh64' if op31 == 2 else 'umulh64'}({a}, {b})")
            raise Unsupported("reserved dp3")
        op2 = (w >> 21) & 0xF
        setflags = (w >> 29) & 1
        if op2 == 0 and not (w >> 10) & 63:   # adc / sbc
            return addcarry(sf, setflags, a, f"~{b}" if (w >> 30) & 1 else b, rd)
        if op2 == 2 and setflags and not (w >> 10) & 1 and not (w >> 4) & 1:   # ccmp / ccmn
            cond, nzcv = CONDS[(w >> 12) & 15], w & 15
            other = const(rm, sf) if (w >> 11) & 1 else b
            cmp_ = addsub(sf, (w >> 30) & 1, 1, a, other, 31, False)
            return (f"if ({cond}) {cmp_} else {{ nf = {nzcv >> 3}; zf = {(nzcv >> 2) & 1}; "
                    f"cf = {(nzcv >> 1) & 1}; vf = {nzcv & 1}; }}")
        if op2 == 4 and not setflags and not (w >> 11) & 1:   # csel family
            cond = CONDS[(w >> 12) & 15]
            alt = [b, f"{b} + 1", f"~{b}", f"0 - {b}"][((w >> 30) & 1) * 2 + ((w >> 10) & 1)]
            return wr(rd, sf, f"{cond} ? {a} : {alt}")
        if op2 == 6 and not setflags:
            opcode = (w >> 10) & 63
            n = "64" if sf else "32"
            if (w >> 30) & 1:   # one-source
                if rm:
                    raise Unsupported("dp1: pointer authentication")
                if opcode == 0:
                    return wr(rd, sf, f"__builtin_bitreverse{n}({a})")
                if opcode == 1:
                    return wr(rd, sf, f"rev16_{n}({a})")
                if opcode == 2:
                    return wr(rd, sf, f"rev32_64({a})" if sf else f"__builtin_bswap32({a})")
                if opcode == 3 and sf:
                    return wr(rd, sf, f"__builtin_bswap64({a})")
                if opcode == 4:
                    return wr(rd, sf, f"clz{n}({a})")
                if opcode == 5:
                    return wr(rd, sf, f"cls{n}({a})")
                raise Unsupported("reserved dp1")
            if opcode == 2:
                return wr(rd, sf, f"udiv{n}({a}, {b})")
            if opcode == 3:
                return wr(rd, sf, f"sdiv{n}({a}, {b})")
            if opcode == 8:
                return wr(rd, sf, f"{a} << ({b} & {size - 1})")
            if opcode == 9:
                return wr(rd, sf, f"{a} >> ({b} & {size - 1})")
            if opcode == 10:
                return wr(rd, sf, f"({t})(({s}){a} >> ({b} & {size - 1}))")
            if opcode == 11:
                return wr(rd, sf, f"ror{n}({a}, (u32){b})")
            if opcode >> 3 == 2:   # crc32 / crc32c: Wd = crc of Wn and Wm, or of Wn and Xm (sf only with x)
                sz = opcode & 3
                if sf != (sz == 3):
                    raise Unsupported("reserved crc32")
                return wr(rd, 0, f"rt_crc32{'c' if opcode & 4 else ''}{'bhwx'[sz]}({reg(rn, 0)}, {reg(rm, sf)})")
            raise Unsupported("dp2: other")
        raise Unsupported("reserved dp-reg")

    # ------------------------------------------------------------------ branches / system
    def branch(self, w, pc):
        if (w >> 26) & 0x1F == 5:
            target = pc + (sx(w & 0x3FFFFFF, 26) << 2)
            if w >> 31:
                return self.call(target, pc + 4), True
            return self.goto(target), False
        if (w >> 25) & 0x3F == 0x1A:
            target = pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
            return f"if ({reg(w & 31, w >> 31)} {'!=' if (w >> 24) & 1 else '=='} 0) {self.goto(target)}", True
        if (w >> 25) & 0x3F == 0x1B:
            bit = ((w >> 31) << 5) | ((w >> 19) & 31)
            target = pc + (sx((w >> 5) & 0x3FFF, 14) << 2)
            return (f"if ((({reg(w & 31)} >> {bit}) & 1) {'!=' if (w >> 24) & 1 else '=='} 0) "
                    f"{self.goto(target)}"), True
        if w >> 24 == 0x54 and not (w >> 4) & 1:
            target = pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
            cond = w & 15
            if cond >= 14:
                return self.goto(target), False
            return f"if ({CONDS[cond]}) {self.goto(target)}", True
        if w & 0xFFE0001F == 0xD4000001:   # svc: handled by the native kernel, then execution continues
            return f"rt_svc(c, {(w >> 5) & 0xFFFF:#x});", True
        if w >> 24 == 0xD4:
            return f'rt_trap(c, {const(self.base + pc)}, "exception-generating instruction");', False
        if w & 0xFFFFF01F == 0xD503201F:   # hint space (yield, pac hints, ...)
            return ";", True
        if w & 0xFFFFF01F == 0xD503301F:   # barriers / clrex
            op2 = (w >> 5) & 7
            return ("ex_a = 0;" if op2 == 2 else "__atomic_thread_fence(__ATOMIC_SEQ_CST);"), True
        if w & 0xFFFFFC1F == 0xD63F0000:   # blr
            return self.call_indirect((w >> 5) & 31, pc + 4), True
        if w & 0xFFFFFC1F == 0xD65F0000:   # ret
            return self.ret((w >> 5) & 31), False
        if w & 0xFFFFFC1F == 0xD61F0000:   # br
            return self.indirect_jump((w >> 5) & 31), False
        if w >> 20 == 0xD53 or w >> 20 == 0xD51:
            return self.sysreg(w), True
        if w >> 19 == 0x1AA1:              # sys: cache maintenance
            if (w >> 5) & 0x3FFF == 0x1BA1:    # dc zva: zero the 64-byte block containing the address
                return f"rt_zva({reg(w & 31)});", True
            return ";", True               # cache flushes / invalidations mean nothing here
        raise Unsupported("system instruction")

    # Identification registers report a Cortex-A57-like core, as on the console.
    SYSREG_READ = {0x5E82: "c->tpidr", 0x5E83: "c->tpidrro", 0x5A20: "c->fpcr", 0x5A21: "c->fpsr",
                   0x5F01: "rt_ticks()", 0x5F02: "rt_ticks()", 0x5F00: "19200000ull",
                   0x5807: "4ull", 0x5801: "0x8444C004ull"}
    SYSREG_WRITE = {0x5E82: "c->tpidr", 0x5A20: "c->fpcr", 0x5A21: "c->fpsr"}

    def sysreg(self, w):
        key, rt, read = (w >> 5) & 0x7FFF, w & 31, (w >> 21) & 1
        field = (self.SYSREG_READ if read else self.SYSREG_WRITE).get(key)
        if field is None:
            raise Unsupported(f"system register {key:#x}")
        return wr(rt, 1, f"(u64){field}") if read else f"{field} = {reg(rt)};"

    def indirect_jump(self, rn):
        """`br xN`: a compiler jump table if analyze_tables() resolved one, else a tail call."""
        targets = self.table_at.get(self.i)
        if targets:
            self.tables += 1
            cases = " ".join(f"case {const(self.base +t)}: goto L_{t:x};" for t in sorted(targets))
            self.leaders |= targets
            return f'switch ({reg(rn)}) {{ {cases} default: rt_trap(c, {reg(rn)}, "jump table miss"); }}'
        pc = self.fstart + self.i * 4
        if pc in self.unresolved[-8:]:
            return f'rt_trap(c, {const(self.base +pc)}, "jump table could not be resolved statically");'
        self.indirect_tail += 1
        ws = self.words
        if rn == 17 and self.i == 3 and len(ws) == 4 and ws[0] & 0x9F00001F == 0x90000010 and ws[1] & 0xFFC003FF == 0xF9400211:
            # an import stub (adrp x16; ldr x17, [x16, #got]; add x16, x16, #got; br x17): its
            # target is the same every time, so it keeps it rather than looking it up per call
            return f"{{ static RtCache k_; GuestFn *t_ = rt_target({reg(rn)}, &k_); __attribute__((musttail)) return t_(c); }}"
        out = "" if not self.xfer else FLAGS_OUT + " "
        if ICACHE and not self.xfer:
            return f"{{ static RtCache k_ = {{1, 0}}; GuestFn *t_ = rt_target({reg(rn)}, &k_); __attribute__((musttail)) return t_(c); }}"
        return f"{{ {out}GuestFn *t_ = rt_lookup({reg(rn)}); __attribute__((musttail)) return t_(c); }}"

    def find_def(self, r, i):
        """Index of the nearest instruction before index i that writes xR, or None if
        straight-line control cannot be followed back that far."""
        ws = self.words
        for j in range(i - 1, max(i - 256, -1), -1):
            w = ws[j]
            if (w >> 25) & 0xE == 0xA and w >> 20 != 0xD53:   # branches, exceptions, system
                if w & 0xFC000000 == 0x14000000 or w & 0xFFFFFC1F in (0xD65F0000, 0xD61F0000):
                    return None                           # b / ret / br: nothing falls through
                if (w & 0xFC000000 == 0x94000000 or w & 0xFFFFFC1F == 0xD63F0000) and (r <= 18 or r == 30) and \
                        self.call_writes(w, j, r):
                    return None                           # calls clobber caller-saved registers
            elif r in gpr_defs(w):
                return j
        return None

    def call_writes(self, w, j, r):
        """Whether the call at index j (word w) may change xR. A call does, by the ABI - but in a
        Skyline plugin (SSBU_DYNAMIC_JUMPS) a `bl` to one of LLVM's machine outliner's helpers keeps
        every register the helper doesn't write: a short straight run to a `ret` that calls nothing."""
        if not DYNAMIC_JUMPS or r == 30 or w & 0xFC000000 != 0x94000000:
            return True
        t = self.fstart + j * 4 + sx(w & 0x3FFFFFF, 26) * 4
        for k in range(32):
            a = t + 4 * k
            if a < 0 or a + 4 > len(self.img):
                return True
            x = struct.unpack_from("<I", self.img, a)[0]
            if x & 0xFFFFFC1F == 0xD65F0000:              # ret
                return False
            if (x >> 25) & 0xE == 0xA and x >> 20 != 0xD53:  # any other branch: not a plain helper
                return True
            if r in gpr_defs(x):
                return True
        return True

    def analyze_tables(self):
        """Resolve each `br` of the current function that is a compiler jump-table dispatch:

            ldrsw off, [table, idx, lsl #2] ; add t, off, table ; br t

        Entries are 32-bit offsets from the table. The table address is often hoisted into a
        callee-saved register far from the dispatch, so it is found by walking definitions
        backwards over the function's direct control-flow edges: every definition reached
        must evaluate to the same link-time constant. Table edges themselves are not added to
        the graph - whatever lies behind a case block is the dispatch that jumped to it, which
        the walk reaches anyway. A table's length is bounded by the next table of the same
        function (the compiler lays them out back to back) and by its entries staying inside
        the function; an over-long table only adds cases that are never taken."""
        ws, n = self.words, len(self.words)
        self.table_at = {}
        brs = [i for i, w in enumerate(ws) if w & 0xFFFFFC1F == 0xD61F0000]
        if not brs:
            return
        falls, preds = [True] * n, {}
        for i, w in enumerate(ws):
            t = None
            if w & 0x7C000000 == 0x14000000:
                if not w >> 31:
                    falls[i], t = False, i + sx(w & 0x3FFFFFF, 26)
            elif w & 0x7E000000 == 0x34000000 or w & 0xFF000010 == 0x54000000:
                t = i + sx((w >> 5) & 0x7FFFF, 19)
            elif w & 0x7E000000 == 0x36000000:
                t = i + sx((w >> 5) & 0x3FFF, 14)
            elif w & 0xFFFFFC1F in (0xD65F0000, 0xD61F0000) or w >> 16 == 0 or w == 0xE7FFDEFE:
                falls[i] = False
            if t is not None and 0 <= t < n:
                preds.setdefault(t, []).append(i)

        def before(i):
            return ([i - 1] if i and falls[i - 1] else []) + preds.get(i, [])

        def reach(r, i, strict, depth=0):
            """Link-time constants xR can hold on entry to instruction i.

            Strict: None unless every definition reaching i is such a constant. Lenient: just
            the constants found, ignoring paths that end in a call clobber, a non-constant
            definition or the function entry - the graph has infeasible paths (e.g. the
            fall-through after a call that never returns), so callers must validate."""
            if depth > 3 or i == 0:
                return None if strict else set()
            values, seen, stack = set(), set(), before(i)
            while stack:
                j = stack.pop()
                if j in seen:
                    continue
                seen.add(j)
                w = ws[j]
                if (w >> 25) & 0xE == 0xA and w >> 20 != 0xD53:
                    if (w & 0xFC000000 == 0x94000000 or w & 0xFFFFFC1F == 0xD63F0000) and (r <= 18 or r == 30) and \
                            self.call_writes(w, j, r):
                        if strict:
                            return None
                        continue
                elif r in gpr_defs(w):
                    pc = self.fstart + j * 4
                    if w & 0x1F000000 == 0x10000000:              # adr / adrp
                        imm = sx((((w >> 5) & 0x7FFFF) << 2) | ((w >> 29) & 3), 21)
                        values.add((pc & ~0xFFF) + (imm << 12) if w >> 31 else pc + imm)
                        continue
                    if w & 0xFFC00000 == 0x91000000:              # add xR, xS, #imm
                        src, add = reach((w >> 5) & 31, j, strict, depth + 1), (w >> 10) & 0xFFF
                    elif w & 0xFFE0FFE0 == 0xAA0003E0:            # mov xR, xS
                        src, add = reach((w >> 16) & 31, j, strict, depth + 1), 0
                    else:
                        src = None
                    if strict and (src is None or len(src) != 1):
                        return None
                    values.update(v + add for v in src or ())
                    continue
                if j == 0:
                    if strict:
                        return None
                    continue
                stack += before(j)
            return values

        def entry(table, k):
            """Target of table entry k, if it is a plausible case label of this function."""
            at = table + 4 * k
            if table & 3 or at < 0 or at + 4 > len(self.img):
                return None
            t = table + struct.unpack_from("<i", self.img, at)[0]
            return t if self.fstart <= t < self.fend and not t & 3 else None

        def resolve(i, first):
            """The table address the dispatch at index i reads, or None."""
            j = self.find_def((ws[i] >> 5) & 31, i)
            if j is None or ws[j] & 0xFFE0FC00 != 0x8B000000:     # add xT, xA, xB
                return None
            r1, r2 = (ws[j] >> 5) & 31, (ws[j] >> 16) & 31
            for off, other in ((r1, r2), (r2, r1)):
                k = self.find_def(off, j)
                if k is None:
                    continue
                load = ws[k]
                if load & 0xFFE00C00 != 0xB8A00800 or not (load >> 12) & 1:
                    continue
                base = (load >> 5) & 31   # the table, as the load addressed it
                self.table_like += first
                looked.add(i)
                tables = reach(base, k, True)
                strict = bool(tables) and len(tables) == 1
                if not strict:
                    tables = {t for t in reach(base, k, False) if entry(t, 0) is not None}
                if len(tables) == 1:
                    table = next(iter(tables))
                    # The add's other operand must hold that same table address. Usually it is
                    # the load's base register itself; sometimes a copy made before the load
                    # overwrote the original.
                    again = self.find_def(other, j)
                    same = other == base and off != base and (again is None or again < k)
                    if not same:
                        held = reach(other, j, True)
                        if not held or len(held) != 1:
                            held = reach(other, j, False)
                        same = held == {table}
                    if same and entry(table, 0) is not None:
                        self.assumed += not strict
                        return table
                return None
            return None

        def small(i, first):
            """The other form (LLVM's for small tables, as in Rust code): entries of 1 or 2 bytes,
            each a count of instructions past an anchor the code takes with adr:
                adr xT, table ; adr xA, anchor ; ldrb/ldrh wE, [xT, xI] ; add xA, xA, xE, lsl #2 ; br xA
            (anchor, table, entry size, signed, shift), or None."""
            j = self.find_def((ws[i] >> 5) & 31, i)
            if j is None or ws[j] & 0xFFE00000 != 0x8B000000:      # add xD, xN, xM, lsl #s
                return None
            shift, rn_, rm_ = (ws[j] >> 10) & 63, (ws[j] >> 5) & 31, (ws[j] >> 16) & 31
            k = self.find_def(rm_, j)
            if k is None:
                return None
            load = ws[k]
            # ldrb / ldrh (register), or ldrsw (register, lsl #2): a debug build's table of 32-bit
            # offsets from an anchor of its own (adr xA, .), not from the table
            size, signed = {0x38600800: (1, False), 0x78600800: (2, False), 0xB8A00800: (4, True)}.get(load & 0xFFE00C00, (0, False))
            if not size:
                return None
            if i not in looked:
                self.table_like += first
                looked.add(i)
            anchor = reach(rn_, j, True)
            table = reach((load >> 5) & 31, k, True)
            if not anchor or len(anchor) != 1 or not table or len(table) != 1:
                guessed[i] = frozenset(reach((load >> 5) & 31, k, False))
                return None
            spec = (next(iter(anchor)), next(iter(table)), size, signed, shift)
            return spec if small_targets(spec, len(self.img)) else None

        def small_targets(spec, limit):
            """A small table's targets: its entries up to `limit`, each leading into the function
            (the first that doesn't, or that leads between two of its instructions, ends it)."""
            anchor, table, size, signed, shift = spec
            targets = set()
            for e in range(min({1: 256, 2: 4096, 4: 4096}[size], (min(limit, len(self.img)) - table) // size)):
                at = table + e * size
                t = anchor + (int.from_bytes(self.img[at:at + size], "little", signed=signed) << shift)
                if not self.fstart <= t < self.fend or t & 3:   # (past the table's end: no instruction there)
                    break
                targets.add(t)
            return targets

        def large_targets(table, limit):
            targets = set()
            for e in range((min(limit, len(self.img), table + 4 * 4096) - table) // 4):
                t = entry(table, e)
                if t is None:
                    break
                targets.add(t)
            return targets

        def tables_found(guesses=()):
            """{index of `br`: targets} of the tables found so far, each ending where the next
            table of the function starts (the compiler lays them out back to back). A small
            table's entries can't show where it ends, and ones read past it are the next table's
            cases: edges from the wrong dispatch, which hide the definitions behind the right one.
            `guesses`: where tables not found yet may start, ending tables for the graph only (a
            wrong one could cut a table short; an over-long table only adds cases never taken)."""
            starts = sorted(set(bases.values()) | {s[1] for s in smalls.values()} | set(guesses))

            def limit(table):
                nxt = bisect.bisect_right(starts, table)
                return starts[nxt] if nxt < len(starts) else len(self.img)
            out = {i: large_targets(t, limit(t)) for i, t in bases.items()}
            out.update((i, small_targets(s, limit(s[1]))) for i, s in smalls.items())
            return out

        # Case blocks are reached only through their table, so a dispatch inside a case of
        # another table cannot see the definitions before that table until its edges exist:
        # resolve in passes, the graph's table edges made again after each from every table found
        # so far (small tables' too: in Rust code one match's case is often another's dispatch).
        # The small tables still to find are where the found ones may end: the table addresses
        # their dispatches could read (lenient) end tables for the graph, and a pass that changes
        # those guesses goes again even if it found nothing.
        plain = {t: list(p) for t, p in preds.items()}
        bases, smalls, pending, looked = {}, {}, list(brs), set()
        guessed, guesses = {}, set()
        for attempt in range(8):
            found = 0
            for i in pending:
                table = resolve(i, attempt == 0)
                if table is not None:
                    bases[i], found = table, found + 1
                    continue
                spec = small(i, attempt == 0)
                if spec:
                    smalls[i], found = spec, found + 1
            pending = [i for i in pending if i not in bases and i not in smalls]
            now = {t for i in pending for t in guessed.get(i, ())}
            if not found and now <= guesses:
                break
            guesses |= now
            preds.clear()
            preds.update((t, list(p)) for t, p in plain.items())
            for i, targets in tables_found(guesses).items():
                for t in targets:
                    ti = (t - self.fstart) // 4
                    if 0 <= ti < n:
                        preds.setdefault(ti, []).append(i)
            if not pending:
                break
        for i in pending:
            if i in looked:
                self.unresolved.append(self.fstart + i * 4)
        self.table_at.update(tables_found())

        # A Skyline plugin's dispatch that is still not resolved goes anywhere in its function: every
        # instruction a case (SSBU_DYNAMIC_JUMPS, which recomp.py sets for modules without an unwind
        # table, whose tables come in more forms than the game's compiler makes).
        if DYNAMIC_JUMPS:
            for i in pending:
                pc = self.fstart + i * 4
                if pc in self.unresolved and i not in self.table_at:
                    self.table_at[i] = set(range(self.fstart, self.fend, 4))
                    self.unresolved.remove(pc)

    # ------------------------------------------------------------------ loads / stores
    def load_store(self, w, pc):
        group, vec = (w >> 27) & 7, (w >> 26) & 1
        size, rn, rt = w >> 30, (w >> 5) & 31, w & 31
        base = reg(rn, 1, sp=True)
        if group == 1:
            if vec:
                return self.simd_ldst(w, base)
            if (w >> 24) & 3:
                raise Unsupported("reserved load/store")
            return self.exclusive(w, size, base, rt)
        if group == 3 and not (w >> 24) & 3:   # literal
            addr = pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
            if vec:
                if size > 2:
                    raise Unsupported("reserved literal load")
                return f"ldv{32 << size}(c, {rt}, {const(self.base +addr)});"
            if size == 3:
                return ";"
            if not 0 <= addr <= len(self.img) - (8 if size == 1 else 4):   # data taken for code
                raise Unsupported("literal outside the module")
            v = struct.unpack_from("<I" if size == 0 else "<i" if size == 2 else "<Q", self.img, addr)[0]
            return wr(rt, 1, const(v))
        if group == 5:   # pair
            mode, load, rt2 = (w >> 23) & 3, (w >> 22) & 1, (w >> 10) & 31
            if vec:
                if size > 2:
                    raise Unsupported("reserved pair")
                bits, signed = 32 << size, False
            else:
                if size == 3 or (size == 1 and not load):
                    raise Unsupported("reserved pair")
                bits, signed = (64, False) if size == 2 else (32, size == 1)
            imm = sx((w >> 15) & 0x7F, 7) * (bits // 8)
            first = self.access(vec, load, bits, signed, 1, rt, "a_")
            second = self.access(vec, load, bits, signed, 1, rt2, f"a_ + {bits // 8}")
            if mode == 1:
                return f"{{ u64 a_ = {base}; {first} {second} {base} = a_ + {const(imm)}; }}"
            if mode == 3:
                return f"{{ u64 a_ = {base} + {const(imm)}; {first} {second} {base} = a_; }}"
            return f"{{ u64 a_ = {base} + {const(imm)}; {first} {second} }}"
        if group != 7:
            raise Unsupported("reserved load/store")

        opc = (w >> 22) & 3
        if vec:
            if opc >= 2 and size:
                raise Unsupported("reserved simd load/store")
            bits, load, signed, to64 = (128 if opc >= 2 else 8 << size), opc & 1, False, 1
        else:
            bits, load = 8 << size, opc != 0
            signed, to64 = opc >= 2, opc != 3
            if opc == 2 and size == 3:   # prfm, and in the same opc: 64-bit LSE acquire forms, ldapr x, ldrab
                if (w >> 24) & 1 or (w >> 10) & 3 == (2 if (w >> 21) & 1 else 0):   # prfm (imm, reg), prfum
                    if not (w >> 24) & 1 and (w >> 21) & 1 and not (w >> 14) & 1:
                        raise Unsupported("reserved register-offset extend")   # (as for every other load)
                    return ";"
                if not (w >> 21) & 1:
                    raise Unsupported("reserved load/store")
                raise Unsupported("atomic memory operation (LSE)" if (w >> 10) & 3 == 0 else "pointer-auth load")
            if opc == 3 and size >= 2:   # (32- and 64-bit LSE acquire-release forms there, ldrab with a negative offset, the rest reserved)
                mode, idx = (w >> 10) & 3, not (w >> 24) & 1 and (w >> 21) & 1
                if idx and mode == 0:
                    raise Unsupported("atomic memory operation (LSE)")
                raise Unsupported("pointer-auth load" if idx and size == 3 and mode & 1 else "reserved load/store")
        scale = bits.bit_length() - 4
        if (w >> 24) & 1:
            return self.access(vec, load, bits, signed, to64, rt, f"{base} + {const(((w >> 10) & 0xFFF) << scale)}")
        mode = (w >> 10) & 3
        if not (w >> 21) & 1:
            imm = const(sx((w >> 12) & 0x1FF, 9))
            if mode == 0:
                return self.access(vec, load, bits, signed, to64, rt, f"{base} + {imm}")
            if mode == 2:
                raise Unsupported("unprivileged load/store")
            act = self.access(vec, load, bits, signed, to64, rt, "a_")
            if mode == 1:
                return f"{{ u64 a_ = {base}; {act} {base} = a_ + {imm}; }}"
            return f"{{ u64 a_ = {base} + {imm}; {act} {base} = a_; }}"
        if mode != 2:
            raise Unsupported("atomic memory operation (LSE)" if mode == 0 else "pointer-auth load")
        option = (w >> 13) & 7
        if not option & 2:
            raise Unsupported("reserved register-offset extend")
        off = extended((w >> 16) & 31, option, scale if (w >> 12) & 1 else 0, 1)
        return self.access(vec, load, bits, signed, to64, rt, f"{base} + {off}")

    @staticmethod
    def access(vec, load, bits, signed, to64, rt, addr):
        if vec:
            return f"{'ldv' if load else 'stv'}{bits}(c, {rt}, {addr});"
        if not load:
            return f"st{bits}({addr}, (u{bits}){reg(rt)});"
        if not signed:
            return wr(rt, 1, f"ld{bits}({addr})")
        if bits == 64:
            return wr(rt, 1, f"ld64({addr})")
        return wr(rt, 1, f"({'u64)(i64' if to64 else 'u32)(i32'})(i{bits})ld{bits}({addr})")

    def exclusive(self, w, size, base, rt):
        o2, load, o1, rs = (w >> 23) & 1, (w >> 22) & 1, (w >> 21) & 1, (w >> 16) & 31
        bits = 8 << size
        if o1:
            if o2 or size < 2:   # cas, casp: LSE (ARMv8.1), not on the console's CPU
                raise Unsupported("compare-and-swap (LSE)")
            return self.exclusive_pair(w, size, base, rt, rs)
        if o2:   # ldar / stlr (and ldlar / stllr): accesses with ordering guarantees (recomp.h lda, sta)
            if load:
                return wr(rt, 1, f"lda{bits}({base})")
            return f"sta{bits}({base}, (u{bits}){reg(rt)});"
        if load:   # ldxr, or with o0 ldaxr: the load also an acquire
            ld = "lda" if (w >> 15) & 1 else "ld"
            return f"{{ ex_a = {base}; ex_v = {ld}{bits}(ex_a); {wr(rt, 1, 'ex_v')} }}"
        ok = f"({base} == ex_a && cas{bits}(ex_a, ex_v, {reg(rt)}))"
        return f"{{ u32 ok_ = {ok}; ex_a = 0; {wr(rs, 0, '!ok_')} }}"

    @staticmethod
    def exclusive_pair(w, size, base, rt, rs):
        """ldxp / ldaxp / stxp / stlxp, as ldxr / stxr above. Two W registers are one 8-byte
        exclusive, Rt the low half. Two X registers are one 16-byte location (recomp.h's ld128,
        lda128, cas128), its second doubleword kept in ex_w. Arm leaves some forms CONSTRAINED
        UNPREDICTABLE; these get one of the outcomes it allows. A status register that is also
        Rt, Rt2 or Rn: every operand is read before the status is written, so the original values
        go to the original address (as stxr here). An ldxp with Rt == Rt2: the register gets the
        high half, an UNKNOWN value (as ldp here). A misaligned address faults on the console;
        here it is not checked (the 16-byte atomics fault on it too, the 8-byte ones may not)."""
        load, rt2, ordered = (w >> 22) & 1, (w >> 10) & 31, (w >> 15) & 1
        ld = "lda" if ordered else "ld"
        if size == 2:
            if load:
                return f"{{ ex_a = {base}; ex_v = {ld}64(ex_a); {wr(rt, 0, 'ex_v')} {wr(rt2, 0, 'ex_v >> 32')} }}"
            ok = f"({base} == ex_a && cas64(ex_a, ex_v, (u64){reg(rt2, 0)} << 32 | {reg(rt, 0)}))"
        else:
            if load:
                return (f"{{ ex_a = {base}; u128 p_ = {ld}128(ex_a); ex_v = (u64)p_; ex_w = (u64)(p_ >> 64); "
                        f"{wr(rt, 1, 'ex_v')} {wr(rt2, 1, 'ex_w')} }}")
            ok = f"({base} == ex_a && cas128(ex_a, ex_v, ex_w, {reg(rt)}, {reg(rt2)}))"
        return f"{{ u32 ok_ = {ok}; ex_a = 0; {wr(rs, 0, '!ok_')} }}"

    # ------------------------------------------------------------------ scalar floating point
    def fp(self, w):
        rm, rn, rd = (w >> 16) & 31, (w >> 5) & 31, w & 31
        ftype = (w >> 22) & 3
        if w & 0xFF000000 == 0x1F000000:   # fmadd family
            if ftype > 1:
                raise Unsupported("fp: half precision")
            p = "SD"[ftype]
            n, m, a = f"R{p}({rn})", f"R{p}({rm})", f"R{p}({(w >> 10) & 31})"
            o1, o0 = (w >> 21) & 1, (w >> 15) & 1
            if o1 != o0:
                n = f"-{n}"
            if o1:
                a = f"-{a}"
            # (a NaN result: Arm's, from the addend and multiplicands as negated: recomp.h's fnan3)
            return f"w{p}(c, {rd}, fnan3{p}({'fmaf' if ftype == 0 else 'fma'}({n}, {m}, {a}), {a}, {n}, {m}));"
        if w & 0x7F200000 != 0x1E200000:
            if w & 0x7F200000 == 0x1E000000:
                return self.fp_fixed(w)
            return self.simd(w)
        sf = w >> 31
        if (w >> 10) & 0x3F == 0:
            return self.fp_int(w, sf, ftype, rn, rd)
        low = (w >> 10) & 0x3F
        if not sf and low & 0x1F == 0x10 and (ftype == 3 or (w >> 15) & 0x3F == 7):
            return self.fp_half(ftype, (w >> 15) & 0x3F, rn, rd)
        if sf or ftype > 1:
            raise Unsupported("fp: half precision" if ftype == 3 and not sf else "simd: reserved")
        p, f = "SD"[ftype], ("f32", "f64")[ftype]
        sfx = "f" if ftype == 0 else ""
        a, b = f"R{p}({rn})", f"R{p}({rm})"
        if low & 0x1F == 0x10:   # one-source
            opcode = (w >> 15) & 0x3F
            if opcode == 0:
                return f"w{p}(c, {rd}, {a});"
            simple = {1: f"fabs{sfx}({a})", 2: f"-{a}", 3: f"fnan1{p}(sqrt{sfx}({a}), {a})", 8: f"__builtin_roundeven{sfx}({a})",
                      9: f"ceil{sfx}({a})", 10: f"floor{sfx}({a})", 11: f"trunc{sfx}({a})",
                      12: f"round{sfx}({a})", 14: f"rint{sfx}({a})", 15: f"nearbyint{sfx}({a})"}
            if opcode in simple:
                return f"w{p}(c, {rd}, {simple[opcode]});"
            if opcode == 4 and ftype == 1:
                return f"wS(c, {rd}, (f32){a});"
            if opcode == 5 and ftype == 0:
                return f"wD(c, {rd}, (f64){a});"
            raise Unsupported("fp: one-source op")
        if low & 0xF == 8:       # compare
            if (w >> 14) & 3 or w & 7:
                raise Unsupported("reserved fp compare")
            other = "0" if (w >> 3) & 1 else b
            return (f"{{ {f} a_ = {a}, b_ = {other}; nf = a_ < b_; zf = a_ == b_; cf = !(a_ < b_); "
                    f"vf = (a_ != a_) | (b_ != b_); }}")
        if low & 7 == 4:         # immediate
            if w & 0x3E0:
                raise Unsupported("reserved fp immediate")
            return f"w{p}(c, {rd}, {fp_imm8((w >> 13) & 0xFF).hex()}{sfx});"
        cond = CONDS[(w >> 12) & 15]
        if low & 3 == 1:         # fccmp
            nzcv = w & 15
            return (f"if ({cond}) {{ {f} a_ = {a}, b_ = {b}; nf = a_ < b_; zf = a_ == b_; cf = !(a_ < b_); "
                    f"vf = (a_ != a_) | (b_ != b_); }} else {{ nf = {nzcv >> 3}; zf = {(nzcv >> 2) & 1}; "
                    f"cf = {(nzcv >> 1) & 1}; vf = {nzcv & 1}; }}")
        if low & 3 == 3:         # fcsel
            return f"w{p}(c, {rd}, {cond} ? {a} : {b});"
        if low & 3 != 2:
            raise Unsupported("reserved fp encoding")
        opcode = (w >> 12) & 15
        nan = f"fnan2{p}({{}}, {a}, {b})"   # (a NaN result: Arm's, from a and b)
        ops = {0: nan.format(f"{a} * {b}"), 1: nan.format(f"{a} / {b}"), 2: nan.format(f"{a} + {b}"),
               3: nan.format(f"{a} - {b}"), 4: f"fmax{p}({a}, {b})", 5: f"fmin{p}({a}, {b})", 6: f"fmaxnm{p}({a}, {b})",
               7: f"fminnm{p}({a}, {b})", 8: "-" + nan.format(f"{a} * {b}")}
        if opcode not in ops:
            raise Unsupported("reserved fp two-source")
        return f"w{p}(c, {rd}, {ops[opcode]});"

    def fp_int(self, w, sf, ftype, rn, rd):
        rmode, opcode = (w >> 19) & 3, (w >> 16) & 7
        isz = "64" if sf else "32"
        if opcode in (6, 7):   # fmov between general and fp registers
            if rmode == 0 and (sf, ftype) in ((0, 0), (1, 1)):
                lane = "d[0]" if sf else "s[0]"
                if opcode == 6:
                    return wr(rd, 1, f"(u64)c->v[{rn}].{lane}")
                return f"{{ c->v[{rd}].d[0] = {reg(rn, sf)}; c->v[{rd}].d[1] = 0; }}"
            if rmode == 1 and sf and ftype == 2:
                return wr(rd, 1, f"c->v[{rn}].d[1]") if opcode == 6 else f"c->v[{rd}].d[1] = {reg(rn)};"
            raise Unsupported("fp: fmov variant")
        if ftype > 1:
            raise Unsupported("fp: half precision")
        p = "SD"[ftype]
        f = ("f32", "f64")[ftype]
        if rmode == 0 and opcode in (2, 3):
            src = f"({'i' if opcode == 2 else 'u'}{isz}){reg(rn, sf)}"
            return f"w{p}(c, {rd}, ({f}){src});"
        rounding = {(3, 0): "{}", (3, 1): "{}", (0, 0): "__builtin_roundeven({})", (0, 1): "__builtin_roundeven({})",
                    (1, 0): "ceil({})", (1, 1): "ceil({})", (2, 0): "floor({})", (2, 1): "floor({})",
                    (0, 4): "round({})", (0, 5): "round({})"}.get((rmode, opcode))
        if rounding is None:
            raise Unsupported("fp: conversion variant")
        fn = f"f2{'u' if opcode & 1 else 'i'}{isz}"
        return wr(rd, sf, f"({'u64' if sf else 'u32'}){fn}({rounding.format(f'(f64)R{p}({rn})')})")
