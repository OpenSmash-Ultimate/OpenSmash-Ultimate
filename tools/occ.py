"""occ: OpenSmash's own code compiler (build time, round "own code compiler", 22/12/2026).

Turns a lifted guest function straight into x86-64 machine code in a COFF object, one pass, no C and no LLVM, for the
functions clang does not need to see: the ones never executed in play (tools/coldcode.py's coverage list). Hot code
keeps going through the generated C and clang /O2, so the game's speed does not change; this only takes the cold
part's compile time away.

Exactness. The meaning of every instruction stays the lifter's (tools/lift.py): the analysis is the Lifter's own
(function bounds, labels, jump tables, landing pads, callees, hookable slots), and the instructions are of two kinds:
  - control flow (branches, calls, returns, jump tables, system calls, traps, landing pads): emitted here, each the
    machine form of the C the Lifter writes for it (Emitter.branch mirrors Lifter.branch line by line);
  - everything else: the Lifter's own C statement for that instruction, compiled once by clang at /O2 as a small
    helper (oh_<module>_<hash>(Cpu *c, OccF *f)) that this code calls, or, for the integer and memory forms
    occ_native.py knows, the same operation emitted inline (checked against the helper by tools/dev/occtest.py).
Guest registers stay in the context (Cpu) all the time, as SSBU_REGCACHE=0 code keeps them; the flags and the
exclusive monitor (the C path's locals nf, zf, cf, vf, ex_a, ex_v, ex_w) live in this function's frame (OccF), zeroed
at entry as the C path's are. A function compiled here and one compiled by clang call each other freely: both are
`void f_<address>(Cpu *c)` and the context is whole at every call and return.

Frame: push rbx; sub rsp, 0x50 (the unwind info says so: .pdata / .xdata, so host exceptions - the guest's C++
exceptions, rt_eh_filter - unwind through these frames as through clang's). rbx = c; [rsp+0x20] = OccF.
A call that may unwind into a landing pad of the function goes through occ_<module>_padcall, a C helper whose
__try / __except is the C path's own; it returns whether the pad was taken."""
import bisect
import hashlib
import os
import struct
import sys

import occ_x64 as X
from a64 import CONDS, Unsupported, sx
from occ_x64 import RAX, RBX, RCX, RDX, R8, R9

FRAME = 0x50
F = 0x20                                        # the OccF in the frame
NF, ZF, CF, VF = F, F + 4, F + 8, F + 12        # u32 each
EX_A, EX_V, EX_W = F + 16, F + 24, F + 32       # u64 each
XOFF = lambda n: 8 * n                          # c->x[n]
SPOFF = 248                                     # c->sp
NOP = 0xD503201F

HELPER_HEAD = """#include "recomp.h"
typedef struct OccF { u32 nf, zf, cf, vf; u64 ex_a, ex_v, ex_w; } OccF;
"""
# (the C path's locals, as the helper sees them: after recomp.h, so only the statements read them)
HELPER_MACROS = "#define nf (f->nf)\n#define zf (f->zf)\n#define cf (f->cf)\n#define vf (f->vf)\n" \
                "#define ex_a (f->ex_a)\n#define ex_v (f->ex_v)\n#define ex_w (f->ex_w)\n"


class Exclude(Exception):
    """This function stays on the C path (a reason in words)."""


def module_tag(base):
    return f"{base:x}"


def helper_name(tag, stmt):
    return f"oh_{tag}_{hashlib.sha1(stmt.encode()).hexdigest()[:16]}"


# The floating-point words occ_opt.c writes inline, once more, for a result with a NaN: the instruction w as the lifter's
# statement does it (lift.py), its operands decoded as it runs. Scalar fadd fsub fmul fdiv fsqrt; fadd fsub fmul fdiv fmla
# fmls on vectors, fmul fmla fmls by element.
FP_C = """#define OCC_LANES(T, n, RT) for (int i = 0; i < n; i++) { T y = b.RT[ix < 0 ? i : ix]; r.RT[i] = \\
        op == 0 ? a.RT[i] + y : op == 1 ? a.RT[i] - y : op == 2 ? a.RT[i] * y : op == 3 ? a.RT[i] / y : \\
        op == 4 ? FMA(a.RT[i], y, d.RT[i]) : FMA(-a.RT[i], y, d.RT[i]); }
void occ_@_fp(Cpu *c, u32 w) {
    int rd = w & 31, rn = w >> 5 & 31, rm = w >> 16 & 31, dbl = w >> 22 & 1, op, ix = -1;
    if ((w & 0xFFA00000) == 0x1E200000) {
        if ((w >> 10 & 31) == 16) { if (dbl) wD(c, rd, fnan1D(sqrt(RD(rn)), RD(rn))); else wS(c, rd, fnan1S(sqrtf(RS(rn)), RS(rn))); return; }
        if (dbl) { f64 a = RD(rn), b = RD(rm); switch (w >> 12 & 15) {
            case 0: wD(c, rd, fnan2D(a * b, a, b)); return; case 1: wD(c, rd, fnan2D(a / b, a, b)); return;
            case 2: wD(c, rd, fnan2D(a + b, a, b)); return; default: wD(c, rd, fnan2D(a - b, a, b)); return; } }
        f32 a = RS(rn), b = RS(rm); switch (w >> 12 & 15) {
            case 0: wS(c, rd, fnan2S(a * b, a, b)); return; case 1: wS(c, rd, fnan2S(a / b, a, b)); return;
            case 2: wS(c, rd, fnan2S(a + b, a, b)); return; default: wS(c, rd, fnan2S(a - b, a, b)); return; }
    }
    V128 a = c->v[rn], b = c->v[rm], d = c->v[rd], r = {0};
    if (w >> 24 & 1) { ix = (w >> 11 & 1) << 1 | (w >> 21 & 1); op = (w >> 12 & 15) == 9 ? 2 : w >> 14 & 1 ? 5 : 4; }
    else switch (w >> 10 & 63) { case 0x35: op = w >> 23 & 1; break; case 0x37: op = 2; break; case 0x3F: op = 3; break; default: op = w >> 23 & 1 ? 5 : 4; }
    int form = op == 5 ? 3 | RT_VNAN_NEG : op == 4 ? 3 : 2;
#define FMA fma
    if (dbl) { OCC_LANES(f64, 2, g) if (rt_nan_any64(&r)) r = rt_vnanD(r, a, b, d, form, ix); }
#undef FMA
#define FMA fmaf
    else { OCC_LANES(f32, (w >> 30 & 1 ? 4 : 2), f) if (rt_nan_any32(&r)) r = rt_vnanS(r, a, b, d, form, ix); }
#undef FMA
    c->v[rd] = r;
}
"""


# Linux: how an exception (runtime/linux/eh.cpp) comes to a landing pad of a function occ_opt.c wrote. The unwinder asks this
# for each such frame that has pads (.eh_frame names it), with the function's pad table (occ_opt.c, .rodata.occ_pads): which
# call the frame is at, then the filter the C path's catch asks, with the guest SP the frame keeps. So a frame that is not the
# one is passed as it stands, and one that is is entered at its stub with the exception, which occ_<tag>_caught ends.
PERSONALITY_C = """#if defined(__linux__) && defined(__x86_64__)
#include <unwind.h>
typedef struct { u32 begin, end, land, any; u64 lp; } OccPad;
void *__cxa_begin_catch(void *);
void __cxa_end_catch(void);
void occ_@_caught(void *e) { __cxa_begin_catch(e); __cxa_end_catch(); }
_Unwind_Reason_Code occ_@_personality(int version, _Unwind_Action what, _Unwind_Exception_Class kind, struct _Unwind_Exception *e, struct _Unwind_Context *at) {
    const u32 *head = (const u32 *)_Unwind_GetLanguageSpecificData(at);   /* pads, where the frame keeps the guest SP */
    if (version != 1) return _URC_FATAL_PHASE1_ERROR;
    if (!head || kind != 0x474E5543432B2B00ull || what & _UA_FORCE_UNWIND) return _URC_CONTINUE_UNWIND;   /* ("GNUCC++": only rt_eh_raise throws) */
    if (!(what & (_UA_SEARCH_PHASE | _UA_HANDLER_FRAME))) return _URC_CONTINUE_UNWIND;
    u64 start = _Unwind_GetRegionStart(at), ip = _Unwind_GetIP(at) - 1 - start;
    const OccPad *p = (const OccPad *)(head + 2);
    for (u32 k = 0; k < head[0]; k++) if (ip >= p[k].begin && ip < p[k].end) {
        if (what & _UA_HANDLER_FRAME) { _Unwind_SetGR(at, 0, (u64)e); _Unwind_SetIP(at, start + p[k].land); return _URC_INSTALL_CONTEXT; }
        u64 sp = p[k].any ? ~0ull : *(const u64 *)(_Unwind_GetCFA(at) + head[1]);
        return rt_eh_filter((const RtEhSignal *)(e + 1), sp, p[k].lp) ? _URC_HANDLER_FOUND : _URC_CONTINUE_UNWIND;
    }
    return _URC_CONTINUE_UNWIND;
}
#endif
"""


def support_c(tag):
    """The module's support functions, C (the C path's own constructs, compiled by clang)."""
    if os.environ.get("SSBU_OCC_SYSTEM", sys.platform).startswith("linux"):   # (padcall, padlookup: tools/occ.py's own code, Windows only)
        return f"GuestFn *occ_{tag}_target(u64 a, RtCache *k) {{ return rt_target(a, k); }}\n" + (PERSONALITY_C + FP_C).replace("@", tag)
    return (f"int occ_{tag}_padcall(Cpu *c, GuestFn *fn, u64 sp, u64 lp) {{ int lp_ = 0; "
            f"__try {{ fn(c); }} __except (rt_eh_filter(GetExceptionInformation(), sp, lp)) {{ lp_ = 1; }} return lp_; }}\n"
            f"int occ_{tag}_padlookup(Cpu *c, u64 t, u64 sp, u64 lp) {{ int lp_ = 0; "
            f"__try {{ rt_lookup(t)(c); }} __except (rt_eh_filter(GetExceptionInformation(), sp, lp)) {{ lp_ = 1; }} return lp_; }}\n"
            f"GuestFn *occ_{tag}_target(u64 a, RtCache *k) {{ return rt_target(a, k); }}\n" + FP_C.replace("@", tag))


def helpers_c(tag, helpers, support=True):
    """A helper file of the module: the support functions (in one of its files) and one function per distinct statement."""
    out = [HELPER_HEAD, support_c(tag) if support else "", HELPER_MACROS]
    for name, stmt in sorted(helpers.items()):
        out.append(f"void {name}(Cpu *c, OccF *f) {{ {stmt} }}\n")
    return "".join(out)


def eligible(lifter, start, size, inline=(), patches=(), plugins=False):
    """Why a function must stay on the C path, or None. plugins: the caller's compiler passes a plugin's flags on
    (tools/occ_opt.c does, this file does not)."""
    if lifter.xfer and not plugins:
        return "plugin flags transfer"
    if start in lifter.forward:
        return "replaced or wrapped natively"
    if start in lifter.hookable:
        return "hookable"
    if not hasattr(lifter, "occ_points"):   # (sorted once: a few hundred of each, asked for every function)
        lifter.occ_points = sorted(lifter.patches), sorted(lifter.inline)
    for some, why in zip(lifter.occ_points, ("code patch", "inline hook point")):
        k = bisect.bisect_left(some, start)
        if k < len(some) and some[k] < start + size:
            return why
    if size < 4:
        return "empty"
    return None


class Emitter:
    """Machine code for the functions of one object (chunk)."""

    def __init__(self, lifter, native=None):
        self.L = lifter
        self.tag = module_tag(lifter.base)
        self.a = X.Asm()
        self.helpers = {}        # name -> statement
        self.defined = []        # (symbol, start offset, end offset)
        self.undefined = set()
        self.rdata = bytearray()
        self.rdata_at = {}       # string -> offset
        self.data = bytearray()  # RtCache slots
        self.native = native     # occ_native.Native, or None: every statement through its helper
        self.stats = {"helper_calls": 0, "native": 0}
        self._tables = []        # (offset, [label keys]) of the jump tables, filled in at the end
        self.callees = set()     # (every function the compiled ones call, as lift_function returns them)
        self.traps = 0           # (instructions not translated)

    # ------------------------------------------------------------------ small pieces
    def string(self, s):
        if s not in self.rdata_at:
            self.rdata_at[s] = len(self.rdata)
            self.rdata += s.encode() + b"\0"
            while len(self.rdata) % 8:
                self.rdata += b"\0"
        return self.rdata_at[s]

    def sym(self, name):
        self.undefined.add(name)
        return name

    def epilogue(self):
        self.a.raw(b"\x48\x83\xC4", FRAME, b"\x5B")   # add rsp, FRAME; pop rbx

    def ret(self):
        self.epilogue()
        self.a.ret()

    def trap(self, pc_value=None, why="", pc_reg=None):
        """rt_trap(c, pc, why): pc a constant or the register value already in pc_reg (rdx)."""
        a = self.a
        if pc_reg is None:
            a.mov_ri(RDX, pc_value)
        a.mov_rr(RCX, RBX)
        a.lea_rip_sym(R8, ".rdata", self.string(why))
        a.call_sym(self.sym("rt_trap"))
        a.raw(0xCC)   # (never reached: rt_trap does not return. The return address must lie in this function, where the
                      # unwinder looks its frame up; without this it may be the next one's)

    def load_x(self, reg, n, w=1):
        """reg = guest register n as the Lifter's reg(n, sf) reads it (31: zero)."""
        if n == 31:
            self.a.alu_rr("xor", reg, reg, 0)
        else:
            self.a.load(reg, (RBX, XOFF(n)), 8 if w else 4)

    def callee_target(self, target):
        """Emit rax = what a call to the function at target runs, or return the symbol for a direct call."""
        L = self.L
        if target in L.hookable:
            slot = f"rt_hook_{L.base + target:x}"
            self.a.load_rip_sym(RAX, self.sym(slot), 8)   # RT_HOOK: the slot (acquire: a plain load on x86)
            return None
        return self.sym(f"f_{L.base + target:x}")

    # ------------------------------------------------------------------ statements
    def stmt(self, text, w, pc):
        if text == ";":
            return
        if self.native is not None and self.native.emit(self, text, w, pc):
            self.stats["native"] += 1
            return
        name = helper_name(self.tag, text)
        self.helpers[name] = text
        a = self.a
        a.mov_rr(RCX, RBX)
        a.lea(RDX, (X.RSP, F))
        a.call_sym(self.sym(name))
        self.stats["helper_calls"] += 1

    # ------------------------------------------------------------------ function
    def function(self, start, size):
        """Emit one function; raises Exclude (nothing kept) when it must stay on the C path."""
        L, a = self.L, self.a
        mark = (len(a.b), len(a.relocs), len(a.fix), dict(self.helpers), set(self.undefined), len(self.data), len(self._tables))
        try:
            self._function(start, size)
        except Exclude:
            a.b = a.b[:mark[0]]
            del a.relocs[mark[1]:]
            del a.fix[mark[2]:]
            self.helpers, self.undefined = mark[3], mark[4]
            self.data = self.data[:mark[5]]
            del self._tables[mark[6]:]
            raise

    def _function(self, start, size):
        L, a = self.L, self.a
        while len(a.b) % 16:
            a.raw(0xCC)
        begin = a.here()
        # (Lifter.lift_function's set-up, for a function with no patches, forward, inline hooks or switches)
        L.fstart, L.fend = start, start + size
        L.leaders, L.callees, L.exact_sites = set(), set(), set()
        L.words = struct.unpack_from(f"<{size // 4}I", L.img, start)
        L.sites = L.pads.get(start, [])
        L._pad_at = None
        L.leaders.update(lp & ~(1 << 62) for _s, _e, lp in L.sites)
        L.analyze_tables()
        # prologue (the unwind info's: push rbx; sub rsp, FRAME), then c in rbx and the OccF zeroed
        a.raw(0x53, b"\x48\x83\xEC", FRAME)
        a.mov_rr(RBX, RCX)
        a.alu_rr("xor", RAX, RAX, 0)
        for off in range(F, F + 40, 8):
            a.store((X.RSP, off), RAX)
        falls = True
        for i, w in enumerate(L.words):
            L.i = i
            pc = start + i * 4
            a.label(("L", pc))
            try:
                falls = self.insn(w, pc)
            except Unsupported:
                self.traps += 1
                self.trap(L.base + pc, "unsupported")
                falls = True
        if falls and L.fend in L.entries:   # (runs on into the next function: TAIL)
            L.callees.add(L.fend)
            self.tail(L.fend)
        elif falls:
            self.trap(L.base + L.fend, "fell off the end of a function")
        a.resolve()
        self.callees |= L.callees
        self.defined.append((f"f_{L.base + start:x}", begin, a.here()))

    def insn(self, w, pc):
        """Emit one instruction; whether execution may run on to the next (Lifter.insn)."""
        if w == NOP:
            return True
        op0 = (w >> 25) & 0xF
        if op0 in (10, 11):
            return self.branch(w, pc)
        if op0 in (8, 9) or op0 & 5 == 4 or op0 & 7 == 5 or op0 & 7 == 7:
            text, falls = self.L.insn(w, pc)
            if "RT_SETJMP" in text or "goto" in text or "return" in text:
                raise Exclude("control flow inside a statement")
            self.stmt(text, w, pc)
            return falls
        if w >> 16 == 0 or w == 0xE7FFDEFE:
            self.trap(self.L.base + pc, "udf")
            return False
        raise Unsupported("unallocated encoding")

    # ------------------------------------------------------------------ control flow (Lifter.branch, goto, call, ...)
    def goto_action(self, target):
        """What Lifter.goto(target) does: ("label", pc) | ("lookup", addr) | ("tail", target); raises as it does."""
        L = self.L
        if L.fstart <= target < L.fend:
            L.leaders.add(target)
            return ("label", target)
        if not 0 <= target < len(L.img):
            return ("lookup", L.base + target)
        if target in L.entries:
            L.callees.add(target)
            return ("tail", target)
        raise Unsupported("branch into another function's body")

    def do_goto(self, act):
        a = self.a
        if act[0] == "label":
            a.jmp(("L", act[1]))
        elif act[0] == "lookup":
            a.mov_ri(RCX, act[1])
            a.call_sym(self.sym("rt_lookup"))
            a.mov_rr(RCX, RBX)
            self.epilogue()
            a.jmp_r_tail(RAX)
        else:
            self.tail(act[1])

    def tail(self, target):
        a = self.a
        direct = self.callee_target(target)
        a.mov_rr(RCX, RBX)
        self.epilogue()
        if direct:
            a.jmp_sym(direct)
        else:
            a.jmp_r_tail(RAX)

    def cond_goto(self, cc_true, act):
        """if (condition, as the x86 flags just set say cc_true) goto ..."""
        a = self.a
        if act[0] == "label":
            a.jcc(cc_true, ("L", act[1]))
            return
        skip = ("S", a.here())
        a.jcc(cc_true ^ 1, skip)
        self.do_goto(act)
        a.label(skip)

    def flags_cond(self, cond):
        """Set the x86 flags from the frame's nf / zf / cf / vf for CONDS[cond]; return the x86 condition that means
        true. (Each flag is 0 or 1, as the C path's.)"""
        a = self.a
        base = cond >> 1
        if base == 0:      # zf
            a.alu_mi("cmp", (X.RSP, ZF), 0, 0)
            cc = X.NE
        elif base == 1:    # cf
            a.alu_mi("cmp", (X.RSP, CF), 0, 0)
            cc = X.NE
        elif base == 2:    # nf
            a.alu_mi("cmp", (X.RSP, NF), 0, 0)
            cc = X.NE
        elif base == 3:    # vf
            a.alu_mi("cmp", (X.RSP, VF), 0, 0)
            cc = X.NE
        elif base == 4:    # cf && !zf  ->  (cf & ~zf) != 0, as: eax = zf ^ 1; eax &= cf
            a.load(RAX, (X.RSP, ZF), 4)
            a.alu_ri("xor", RAX, 1, 0)
            a.alu_rm("and", RAX, (X.RSP, CF), 0)
            cc = X.NE
        elif base == 5:    # nf == vf
            a.load(RAX, (X.RSP, NF), 4)
            a.alu_rm("cmp", RAX, (X.RSP, VF), 0)
            cc = X.E
        elif base == 6:    # !zf && nf == vf  ->  ((nf ^ vf) | zf) == 0
            a.load(RAX, (X.RSP, NF), 4)
            a.alu_rm("xor", RAX, (X.RSP, VF), 0)
            a.alu_rm("or", RAX, (X.RSP, ZF), 0)
            cc = X.E
        else:
            raise AssertionError(cond)
        return cc ^ 1 if cond & 1 else cc

    def branch(self, w, pc):
        L, a = self.L, self.a
        if (w >> 26) & 0x1F == 5:
            target = pc + (sx(w & 0x3FFFFFF, 26) << 2)
            if w >> 31:
                self.call(target, pc + 4)
                return True
            self.do_goto(self.goto_action(target))
            return False
        if (w >> 25) & 0x3F == 0x1A:   # cbz / cbnz
            target = pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
            act = self.goto_action(target)
            rt, sf = w & 31, w >> 31
            if rt == 31:
                a.alu_rr("xor", RAX, RAX, 0)    # (0 == 0: sets ZF)
            else:
                a.load(RAX, (RBX, XOFF(rt)), 8 if sf else 4)
                a.test_rr(RAX, RAX, sf)
            self.cond_goto(X.NE if (w >> 24) & 1 else X.E, act)
            return True
        if (w >> 25) & 0x3F == 0x1B:   # tbz / tbnz
            bit = ((w >> 31) << 5) | ((w >> 19) & 31)
            target = pc + (sx((w >> 5) & 0x3FFF, 14) << 2)
            act = self.goto_action(target)
            rt = w & 31
            if rt == 31:
                a.alu_rr("xor", RAX, RAX, 0)
            else:
                a.load(RAX, (RBX, XOFF(rt)), 8)
            a.bt_ri(RAX, bit, 1)
            self.cond_goto(X.B if (w >> 24) & 1 else X.AE, act)   # (CF = the bit)
            return True
        if w >> 24 == 0x54 and not (w >> 4) & 1:
            target = pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
            cond = w & 15
            act = self.goto_action(target)
            if cond >= 14:
                self.do_goto(act)
                return False
            self.cond_goto(self.flags_cond(cond), act)
            return True
        if w & 0xFFE0001F == 0xD4000001:   # svc
            a.mov_rr(RCX, RBX)
            a.mov_ri(RDX, (w >> 5) & 0xFFFF)
            a.call_sym(self.sym("rt_svc"))
            return True
        if w >> 24 == 0xD4:
            self.trap(L.base + pc, "exception-generating instruction")
            return False
        if w & 0xFFFFF01F == 0xD503201F:   # hints
            return True
        if w & 0xFFFFF01F == 0xD503301F:   # barriers / clrex
            if (w >> 5) & 7 == 2:
                a.store_imm32((X.RSP, EX_A), 0, 8)
            else:
                a.mfence()   # (__atomic_thread_fence(__ATOMIC_SEQ_CST): clang's mfence)
            return True
        if w & 0xFFFFFC1F == 0xD63F0000:   # blr
            self.call_indirect((w >> 5) & 31, pc + 4)
            return True
        if w & 0xFFFFFC1F == 0xD65F0000:   # ret
            self.ret()
            return False
        if w & 0xFFFFFC1F == 0xD61F0000:   # br
            self.indirect_jump((w >> 5) & 31)
            return False
        if w >> 20 == 0xD53 or w >> 20 == 0xD51:
            self.stmt(L.sysreg(w), w, pc)
            return True
        if w >> 19 == 0x1AA1:
            if (w >> 5) & 0x3FFF == 0x1BA1:
                self.stmt(f"rt_zva({'0ull' if w & 31 == 31 else f'X({w & 31})'});", w, pc)
            return True
        raise Unsupported("system instruction")

    def set_x30(self, ret):
        self.a.mov_ri(RAX, self.L.base + ret)
        self.a.store((RBX, XOFF(30)), RAX)

    def pad(self, ret):
        """(any_sp, landing pad) for a call at ret - 4 (Lifter.landing), or None."""
        return self.L.pad_at(ret - 4)

    def call(self, target, ret):
        L, a = self.L, self.a
        if target in L.setjmp:
            raise Exclude("setjmp")
        hit = self.pad(ret)
        if not 0 <= target < len(L.img):
            # X(30) = ret; rt_lookup(addr)(c);
            if hit:
                self.set_x30(ret)
                self.padcall(hit, lookup=L.base + target)
                return
            self.set_x30(ret)
            a.mov_ri(RCX, L.base + target)
            a.call_sym(self.sym("rt_lookup"))
            a.mov_rr(RCX, RBX)
            a.call_r(RAX)
            return
        L.callees.add(target)
        if target in L.exact_callees:
            L.exact_sites.add(ret - 4)
        self.set_x30(ret)
        direct = self.callee_target(target)
        if hit:
            if direct:
                a.lea_rip_sym(RDX, direct)
            else:
                a.mov_rr(RDX, RAX)
            self.padcall(hit)
            return
        a.mov_rr(RCX, RBX)
        if direct:
            a.call_sym(direct)
        else:
            a.call_r(RAX)

    def padcall(self, hit, lookup=None, lookup_reg=None):
        """The landing site: rdx = the function (or the address to look up) already set unless lookup / lookup_reg;
        r8 = sp_ (SP, or ~0 for a pad that sets its own), r9 = the pad's guest address; if the helper says the pad was
        taken, goto it."""
        L, a = self.L, self.a
        any_sp, lp = hit
        if lookup is not None:
            a.mov_ri(RDX, lookup)
        elif lookup_reg is not None:
            a.mov_rr(RDX, lookup_reg)
        if any_sp:
            a.mov_ri(R8, (1 << 64) - 1)
        else:
            a.load(R8, (RBX, SPOFF), 8)
        a.mov_ri(R9, L.base + lp)
        a.mov_rr(RCX, RBX)
        which = "padlookup" if (lookup is not None or lookup_reg is not None) else "padcall"
        a.call_sym(self.sym(f"occ_{self.tag}_{which}"))
        a.test_rr(RAX, RAX, 0)
        a.jcc(X.NE, ("L", lp))

    def call_indirect(self, rn, ret):
        # { u64 t_ = X(rn); X(30) = ret; rt_lookup(t_)(c); }  (t_ read first: blr x30)
        a = self.a
        hit = self.pad(ret)
        self.load_x(RCX, rn)   # t_ in rcx
        if hit:
            a.mov_rr(RDX, RCX)
            self.set_x30(ret)
            self.padcall(hit, lookup_reg=RDX)
            return
        self.set_x30(ret)   # (rax only: rcx keeps t_)
        a.call_sym(self.sym("rt_lookup"))
        a.mov_rr(RCX, RBX)
        a.call_r(RAX)

    def indirect_jump(self, rn):
        """br: a resolved jump table (switch), a trap, an import stub's cached target, or an indirect tail call."""
        L, a = self.L, self.a
        targets = L.table_at.get(L.i)
        if targets:
            L.tables += 1
            L.leaders |= targets
            self.jump_table(rn, sorted(targets))
            return
        pc = L.fstart + L.i * 4
        if pc in L.unresolved[-8:]:
            self.trap(L.base + pc, "jump table could not be resolved statically")
            return
        L.indirect_tail += 1
        ws = L.words
        if rn == 17 and L.i == 3 and len(ws) == 4 and ws[0] & 0x9F00001F == 0x90000010 and ws[1] & 0xFFC003FF == 0xF9400211:
            # an import stub: { static RtCache k_; GuestFn *t_ = rt_target(X(17), &k_); musttail t_(c); }
            slot = len(self.data)
            self.data += bytes(16)
            self.load_x(RCX, rn)
            a.lea_rip_sym(RDX, ".data", slot)
            a.call_sym(self.sym(f"occ_{self.tag}_target"))
        else:
            self.load_x(RCX, rn)
            a.call_sym(self.sym("rt_lookup"))
        a.mov_rr(RCX, RBX)
        self.epilogue()
        a.jmp_r_tail(RAX)

    def jump_table(self, rn, targets):
        """switch (X(rn)) { case base + t: goto L_t; ... default: rt_trap(c, X(rn), "jump table miss"); }"""
        L, a = self.L, self.a
        lo, hi = targets[0], targets[-1]
        miss = ("M", a.here())
        self.load_x(RAX, rn)
        a.mov_ri(RCX, L.base + lo)
        a.alu_rr("sub", RAX, RCX, 1)
        span = hi - lo
        if span >= 1 << 30:
            raise Exclude("jump table span")
        a.mov_ri(RCX, span)
        a.alu_rr("cmp", RAX, RCX, 1)
        a.jcc(X.A, miss)
        a.raw(b"\xA8\x03")   # test al, 3
        a.jcc(X.NE, miss)
        table = ("T", a.here())
        a.lea_rip_label(RCX, table)
        a.raw(b"\x48\x63\x04\x01")   # movsxd rax, dword [rcx + rax]
        a.alu_rr("add", RAX, RCX, 1)
        a.jmp_r(RAX)
        while len(a.b) % 4:
            a.raw(0xCC)
        a.label(table)
        at = a.here()
        want = set(targets)
        entries = []
        for t in range(lo, hi + 4, 4):
            entries.append(("L", t) if t in want else miss)
        a.b += bytes(4 * len(entries))
        self._tables.append((at, entries))
        a.label(miss)
        self.load_x(RDX, rn)
        self.trap(why="jump table miss", pc_reg=RDX)

    # ------------------------------------------------------------------ the object
    def finish_tables(self):
        a = self.a
        for at, entries in self._tables:
            for k, key in enumerate(entries):
                struct.pack_into("<i", a.b, at + 4 * k, a.labels[key] - at)

    def write(self, path):
        """The COFF object: .text, .rdata, .data, .pdata, .xdata; f_<address> defined for each function."""
        a = self.a
        text = X.Section(".text", X.SCN_TEXT)
        text.data = a.b
        text.relocs = list(a.relocs)
        rdata = X.Section(".rdata", X.SCN_RDATA)
        rdata.data = self.rdata or bytearray(8)
        data = X.Section(".data", X.SCN_DATA)
        data.data = self.data or bytearray(8)
        xdata = X.Section(".xdata", X.SCN_PDATA)
        # UNWIND_INFO v1: prolog 5 bytes, 2 codes: [5: ALLOC_SMALL (FRAME / 8 - 1)], [1: PUSH_NONVOL rbx]
        xdata.data = bytearray(struct.pack("<BBBB", 1, 5, 2, 0) + bytes([5, 2 | ((FRAME // 8 - 1) << 4), 1, 0 | (3 << 4)]))
        pdata = X.Section(".pdata", X.SCN_PDATA)
        for name, begin, end in self.defined:
            off = len(pdata.data)
            pdata.data += struct.pack("<III", begin, end, 0)
            pdata.relocs += [(off, ".text", X.ADDR32NB), (off + 4, ".text", X.ADDR32NB), (off + 8, ".xdata", X.ADDR32NB)]
        sections = [text, rdata, data, xdata, pdata]
        defined = [(name, 1, begin, True) for name, begin, _end in self.defined]
        own = {name for name, _b, _e in self.defined}
        X.write_coff(path, sections, defined, self.undefined - own)


def emit_object(lifter, funcs, path, native=None, log=None):
    """Compile funcs ([(start, size)]) of the lifter's module into the object `path`. Returns (compiled offsets,
    {offset: reason} of those left to the C path, helpers {name: statement}, stats: with "callees", the offsets the
    compiled functions call, and "traps", the instructions not translated)."""
    e = Emitter(lifter, native)
    done, left = [], {}
    for start, size in funcs:
        why = eligible(lifter, start, size)
        if why is None:
            try:
                e.function(start, size)
                done.append(start)
                continue
            except Exclude as x:
                why = str(x)
        left[start] = why
    e.finish_tables()
    if done:
        e.write(path)
    return done, left, e.helpers, {**e.stats, "callees": e.callees, "traps": e.traps}
