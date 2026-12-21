"""Guest vector registers in C locals (SSBU_VCACHE=1, default off): a pass over a lifted function's statements,
run before tools/regcache.py (it reads the same @S@ / @R@ / @F@ / @A@ / @X@ marks, which it leaves in place).

The lifter writes every vector register as the context's c->v[n] (directly, or through recomp.h's wS / wD /
ldvN / stvN / RS / RD). Guest memory is reached through pointers made from integers, which the C compiler cannot
tell apart from the context, so after every guest store it reads every vector register it needs again, and every
write of one is a 16-byte store. Here a function keeps the vector registers it names in V128 locals (v_N), which the
compiler holds in host registers, and the context is brought up to date only where something else may read it:

  calls (@S@ ... @R@: direct, indirect, svc)   every vector register written since the context was last right
                                               ("dirty", a forward dataflow over the statements) before the call;
                                               every one the function names read back after it (the callee may
                                               change any of them: no AArch64 ABI rule is relied on)
  setjmp (@F@) / a landing pad or a longjmp return (@A@)
                                               dirty ones stored before; all read back on the way in
  exits (@X@: return, tail calls, traps)       dirty ones stored

recomp.h's rt_tbl, rt_ldst_multi and rt_ldst_single, which index c->v themselves, become the same work on the locals
(their register numbers are constants in the lifted C): tbl / tbx a function of the locals' values (PRELUDE), ld1-ld4 /
st1-st4 whole registers or byte copies of their elements, in the helpers' order.

Nothing else reads the context's vector registers between those points, so the guest sees the same values: the C is
the same computation with the vector registers held elsewhere. A function whose statements use the context in any
other way is left as it was (None)."""
import os
import re

ALL = (1 << 32) - 1
CALLEE = 0xFF00   # v8-v15 (SSBU_VCACHE=2)
RATIO = float(os.environ.get("SSBU_VCACHE_RATIO", "1"))   # (the rule below; tests)

# the helpers that name a vector register by number, made to take the local instead (PRELUDE)
RE_WFP = re.compile(r"\bw([SD])\(c, (\d+), ")
RE_LDST = re.compile(r"\b(ldv|stv)(8|16|32|64|128)\(c, (\d+), ")
RE_RFP = re.compile(r"\bR([SD])\((\d+)\)")
RE_V = re.compile(r"c->v\[(\d+)\]")
# after the rewrite
RE_LOCAL = re.compile(r"\bv_(\d+)\b")
RE_WRITE = re.compile(r"\bv_(\d+)(?:\.\w+\[[^\]]*\])?\s*(?:[-+*/%&|^]|<<|>>)?=(?!=)")
RE_WRITE_HELPER = re.compile(r"\b(?:w[SD]l|ldv\d+l)\(&v_(\d+)")
RE_TBL = re.compile(r"\brt_tbl\(c, (\d+), (\d+), (\d+), (\d+), (\d+), (\d+)\);")
RE_MULTI = re.compile(r"\brt_ldst_multi\(c, (\d+), (\d+), (\d+), (\d+), (\d+), (\d+), a_\);")
RE_SINGLE = re.compile(r"\brt_ldst_single\(c, (\d+), (\d+), (\d+), (\d+), (\d+), (\d+), (\d+), a_\);")
# every other use of the context a statement may make; one not listed leaves the function as it was
RE_CTX = re.compile(r"\bc\b(?!->v\[)")
CTX_OK = re.compile(r"\bc->(?:x\[|sp\b|fpcr\b|fpsr\b|tpidr\b|tpidrro\b)|\(c\)|\b(?:rt_svc|rt_trap)\(c, ")
RE_CALL_C = re.compile(r"\(c\)")

# Defined in the generated file itself (not recomp.h: a header's change compiles every object again, switch or not).
PRELUDE = r"""/* SSBU_VCACHE (tools/vcache.py): recomp.h's vector-register helpers on a V128 local */
static inline void wSl(V128 *v, f32 x) { u32 b; memcpy(&b, &x, 4); v->d[0] = b; v->d[1] = 0; }
static inline void wDl(V128 *v, f64 x) { v->g[0] = x; v->d[1] = 0; }
static inline void ldv8l(V128 *v, u64 a)   { v->d[0] = ld8(a);  v->d[1] = 0; }
static inline void ldv16l(V128 *v, u64 a)  { v->d[0] = ld16(a); v->d[1] = 0; }
static inline void ldv32l(V128 *v, u64 a)  { v->d[0] = ld32(a); v->d[1] = 0; }
static inline void ldv64l(V128 *v, u64 a)  { v->d[0] = ld64(a); v->d[1] = 0; }
static inline void ldv128l(V128 *v, u64 a) { memcpy(v, RT_HOST(a), 16); }
static inline void stv8l(const V128 *v, u64 a)   { st8(a, v->b[0]); }
static inline void stv16l(const V128 *v, u64 a)  { st16(a, v->h[0]); }
static inline void stv32l(const V128 *v, u64 a)  { st32(a, v->s[0]); }
static inline void stv64l(const V128 *v, u64 a)  { st64(a, v->d[0]); }
static inline void stv128l(const V128 *v, u64 a) { memcpy(RT_HOST(a), v, 16); }
static inline V128 rt_tbll(V128 t0, V128 t1, V128 t2, V128 t3, int len, V128 idx, V128 r, int q, int tbx) {
    u8 table[64];
    memcpy(table, &t0, 16); memcpy(table + 16, &t1, 16); memcpy(table + 32, &t2, 16); memcpy(table + 48, &t3, 16);
    for (int i = 0; i < (8 << q); i++) {
        u8 k = idx.b[i];
        if (k < 16 * len) r.b[i] = table[k];
        else if (!tbx) r.b[i] = 0;
    }
    if (!q) r.d[1] = 0;
    return r;
}
"""


def tbl(m):
    """rt_tbl(c, rd, rn, len, rm, q, tbx) on the locals: (C, registers written)."""
    rd, rn, ln, rm, q, tbx = (int(x) for x in m.groups())
    t = [f"v_{(rn + i) & 31}" if i < ln else f"v_{rn}" for i in range(4)]
    return f"v_{rd} = rt_tbll({', '.join(t)}, {ln}, v_{rm}, v_{rd}, {q}, {tbx});", 1 << rd


def multi(m):
    """rt_ldst_multi(c, load, rt, rpt, selem, ebytes, q, a_) on the locals, in its order: (C, registers written)."""
    load, rt, rpt, selem, eb, q = (int(x) for x in m.groups())
    out, w, addr = [], 0, 0
    if selem == 1:   # (each register's bytes in order: whole registers)
        for r in range(rpt):
            v = f"v_{(rt + r) & 31}"
            if load:
                out.append(f"memcpy(&{v}, RT_HOST(a_ + {addr}), 16);" if q else f"{v}.d[0] = ld64(a_ + {addr}); {v}.d[1] = 0;")
                w |= 1 << ((rt + r) & 31)
            else:
                out.append(f"memcpy(RT_HOST(a_ + {addr}), &{v}, 16);" if q else f"st64(a_ + {addr}, {v}.d[0]);")
            addr += 16 if q else 8
        return " ".join(out), w
    for r in range(rpt):
        for e in range((8 << q) // eb):
            for k in range(selem):
                v = f"v_{(rt + r + k) & 31}"
                if load:
                    out.append(f"memcpy({v}.b + {e * eb}, RT_HOST(a_ + {addr}), {eb});")
                else:
                    out.append(f"memcpy(RT_HOST(a_ + {addr}), {v}.b + {e * eb}, {eb});")
                addr += eb
    if load:
        for k in range(rpt * selem):
            w |= 1 << ((rt + k) & 31)
            if not q:
                out.append(f"v_{(rt + k) & 31}.d[1] = 0;")
    return " ".join(out), w


def single(m):
    """rt_ldst_single(c, load, replicate, rt, selem, ebytes, index, q, a_) on the locals: (C, registers written)."""
    load, rep, rt, selem, eb, index, q = (int(x) for x in m.groups())
    out, w = [], 0
    for k in range(selem):
        v, a = f"v_{(rt + k) & 31}", f"a_ + {k * eb}"
        if rep:
            out.append(f"{{ V128 r_ = {{0}}; for (int e_ = 0; e_ < {(8 << q) // eb}; e_++) memcpy(r_.b + e_ * {eb}, RT_HOST({a}), {eb}); "
                       f"{v} = r_; }}")
            w |= 1 << ((rt + k) & 31)
        elif load:
            out.append(f"memcpy({v}.b + {index * eb}, RT_HOST({a}), {eb});")
            w |= 1 << ((rt + k) & 31)
        else:
            out.append(f"memcpy(RT_HOST({a}), {v}.b + {index * eb}, {eb});")
    return " ".join(out), w


def regs_of(m):
    return [r for r in range(32) if m >> r & 1]


def store(m):
    return "".join(f"c->v[{r}] = v_{r}; " for r in regs_of(m))


def load(m):
    return "".join(f"v_{r} = c->v[{r}]; " for r in regs_of(m))


def rewrite(s):
    """The statement on the locals: (C, registers written by the structure helpers)."""
    w = [0]

    def helper(f):
        def sub(m):
            text, written = f(m)
            w[0] |= written
            return text
        return sub
    s = RE_TBL.sub(helper(tbl), s)
    s = RE_MULTI.sub(helper(multi), s)
    s = RE_SINGLE.sub(helper(single), s)
    s = RE_WFP.sub(r"w\1l(&v_\2, ", s)
    s = RE_LDST.sub(r"\1\2l(&v_\3, ", s)
    s = RE_RFP.sub(lambda m: f"v_{m.group(2)}.{'f' if m.group(1) == 'S' else 'g'}[0]", s)
    return RE_V.sub(r"v_\1", s), w[0]


def apply(body, careful=True, exact=True, abi=False):
    """body: [(pc, stmt, falls)] with regcache's marks (lift.mark_syncs). Returns (declarations, new body: [(pc, stmt,
    falls)], marks kept) or None: the function names no vector register, or uses the context in a way not known here.
    abi (SSBU_VCACHE=2): at a call that is not exact (@E@, an exact-caller) in a function that is not careful (landing
    pads, setjmp: regcache.apply's), v8-v15 stay in their locals - neither stored before nor read back after - as
    regcache keeps x19-x28: AAPCS64 has the callee keep their low 64 bits, and a caller never reads their high halves
    after a call without writing them first. (A callee that saves d8-d15 on the guest stack then saves the context's
    values, not the locals': as x19-x28 today.)"""
    n = len(body)
    stmts, writes, used = [], [], 0
    for pc, s, falls in body:
        r, w = rewrite(s)
        # every other mention of the context must be one of the known kinds
        if len(RE_CTX.findall(r)) != len(CTX_OK.findall(r)):
            return None
        # a call that is not at a mark (regcache's) would read stale vector registers
        if RE_CALL_C.search(r) and not any(t in r for t in ("@S@", "@X@", "@F@")):
            return None
        after = r.rsplit("@R@", 1)[1] if "@R@" in r else ""
        if RE_WRITE.search(after) or RE_WRITE_HELPER.search(after):   # (a write after a call in one statement: not followed)
            return None
        for m in RE_WRITE.findall(r):
            w |= 1 << int(m)
        for m in RE_WRITE_HELPER.findall(r):
            w |= 1 << int(m)
        for m in RE_LOCAL.findall(r):
            used |= 1 << int(m)
        stmts.append(r)
        writes.append(w)
    if not used:
        return None
    # Worth it only where the vector registers are used more than they are synced: each statement naming one saves its
    # loads and stores; each call costs a store of the dirty ones and a read back of all (callee-saved d8-d15 too: the
    # ABI keeps only their low halves). A function that only saves and restores d8-d15 around its calls stays as it was.
    keep = CALLEE if abi and not careful and not exact else 0   # (v8-v15 across a plain call: abi)
    nv = sum(1 for r in stmts if RE_LOCAL.search(r))
    calls = sum(1 for r in stmts if "@S@" in r)
    if calls and nv < RATIO * calls * bin(used & ~keep).count("1"):
        return None
    index = {pc: i for i, (pc, _s, _f) in enumerate(body)}
    succ = [[index[int(t, 16)] for t in re.findall(r"goto L_([0-9a-f]+);", s) if int(t, 16) in index] for s in stmts]

    # forward dataflow: vector registers whose local may differ from the context at each statement
    dirty = [None] * n
    dirty[0] = 0
    work = [0]
    while work:
        i = work.pop()
        s = stmts[i]
        d = dirty[i] | writes[i]
        if "@F@" in s:
            d = 0          # stored before setjmp, read back on the way in (@A@)
        elif "@S@" in s:
            d = 0 if "@E@" in s else d & keep   # stored before the call, read back after it (and at a landing pad's @A@)
        outs = ([i + 1] if body[i][2] else []) + succ[i]
        for t in outs:
            if t >= n:
                continue
            if dirty[t] is None or (dirty[t] | d) != dirty[t]:
                dirty[t] = d if dirty[t] is None else dirty[t] | d
                work.append(t)

    out = []
    for i, (pc, _s, falls) in enumerate(body):
        s = stmts[i]
        d = dirty[i] if dirty[i] is not None else used
        dw = (d | writes[i]) & used
        if "@S@" in s:
            k = 0 if "@E@" in s else keep
            s = s.replace("@S@", "@S@ " + store(dw & ~k)).replace("@R@", load(used & ~k) + "@R@")
        if "@F@" in s:
            s = s.replace("@F@", "@F@ " + store(dw))
        if "@A@" in s:
            s = s.replace("@A@", "@A@ " + load(used))
        if "@X@" in s:
            s = s.replace("@X@", "@X@ " + store(dw))
        out.append((pc, s, falls))
    decl = ["V128 " + ", ".join(f"v_{r} = c->v[{r}]" for r in regs_of(used)) + ";"]
    return decl, out
