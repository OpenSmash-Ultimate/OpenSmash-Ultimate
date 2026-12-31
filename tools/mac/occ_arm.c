/* Our own code compiler for macOS on Apple silicon: guest AArch64 functions straight to arm64 machine code, one pass, no C,
 * and the Mach-O object they are linked from (occ_macho.h). tools/occ_opt.c is Windows' (x86-64).
 *
 * The contract is tools/occ.py's and tools/regcache.py's: void f_<address>(Cpu *c); the context is right wherever something
 * else reads it. Guest and host speak the same language, so an instruction stays what it is and only its register fields
 * change; what is made new: guest addresses (host = guest + RT_MEMBASE), calls, returns, constants made from pc, system
 * registers, exclusives, landing pads. What this file does not do is left to clang, function by function (LEFT_*).
 *
 * Every guest register of a function has one home for the whole function: a host register, or a slot of the frame when
 * there are more than fit. Vector registers are at home in the host's own of the same number. The guest's SP is kept as a
 * host address (+ RT_MEMBASE), so a stack access stays one instruction. The guest's flags are the host's: nothing made
 * here touches them.
 *   inreg  the home holds the register's value;   dirty  the context does not (it is then in its home, or a constant)
 * At a block's start the registers some instruction may read before a write or a call are in their homes (H), those of
 * them that may be dirty are counted dirty (Din), and every other one that anything may still read is right in the context.
 *
 * Compiled with OCC_TEST (tools/dev/mac/occarm.py), In.fault plants one mistake, FAULT(n) below, one for each kind of thing
 * done here: the comparison with the lifter's C must find every one; and each block gets a way in of its own (In.way). */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <mach-o/loader.h>
#include <mach-o/nlist.h>
#include <mach-o/reloc.h>
#include <mach-o/arm64/reloc.h>
typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64; typedef int64_t i64; typedef int32_t i32;

typedef struct { u32 start, size; } Fn;
typedef struct { u32 pc, lp, any_sp, pad_; } Pad;
typedef struct { u32 pc, first, n, pad_; } Tab;
enum { E_ENTRY = 1, E_HOOKABLE = 2, E_EXACT = 4, E_SETJMP = 8, E_EXACT_CALLER = 16, E_CAREFUL = 32, E_DEFINED = 64 };
typedef struct {
    const u8 *img; u64 img_len, base;
    const Fn *fn; u64 nfn;
    const u8 *entry;
    const Pad *pad; u64 npad;
    const Tab *tab; u64 ntab; const u32 *targets;
    const u32 *bad; u64 nbad;            /* sorted: words of the FP / SIMD space the lifter does not know (a trap there) */
    const char *path; const char *def;   /* the object; the prefix of the functions defined ("f_", a test's "h_") */
    u8 *result;                          /* for each function: 0 done, else why it is left (LEFT_*) */
    u64 stats[8];                        /* guest instructions, host instructions, functions, slot-homed registers, frames, loads and stores of the context, traps, made again with long jumps */
    u32 *missing; u64 cmissing, nmissing; /* the functions called that the module does not define (E_DEFINED) */
    u64 fault;                           /* a planted fault (OCC_TEST) */
    u32 *way; u64 cway, nway;            /* OCC_TEST: for each block of each function done six words: the function's place in fn, the block's
                                          * first instruction, where in the function's code the way in is (bytes); and what is live there:
                                          * the general registers, the vector registers, the flags */
    u64 stops;                           /* OCC_TEST: each block counts down the word before the context, and at 0 stops (occ_stopped) */
    u64 xfer;                            /* a Skyline plugin: the flags pass through the context (flagsout, flagsin) */
    u64 marks;                           /* SSBU_STORE_MARKS: 1=strb (NOT safe with SSBU_RB_LOOK=1), 2=stlrb (safe with LOOK=1, default) */
} In;
#ifdef OCC_TEST
#define FAULT(n) (j->in->fault == (n))
#else
#define FAULT(n) 0
#endif
enum { LEFT_SETJMP = 1, LEFT_HOOK, LEFT_FLAGS, LEFT_FORM, LEFT_TARGET };

#define V(n) (1ull << (32 + (n)))
#define G(n) (1ull << (n))
enum { SP = 31, ZR = 32 };
#define ALLG 0xFFFFFFFFull
#define ALLV 0xFFFFFFFF00000000ull
#define CALLER (0x7FFFFull | G(30))
#define SYNC (CALLER | G(29) | G(SP) | ALLV)      /* what a plain call may read of the context */
#define PERSIST (ALLG & ~CALLER)

enum { K_PLAIN, K_NOP, K_CONST, K_ADDI, K_MEM, K_B, K_BCOND, K_CBZ, K_TBZ, K_BL, K_BLR, K_BR, K_RET, K_SVC, K_TRAP, K_FENCE,
       K_CLREX, K_MRS, K_MSR, K_TICKS, K_ZVA, K_LXR, K_SXR, K_LEAVE };
enum { R = 1, W = 2 };
typedef struct { u8 pos, g, rw; } Fld;
typedef struct {
    u32 w; u8 k, nf, fr, fw, sf, mode, rd, rn, rm, why, keep, st, stsz, atomic, coalesced; Fld f[4]; /* keep: flags live over call; st: guest store of stsz bytes */
    u64 use, def; i64 imm; u32 target;
} Ins;
typedef struct { u32 at; u8 rn, count; i32 d; } Mark;
#define MARK_REACH 128
enum { M_OFF, M_POST, M_PRE, M_REG, M_STRUCT };
typedef struct { u32 first, end, at; u8 lead; u64 H, L, Din, gen, kill, Huse, Hkill, Luse, Lkill; u32 succ[2]; u8 nsucc; u32 tab; u8 call; } Blk;
typedef struct { u32 at, blk; u8 kind; } Fix;     /* kind 0: imm26, 1: imm19, 2: imm14, 3: a table's word (base in at2) */
enum { X_BL, X_B, X_ADRP, X_ADD };       /* to a symbol; to a string */
enum { S_TRAP, S_LOOKUP, S_SVC, S_TICKS, S_LANDED, S_PERSONALITY, S_TYPE, S_STOPPED, S_FIXED };   /* the runtime's; then S_FIXED + a guest function's word */
typedef struct { u32 at, sym; u8 kind; } Ext;
typedef struct { u32 from, to, stub, lp; u8 any; } Site;

typedef struct {
    In *in; struct Obj *o;
    u32 start, n; Ins *i; u32 cap; Blk *b; u32 nb, cb; u32 *blk_of;
    u32 *c; u32 nc, cc; Fix *fix; u32 nfix, cfix; Ext *ext; u32 next, cext; Site *site; u32 nsite, csite; u32 *tabat; u32 ntabs, ctabs;
    /* the function */
    i32 home[32]; u32 slot[32];          /* a host register, or -1: slot (bytes from sp) */
    u8 framed, careful, exact, hasex, ctx; u32 saved, dsaved, frame, exslot, flslot; u64 used;
    /* the state */
    u64 inreg, dirty, konst; u64 k[32]; i32 ag[2]; u8 alast;
    const char *why[16]; u32 nwhy;
    Mark *mk; u32 nmk, cmk, mk_next; u8 fault_hit;
    u8 left, far; int t1;                /* far: every conditional jump over a long one (a nearer one did not reach) */
} J;
#define GROW(p, n, c, m) do { if ((n) + (m) > (c)) { (c) = ((n) + (m)) * 2 + 64; (p) = realloc((p), (size_t)(c) * sizeof *(p)); if (!(p)) abort(); } } while (0)

enum { T0 = 14, T2 = 13, MB = 17 };
#define T1 (j->t1)                                     /* x30 where there is a frame, x11 in a leaf without one */
static const u8 AREG[2] = {16, 15};
static i64 sx(u64 v, int b) { return (i64)(v << (64 - b)) >> (64 - b); }

/* ------------------------------------------------------------------ decoding */
static void fld(Ins *x, int pos, int g, int rw) {     /* g: 0-30, SP, or ZR (left as it is) */
    if (g == ZR) return;
    x->f[x->nf].pos = (u8)pos; x->f[x->nf].g = (u8)g; x->f[x->nf++].rw = (u8)rw;
    if (rw & R) x->use |= G(g);
    if (rw & W) x->def |= G(g);
}
static int zr(int r) { return r == 31 ? ZR : r; }
/* encodings the processor does not have though the lifter gives them a meaning: left to it */
static int unalloc(u32 w) {
    int u = w >> 29 & 1, sz = w >> 22 & 3, op = w >> 11 & 31;
    if ((w & 0xDF200400) == 0x5E200400) {                                              /* scalar, three registers */
        if (op >= 24) return op == 27 ? u || sz > 1 : op == 28 ? !u && sz > 1 : op == 31 ? u : op == 29 ? !u : op == 26 ? !(u && sz > 1) : 1;
        if (op == 22) return sz == 0 || sz == 3;
        if (op == 1 || op == 5 || op == 9 || op == 11) return 0;
        return !(sz == 3 && (op == 6 || op == 7 || op == 8 || op == 10 || op == 16 || op == 17));
    }
    if ((w & 0xDF3E0C00) == 0x5E200800) {                                              /* scalar, two registers */
        int o = w >> 12 & 31, hi = sz > 1;
        switch (o) {
        case 3: case 7: return 0; case 8: case 9: case 11: return sz != 3; case 10: return u || sz != 3;
        case 18: return !u || sz == 3; case 20: return sz == 3; case 22: return !(u && sz == 1);
        case 26: case 27: case 29: return 0; case 28: return hi; case 12: case 13: return !hi; case 14: return u || !hi; case 31: return u || !hi;
        default: return 1; }
    }
    if ((w & 0xFFEFF400) == 0x0E080400) return 1;                                      /* dup to one doubleword */
    if ((w & 0x9F200400) == 0x0E200400 && sz == 3 && ((op >= 12 && op <= 15) || op == 20 || op == 21 || op == 18 || (op == 19 && !u) || op == 22 || op == 0 || op == 2 || op == 4)) return 1;
    return 0;
}
static int cmp32(const void *a, const void *b) { u32 x = *(const u32 *)a, y = *(const u32 *)b; return x < y ? -1 : x > y; }
static int is_bad(In *in, u32 w) { return in->nbad && bsearch(&w, in->bad, in->nbad, 4, cmp32) != 0; }
static int bitmask_ok(u32 w) {
    u32 n = w >> 22 & 1, imms = w >> 10 & 63, v = n << 6 | (~imms & 63); if (!v) return 0;
    int len = 31 - __builtin_clz(v); if (len < 1) return 0;
    u32 lv = (1u << len) - 1; return (imms & lv) != lv;
}
static void trap(Ins *x, int why) { u32 w = x->w; memset(x, 0, sizeof *x); x->w = w; x->k = K_TRAP; x->why = (u8)why; }
enum { WHY_UNSUP, WHY_UDF, WHY_EXC, WHY_TABLE, WHY_MISS, WHY_END };
static const char *WHYS[] = {"unsupported", "udf", "exception-generating instruction", "jump table could not be resolved statically",
                             "jump table miss", "fell off the end of a function"};

/* the vector registers of an FP / SIMD data-processing word; a destination counts as read too where it may be */
static void vec(J *j, Ins *x) {
    u32 w = x->w; int rd = w & 31, rn = w >> 5 & 31, rm = w >> 16 & 31;
    if ((w & 0xFF000000) == 0x1F000000) { x->use |= V(rn) | V(rm) | V(w >> 10 & 31); x->def |= V(rd); return; }
    if ((w & 0x5F200000) == 0x1E200000 || (w & 0x7F200000) == 0x1E000000) {          /* scalar FP, and to and from general registers */
        int low = w >> 10 & 63;
        if ((w & 0x7F200000) == 0x1E000000 || !low) {
            int op = w >> 16 & 7, rmode = w >> 19 & 3, togpr = !(op == 2 || op == 3 || op == 7);
            if (togpr) { x->use |= V(rn); fld(x, 0, zr(rd), W); }
            else { fld(x, 5, zr(rn), R); x->def |= V(rd); if (op == 7 && rmode == 1) x->use |= V(rd); }
            return;
        }
        if ((low & 31) == 16) { x->use |= V(rn); x->def |= V(rd); return; }
        if ((low & 15) == 8) { x->use |= V(rn); if (!(w >> 3 & 1)) x->use |= V(rm); x->fw = 1; return; }
        if ((low & 7) == 4) { x->def |= V(rd); return; }
        if ((low & 3) == 1) { x->use |= V(rn) | V(rm); x->fr = x->fw = 1; return; }
        x->use |= V(rn) | V(rm); x->def |= V(rd); if ((low & 3) == 3) x->fr = 1;
        return;
    }
    if ((w & 0x9FE08400) == 0x0E000400) {                                              /* copy: dup, ins, smov, umov */
        int op = w >> 29 & 1, i4 = w >> 11 & 15;
        if (!op && (i4 == 1 || i4 == 3)) { fld(x, 5, zr(rn), R); x->def |= V(rd); if (i4 == 3) x->use |= V(rd); return; }
        if (!op && (i4 == 5 || i4 == 7)) { x->use |= V(rn); fld(x, 0, zr(rd), W); return; }
        x->use |= V(rn); x->def |= V(rd); if (op && !FAULT(18)) x->use |= V(rd);
        return;
    }
    if ((w & 0x9FF80400) == 0x0F000400) {                                              /* modified immediate */
        x->def |= V(rd); int cm = w >> 12 & 15; if (cm < 12 && cm & 1) x->use |= V(rd);
        return;
    }
    if ((w & 0xBFE08C00) == 0x0E000000 || (w & 0xBFE08C00) == 0x0E000800) {            /* tbl, tbx: no third class here */ }
    if ((w & 0xBF208C00) == 0x0E000000) {                                              /* tbl / tbx */
        for (int i = 0; i <= (int)(w >> 13 & 3); i++) x->use |= V((rn + i) & 31);
        x->use |= V(rm); if (w >> 12 & 1) x->use |= V(rd);
        x->def |= V(rd); return;
    }
    x->use |= V(rn) | V(rd); x->def |= V(rd);
    if (!((w & 0x0F000000) == 0x0F000000 && !(w >> 10 & 1)) && (w & 0x9F800400) == 0x0F000400) return;   /* shift by immediate: rm is part of it */
    x->use |= V(rm);                                                                   /* (two-register forms: a register too many, no harm) */
    if ((w & 0x0F000400) == 0x0F000000) x->use |= V(rm & 15) | V(rm);
    /* the commonest that write all of rd: three-same integer and FP but mla/mls, bsl, fmla, and zip/uzp/trn, ext */
    if ((w & 0x9F200400) == 0x0E200400) {
        int op = w >> 11 & 31, u = w >> 29 & 1, sz = w >> 22 & 3;
        if (!(op == 0x12 || op == 0x0F || op == 0x0E || op == 0x19 || (op == 3 && u && sz) || op == 0x1D) && rd != rn && rd != rm) x->use &= ~V(rd);
    } else if (((w & 0xBF208C00) == 0x0E000800 || (w & 0xBFE08400) == 0x2E000000) && rd != rn && rd != rm) x->use &= ~V(rd);
}

static void mem(J *j, Ins *x, u32 pc) {
    u32 w = x->w; int g = w >> 27 & 7, v = w >> 26 & 1, size = w >> 30, rn = w >> 5 & 31, rt = w & 31;
    x->k = K_MEM; x->rn = (u8)rn;                                                      /* (31: SP) */
#define BAD { trap(x, WHY_UNSUP); return; }
    if (g == 1 && v) {                                                                 /* ld1-4, st1-4 */
        if (is_bad(j->in, w)) BAD
        int single = w >> 24 & 1, load = w >> 22 & 1, post = w >> 23 & 1, op = w >> 12 & 15, n, q = w >> 30 & 1, total;
        if (!single) {
            static const u8 regs[16] = {[0] = 4, [2] = 4, [4] = 3, [6] = 3, [7] = 1, [8] = 2, [10] = 2};
            n = regs[op]; total = n * (8 << q);
        } else {
            int scale = op >> 2; n = (((w >> 13 & 1) << 1) | (w >> 21 & 1)) + 1; if (scale == 3) scale = w >> 10 & 3; scale = op >> 2 & 3;
            int esz = scale == 0 ? 0 : scale == 1 ? 1 : scale == 2 ? ((w >> 10 & 1) ? 3 : 2) : (int)(w >> 10 & 3);
            total = n << esz;
        }
        if (!n) BAD
        if (!single && !q && n > 1 && (w >> 10 & 3) == 3 && op != 2 && op != 6 && op != 7 && op != 10) { x->k = K_LEAVE; return; }
        for (int i = 0; i < n; i++) { u64 m = V((rt + i) & 31); if (load) { x->def |= m; if (single && op >> 2 != 3) x->use |= m; else if (!q) x->use |= 0; } else x->use |= m; }
        if (!load) { x->st = 1; x->stsz = (u8)total; }
        x->mode = M_STRUCT; x->rm = 255; x->use |= G(rn);
        if (post) { x->def |= G(rn); x->rm = (u8)(w >> 16 & 31); x->imm = total; if (x->rm != 31) x->use |= G(x->rm); }
        return;
    }
    if (g == 1) {                                                                      /* exclusives, ldar, stlr */
        if (w >> 24 & 3) BAD
        int o2 = w >> 23 & 1, load = w >> 22 & 1, o1 = w >> 21 & 1;
        if (o1) { if (o2 || size < 2) BAD x->k = K_LEAVE; return; }
        if (o2) {
            x->mode = M_OFF; x->w = w = w | 0x1F0000 | 0x7C00 | 0x8000;                /* (ldlar, stllr: as ldar, stlr) */
            if (!load) { x->st = 1; x->stsz = (u8)(1u << size); x->atomic = 1; }
            x->use |= G(rn); fld(x, 0, zr(rt), load ? W : R); return;
        }
        x->k = load ? K_LXR : K_SXR; x->rd = (u8)(w >> 16 & 31); x->use |= G(rn); x->mode = (u8)size; x->sf = w >> 15 & 1;
        x->rm = (u8)rt;
        if (load) { if (rt != 31) x->def |= G(rt); } else { if (rt != 31) x->use |= G(rt); if (x->rd != 31) x->def |= G(x->rd); }
        return;
    }
    if (g == 3 && !(w >> 24 & 3)) {                                                    /* literal */
        i64 at = (i64)pc + sx(w >> 5 & 0x7FFFF, 19) * 4;
        if (v) {
            if (size > 2) BAD
            x->k = K_MEM; x->mode = M_OFF; x->rn = 255; x->imm = (i64)(j->in->base + (u64)at); x->def |= V(rt);
            x->w = size == 0 ? 0xBD400000 | rt : size == 1 ? 0xFD400000 | rt : 0x3DC00000 | rt; return;
        }
        if (size == 3) { x->k = K_NOP; return; }
        if (at < 0 || at > (i64)j->in->img_len - (size == 1 ? 8 : 4)) BAD
        u64 val = 0; memcpy(&val, j->in->img + at, size == 1 ? 8 : 4); if (size == 2 && !FAULT(15)) val = (u64)(i64)(i32)val;
        if (rt == 31) { x->k = K_NOP; return; }
        x->k = K_CONST; x->rd = (u8)rt; x->imm = (i64)val; x->def = G(rt); return;
    }
    if (g == 5) {                                                                      /* pairs */
        int m = w >> 23 & 3, load = w >> 22 & 1, rt2 = w >> 10 & 31, sh;
        if (v) { if (size > 2) BAD sh = 2 + size; }
        else { if (size == 3 || (size == 1 && !load)) BAD sh = size == 2 ? 3 : 2; }
        if (m == 0) { x->w = w |= 1u << 24; m = 2; }                                   /* (ldnp, stnp: as ldp, stp) */
        x->imm = sx(w >> 15 & 127, 7) * (1 << sh); x->mode = m == 1 ? M_POST : m == 3 ? M_PRE : M_OFF;
        x->use |= G(rn); if (x->mode != M_OFF) x->def |= G(rn);
        if (v) { u64 q = V(rt) | V(rt2); if (load) x->def |= q; else x->use |= q; }
        else { fld(x, 0, zr(rt), load ? W : R); fld(x, 10, zr(rt2), load ? W : R); }
        if (!load) { x->st = 1; x->stsz = (u8)(2u << sh); }
        if (load && !v && ((x->mode != M_OFF && (rt == rn || rt2 == rn) && rn != 31))) x->k = K_LEAVE;
        if (load && rt == rt2) x->k = K_LEAVE;                                         /* (unpredictable: the lifter's order) */
        return;
    }
    if (g != 7) BAD
    int opc = w >> 22 & 3, load, bits;
    if (v) { if (opc >= 2 && size) BAD load = opc & 1; bits = opc >= 2 ? 4 : size; }
    else {
        load = opc != 0; bits = size;
        if (opc == 2 && size == 3) {
            if (w >> 24 & 1 || (w >> 10 & 3) == (w >> 21 & 1 ? 2u : 0u)) { if (!(w >> 24 & 1) && w >> 21 & 1 && !(w >> 14 & 1)) BAD x->k = K_NOP; return; }
            BAD
        }
        if (opc == 3 && size >= 2) BAD
    }
    x->use |= G(rn); x->mode = M_OFF;
    if (w >> 24 & 1) x->imm = (i64)(w >> 10 & 0xFFF) << bits;
    else {
        int m = w >> 10 & 3;
        if (!(w >> 21 & 1)) {
            if (m == 2) BAD
            x->imm = sx(w >> 12 & 0x1FF, 9); x->mode = m == 1 ? M_POST : m == 3 ? M_PRE : M_OFF; if (m) x->def |= G(rn);
        } else {
            if (m != 2 || !(w >> 14 & 1)) BAD
            x->mode = M_REG; fld(x, 16, zr(w >> 16 & 31), R);
        }
    }
    if (v) { if (load) x->def |= V(rt); else x->use |= V(rt); }
    else fld(x, 0, zr(rt), load ? W : R);
    if (!load) { x->st = 1; x->stsz = (u8)(1u << bits); }
    if (load && !v && (x->mode == M_POST || x->mode == M_PRE) && rt == rn && rn != 31) x->k = K_LEAVE;
}

static void decode(J *j, Ins *x, u32 pc) {
    u32 w = x->w; int op0 = w >> 25 & 15, sf = w >> 31, rd = w & 31, rn = w >> 5 & 31, rm = w >> 16 & 31;
    x->sf = (u8)sf; x->k = K_PLAIN;
    if (w == 0xD503201F) { x->k = K_NOP; return; }
    if (op0 == 8 || op0 == 9) {
        switch (w >> 23 & 7) {
        case 0: case 1: {
            i64 imm = sx((w >> 5 & 0x7FFFF) << 2 | (w >> 29 & 3), 21);
            if (rd == 31) { x->k = K_NOP; return; }
            x->k = K_CONST; x->rd = (u8)rd; x->def = G(rd); x->imm = (i64)(j->in->base + (u64)(sf ? (i64)(FAULT(16) ? pc : pc & ~0xFFFu) + imm * 4096 : (i64)pc + imm)); return; }
        case 2: {
            int s = w >> 29 & 1; x->imm = (i64)(w >> 10 & 0xFFF) << (w >> 22 & 1 ? 12 : 0); if (w >> 30 & 1) x->imm = -x->imm;
            fld(x, 0, s ? zr(rd) : rd, W); fld(x, 5, rn, R); x->fw = (u8)s; x->rn = (u8)rn; x->rd = (u8)rd;
            if (!s && sf) x->k = K_ADDI;
            return; }
        case 4: if ((w >> 22 & 1 && !sf) || !bitmask_ok(w)) BAD
            fld(x, 0, (w >> 29 & 3) == 3 ? zr(rd) : rd, W); fld(x, 5, zr(rn), R); x->fw = (w >> 29 & 3) == 3; return;
        case 5: { int opc = w >> 29 & 3, sh = (w >> 21 & 3) * 16; u64 v = (u64)(w >> 5 & 0xFFFF) << sh;
            if (sh >= (sf ? 64 : 32) || opc == 1) BAD
            if (opc == 3) { fld(x, 0, zr(rd), R | W); return; }
            if (rd == 31) { x->k = K_NOP; return; }
            if (!opc) v = ~v; if (!sf) v = (u32)v;
            x->k = K_CONST; x->rd = (u8)rd; x->def = G(rd); x->imm = (i64)v; return; }
        case 6: { int opc = w >> 29 & 3, n = w >> 22 & 1;
            if (n != sf || opc == 3 || (!sf && (w >> 21 & 1 || w >> 15 & 1))) BAD
            fld(x, 0, zr(rd), opc == 1 ? R | W : W); fld(x, 5, zr(rn), R); return; }
        case 7: if (w >> 29 & 3 || w >> 21 & 1 || (int)(w >> 22 & 1) != sf || (int)(w >> 10 & 63) >= (sf ? 64 : 32)) BAD
            fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R); fld(x, 16, zr(rm), R); return;
        default: BAD
        }
    }
    if (op0 == 10 || op0 == 11) {
        if ((w >> 26 & 31) == 5) { x->target = pc + (u32)(sx(w & 0x3FFFFFF, 26) * 4); x->k = sf ? K_BL : K_B; return; }
        if ((w >> 25 & 63) == 0x1A) { x->target = pc + (u32)(sx(w >> 5 & 0x7FFFF, 19) * 4); x->k = K_CBZ; fld(x, 0, zr(rd), R); return; }
        if ((w >> 25 & 63) == 0x1B) { x->target = pc + (u32)(sx(w >> 5 & 0x3FFF, 14) * 4); x->k = K_TBZ; fld(x, 0, zr(rd), R); return; }
        if (w >> 24 == 0x54 && !(w >> 4 & 1)) { x->target = pc + (u32)(sx(w >> 5 & 0x7FFFF, 19) * 4); x->k = (w & 15) >= 14 ? K_B : K_BCOND; x->fr = (w & 15) < 14; return; }
        if ((w & 0xFFE0001F) == 0xD4000001) { x->k = K_SVC; x->imm = w >> 5 & 0xFFFF; return; }
        if (w >> 24 == 0xD4) { trap(x, WHY_EXC); return; }
        if ((w & 0xFFFFF01F) == 0xD503201F) { x->k = K_NOP; return; }
        if ((w & 0xFFFFF01F) == 0xD503301F) { x->k = (w >> 5 & 7) == 2 ? K_CLREX : K_FENCE; return; }
        x->rn = (u8)rn;
        if ((w & 0xFFFFFC1F) == 0xD63F0000) { x->k = K_BLR; if (rn != 31) x->use = G(rn); return; }
        if ((w & 0xFFFFFC1F) == 0xD65F0000) { x->k = K_RET; return; }
        if ((w & 0xFFFFFC1F) == 0xD61F0000) { x->k = K_BR; if (rn != 31) x->use = G(rn); return; }
        if (w >> 20 == 0xD53 || w >> 20 == 0xD51) {
            int key = w >> 5 & 0x7FFF, read = w >> 21 & 1; x->rd = (u8)rd;
            if (read) {
                x->k = K_MRS; x->sf = 1;
                switch (key) {
                case 0x5E82: x->imm = 776; break; case 0x5E83: x->imm = 784; break;
                case 0x5A20: x->imm = 768; x->sf = 0; break; case 0x5A21: x->imm = 772; x->sf = 0; break;
                case 0x5F01: case 0x5F02: x->k = K_TICKS; break;
                case 0x5F00: x->k = K_CONST; x->imm = 19200000; break; case 0x5807: x->k = K_CONST; x->imm = 4; break;
                case 0x5801: x->k = K_CONST; x->imm = 0x8444C004ll; break;
                default: BAD
                }
                if (rd != 31) x->def = G(rd); else if (x->k != K_TICKS) x->k = K_NOP;
            } else {
                x->k = K_MSR; x->sf = key == 0x5E82; x->imm = key == 0x5E82 ? 776 : (key == 0x5A20) != FAULT(22) ? 768 : 772;
                if (key != 0x5E82 && key != 0x5A20 && key != 0x5A21) BAD
                if (rd != 31) x->use = G(rd);
            }
            return;
        }
        if (w >> 19 == 0x1AA1) { if ((w >> 5 & 0x3FFF) == 0x1BA1) { x->k = K_ZVA; x->rn = (u8)rd; if (rd != 31) x->use = G(rd); } else x->k = K_NOP; return; }
        BAD
    }
    if ((op0 & 5) == 4) { mem(j, x, pc); return; }
    if ((op0 & 7) == 5) {
        int k = w >> 22 & 3, i6 = w >> 10 & 63;
        if (!(w >> 28 & 1)) {
            if (!(w >> 24 & 1)) { if (i6 >= (sf ? 64 : 32)) BAD x->fw = (w >> 29 & 3) == 3; fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R); fld(x, 16, zr(rm), R); return; }
            int s = w >> 29 & 1; x->fw = (u8)s;
            if (!(w >> 21 & 1)) { if (k == 3 || i6 >= (sf ? 64 : 32)) BAD fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R); fld(x, 16, zr(rm), R); return; }
            if (k) BAD if ((w >> 10 & 7) > 4) { x->k = K_LEAVE; return; }
            fld(x, 0, s ? zr(rd) : rd, W); fld(x, 5, rn, R); fld(x, 16, zr(rm), R); return;
        }
        if (w >> 24 & 1) {
            int op = w >> 21 & 7, o0 = w >> 15 & 1;
            if (w >> 29 & 3) BAD
            if (op && !sf) BAD
            if (!(op == 0 || op == 1 || op == 5 || ((op == 2 || op == 6) && !o0))) BAD
            if (op == 2 || op == 6) x->w = w |= 31u << 10;
            fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R); fld(x, 16, zr(rm), R); fld(x, 10, zr(w >> 10 & 31), R); return;
        }
        int op2 = w >> 21 & 15, s = w >> 29 & 1;
        if (op2 == 0 && !i6) { x->fr = 1; x->fw = (u8)s; fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R); fld(x, 16, zr(rm), R); return; }
        if (op2 == 2 && s && !(w >> 10 & 1) && !(w >> 4 & 1)) { x->fr = x->fw = 1; fld(x, 5, zr(rn), R); if (!(w >> 11 & 1)) fld(x, 16, zr(rm), R); return; }
        if (op2 == 4 && !s && !(w >> 11 & 1)) { x->fr = 1; fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R); fld(x, 16, zr(rm), R); return; }
        if (op2 == 6 && !s) {
            fld(x, 0, zr(rd), W); fld(x, 5, zr(rn), R);
            if (w >> 30 & 1) { if (rm || i6 > 5 || (i6 == 3 && !sf)) BAD return; }
            if (!(i6 == 2 || i6 == 3 || (i6 >= 8 && i6 <= 11) || (i6 >> 3 == 2 && sf == ((i6 & 3) == 3)))) BAD
            fld(x, 16, zr(rm), R); return;
        }
        BAD
    }
    if ((op0 & 7) == 7) { if (is_bad(j->in, w)) BAD if (unalloc(w)) { x->k = K_LEAVE; return; } vec(j, x); return; }
    if (w >> 16 == 0 || w == 0xE7FFDEFE) { trap(x, WHY_UDF); return; }
    BAD
}
#undef BAD

/* ------------------------------------------------------------------ writing */
static void e(J *j, u32 w) { GROW(j->c, j->nc, j->cc, 1); j->c[j->nc++] = w; }
static void movk(J *j, int d, u64 v) {                                                 /* (never the flags) */
    int nz = 0, no = 0; for (int i = 0; i < 4; i++) { u32 h = v >> 16 * i & 0xFFFF; nz += h != 0; no += h != 0xFFFF; }
    int neg = no < nz, first = 1;
    for (int i = 0; i < 4; i++) {
        u32 h = v >> 16 * i & 0xFFFF; if (h == (neg ? 0xFFFFu : 0u) || (FAULT(8) && i == 1 && v >> 48 == 0 && !first)) continue;
        if (first) e(j, (neg ? 0x92800000 : 0xD2800000) | (u32)i << 21 | (neg ? ~h & 0xFFFF : h) << 5 | d), first = 0;
        else e(j, 0xF2800000 | (u32)i << 21 | h << 5 | d);
    }
    if (first) e(j, (neg ? 0x92800000 : 0xD2800000) | d);
}
static void mb(J *j) { e(j, 0xD2C02000 | MB); }                                        /* movz x17, #0x100, lsl #32 */
static void mov(J *j, int d, int s) { if (d != s) e(j, 0xAA0003E0 | s << 16 | d); }
static void addr(J *j, int d, int n, int m) { e(j, 0x8B000000 | m << 16 | n << 5 | d); }
static void subr(J *j, int d, int n, int m) { e(j, 0xCB000000 | m << 16 | n << 5 | d); }
static void ldx(J *j, int t, int n, u32 off) { e(j, 0xF9400000 | off / 8 << 10 | n << 5 | t); }
static void stx(J *j, int t, int n, u32 off) { e(j, 0xF9000000 | off / 8 << 10 | n << 5 | t); }
static void ldq(J *j, int t, int n, u32 off) { e(j, 0x3DC00000 | off / 16 << 10 | n << 5 | t); }
static void stq(J *j, int t, int n, u32 off) { e(j, 0x3D800000 | off / 16 << 10 | n << 5 | t); }
static void addi(J *j, int d, int n, i64 v) {                                          /* any constant; flags untouched; not SP */
    u32 op = v < 0 ? 0xD1000000 : 0x91000000; u64 a = v < 0 ? 0 - (u64)v : (u64)v;
    if (!a) { mov(j, d, n); return; }
    if (a >> 24) { abort(); }
    if (a >> 12) { e(j, op | 1u << 22 | (u32)(a >> 12) << 10 | n << 5 | d); n = d; }
    if (a & 0xFFF) e(j, op | (u32)(a & 0xFFF) << 10 | n << 5 | d);
}
static void ext(J *j, int kind, u32 sym) { GROW(j->ext, j->next, j->cext, 1); Ext *x = &j->ext[j->next++]; x->at = j->nc; x->kind = (u8)kind; x->sym = sym; e(j, 0); }

static void aforget(J *j, int g) { if (FAULT(2)) return; for (int i = 0; i < 2; i++) if (j->ag[i] == g) j->ag[i] = -1; }
/* the home gets the value of the context, or the constant */
static void fill(J *j, int g) {
    if (g >= 32) { ldq(j, g - 32, j->ctx, 256 + 16 * (g - 32)); j->inreg |= 1ull << g; j->in->stats[5]++; return; }
    int h = j->home[g] < 0 ? T0 : j->home[g];
    if (j->konst >> g & 1) { movk(j, h, j->k[g] + (g == SP ? 1ull << 40 : 0)); j->konst &= ~G(g); }
    else { ldx(j, h, j->ctx, 8 * g); j->in->stats[5]++; if (g == SP) addr(j, h, h, MB); }
    if (j->home[g] < 0) stx(j, T0, 31, j->slot[g]);
    j->inreg |= G(g);
}
static int rd(J *j, int g, int tmp) {
    if (g == ZR) return 31;
    if (j->konst >> g & 1 && j->home[g] < 0) { movk(j, tmp, j->k[g]); return tmp; }
    if (!(j->inreg >> g & 1)) {
        if (j->home[g] < 0 && !(j->konst >> g & 1)) { ldx(j, tmp, j->ctx, 8 * g); j->in->stats[5]++; stx(j, tmp, 31, j->slot[g]); j->inreg |= G(g); return tmp; }
        fill(j, g);
    }
    if (g == SP && !FAULT(26)) { subr(j, tmp, j->home[g], MB); return tmp; }
    if (j->home[g] < 0) { ldx(j, tmp, 31, j->slot[g]); return tmp; }
    return j->home[g];
}
static int wr(J *j, int g, int tmp) { return g == ZR ? 31 : g == SP || j->home[g] < 0 ? tmp : j->home[g]; }
static void wrote(J *j, int g, int h) {
    if (g == ZR) return;
    if (g == SP) addr(j, j->home[g], h, MB); else if (j->home[g] < 0 && !FAULT(36)) stx(j, h, 31, j->slot[g]);
    j->inreg |= G(g); j->dirty |= G(g); j->konst &= ~G(g); aforget(j, g);
}
static void konst(J *j, int g, u64 v) { j->k[g] = v; j->konst |= G(g); j->dirty |= G(g); j->inreg &= ~G(g); aforget(j, g); }
/* the context gets those of m that are dirty */
static void sync(J *j, u64 m) {
    m &= j->dirty; j->dirty &= ~m; if (FAULT(1) && m & 0x3FF80000) m &= m - 1;
    int pend = -1, ph = 0;
    for (int g = 0; g < 32; g++) {
        int h = -1;
        if (m >> g & 1) {
            int t = pend >= 0 && ph == T0 ? T1 : T0;
            if (j->konst >> g & 1) { movk(j, t, j->k[g]); h = t; }
            else if (g == SP) { subr(j, t, j->home[g], MB); h = t; }
            else if (j->home[g] < 0) { ldx(j, t, 31, j->slot[g]); h = t; }
            else h = j->home[g];
            j->in->stats[5]++;
        }
        if (pend >= 0) {
            if (h >= 0) { e(j, 0xA9000000 | (u32)pend << 15 | h << 10 | j->ctx << 5 | ph); pend = -1; continue; }
            stx(j, ph, j->ctx, 8 * pend); pend = -1;
        }
        if (h >= 0) { if (g < 31) pend = g, ph = h; else stx(j, h, j->ctx, 8 * g); }
    }
    for (int v = 0; v < 32; v++) if (m >> (32 + v) & 1) {
        if (v < 31 && m >> (33 + v) & 1) { e(j, 0xAD000000 | (u32)(16 + v) << 15 | (v + 1) << 10 | j->ctx << 5 | v); v++; }
        else stq(j, v, j->ctx, 256 + 16 * v);
        j->in->stats[5]++;
    }
}
static void after_call(J *j, u64 lost) {
    if (FAULT(17)) lost &= ~ALLV;
    if (FAULT(34) && lost == ~0ull) lost = CALLER | ALLV;
    j->inreg &= ~lost; j->konst &= ~lost; j->ag[0] = j->ag[1] = -1; mb(j);
}
/* what the blocks of a jump want: their H in the homes, the rest of what they may read in the context */
static void conform(J *j, u64 H, u64 clean) {
    u64 d = j->dirty & clean; if (d && !FAULT(32)) sync(j, d);
    for (u64 m = H & ~j->inreg; m; m &= m - 1) {
        int g = __builtin_ctzll(m);
        if (g >= 32 && g < 63 && m >> (g + 1) & 1) { int v = g - 32; e(j, 0xAD400000 | (u32)(16 + v) << 15 | (v + 1) << 10 | j->ctx << 5 | v); j->inreg |= 3ull << g; j->in->stats[5]++; m &= m - 1; continue; }
        fill(j, g);
    }
}
static u64 wantH(J *j, u32 b) { return j->b[b].H; }
static u64 wantC(J *j, u32 b) { return j->b[b].L & ~j->b[b].H; }
static void go(J *j, u32 w, int kind, u32 blk) { GROW(j->fix, j->nfix, j->cfix, 1); Fix f = {j->nc, blk, (u8)kind}; j->fix[j->nfix++] = f; e(j, w); }

static void epilogue(J *j) {
    if (!j->framed) return;
    int off = -16;
    for (int r = 19; r < 29; r += 2) if (j->saved >> r & 3) { e(j, 0xA9400000 | ((u32)(off / 8) & 127) << 15 | r << 10 | 29 << 5 | (r + 1)); off -= 16; }
    for (int r = 8; r < 16; r += 2) if (j->dsaved >> r & 3) { e(j, 0x6D400000 | ((u32)(off / 8) & 127) << 15 | r << 10 | 29 << 5 | (r + 1)); off -= 16; }
    e(j, 0x910003BF);                                                                  /* mov sp, x29 */
    e(j, 0xA8C17BFD);                                                                  /* ldp x29, x30, [sp], #16 */
}
static void prologue(J *j) {
    if (!j->framed) { if (j->hasex) abort(); return; }
    e(j, 0xA9BF7BFD); e(j, 0x910003FD);                                                /* stp x29, x30, [sp, #-16]!; mov x29, sp */
    if (j->frame) { if (j->frame >> 12) e(j, 0xD14003FF | j->frame >> 12 << 10); if (j->frame & 0xFFF) e(j, 0xD10003FF | (j->frame & 0xFFF) << 10); }
    int off = -16;
    for (int r = 19; r < 29; r += 2) if (j->saved >> r & 3) { e(j, 0xA9000000 | ((u32)(off / 8) & 127) << 15 | r << 10 | 29 << 5 | (r + 1)); off -= 16; }
    for (int r = 8; r < 16; r += 2) if (j->dsaved >> r & 3) { e(j, 0x6D000000 | ((u32)(off / 8) & 127) << 15 | r << 10 | 29 << 5 | (r + 1)); off -= 16; }
}
static void trapcode(J *j, int why, int pcreg, u64 pc) {                               /* rt_trap(c, pc, why): does not return */
    j->in->stats[6]++; sync(j, ~0ull);                                                /* (pcreg: a guest register, ZR, or -1) */
    if (pcreg >= 0) { int r = rd(j, pcreg, 1); mov(j, 1, r); } else movk(j, 1, pc + 4 * FAULT(25));
    ext(j, X_ADRP, (u32)why); ext(j, X_ADD, (u32)why);
    mov(j, 0, j->ctx); ext(j, X_BL, S_TRAP); e(j, 0xD4200020);
}
static const Pad *pad_at(In *in, u32 pc) {
    u64 lo = 0, hi = in->npad; while (lo < hi) { u64 m = (lo + hi) / 2; if (in->pad[m].pc < pc) lo = m + 1; else hi = m; }
    return lo < in->npad && in->pad[lo].pc == pc ? &in->pad[lo] : 0;
}
static const Tab *tab_at(In *in, u32 pc) {
    u64 lo = 0, hi = in->ntab; while (lo < hi) { u64 m = (lo + hi) / 2; if (in->tab[m].pc < pc) lo = m + 1; else hi = m; }
    return lo < in->ntab && in->tab[lo].pc == pc ? &in->tab[lo] : 0;
}
static int inside(J *j, u32 t) { return t - j->start < 4 * j->n && !(t & 3); }
static int entry_of(J *j, u32 t) { return t < j->in->img_len && !(t & 3) && j->in->entry[t >> 2] & E_ENTRY; }

/* the host register holding guest g + RT_MEMBASE */
static int base_of(J *j, int g, i64 k) {
    if (g == 255) { j->alast = 0; j->ag[0] = -1; movk(j, AREG[0], (u64)k + (1ull << 40)); return AREG[0]; }
    if (g == SP) { if (!(j->inreg >> SP & 1)) fill(j, SP); return j->home[SP]; }
    for (int i = 0; i < 2; i++) if (j->ag[i] == g) { j->alast = (u8)i; return AREG[i]; }
    int i = !j->alast; j->alast = (u8)i;
    if (j->konst >> g & 1) movk(j, AREG[i], j->k[g] + (1ull << 40));
    else { int h = rd(j, g, AREG[i]); addr(j, AREG[i], h, MB); }
    j->ag[i] = g; return AREG[i];
}
static void vdid(J *j, u64 def) { j->inreg |= def & ALLV; j->dirty |= def & ALLV; }
static void vneed(J *j, u64 use) { for (u64 m = use & ALLV & ~j->inreg; m; m &= m - 1) fill(j, __builtin_ctzll(m)); }

static void plain(J *j, Ins *x) {                                                      /* the word with its fields changed */
    const int T[3] = {T0, T1, T2}; u32 w = x->w; int t = 0, out[4] = {0};
    vneed(j, x->use);
    for (int i = 0; i < x->nf; i++) if (x->f[i].rw & R) {
        int h = -1;
        for (int q = 0; q < i; q++) if (x->f[q].rw & R && x->f[q].g == x->f[i].g) h = out[q];
        if (h < 0) { h = rd(j, x->f[i].g, T[t]); if (h == T[t]) t++; }
        out[i] = h;
    }
    for (int i = 0; i < x->nf; i++) {
        if (x->f[i].rw == W) out[i] = wr(j, x->f[i].g, i && x->f[i].pos == 10 ? T1 : T0);
        w = (w & ~(31u << x->f[i].pos)) | (u32)out[i] << x->f[i].pos;
    }
    e(j, w);
    for (int i = 0; i < x->nf; i++) if (x->f[i].rw & W) wrote(j, x->f[i].g, out[i]);
    vdid(j, x->def);
}
/* Store marks (In.marks: SSBU_STORE_MARKS=1): table at RT_MEMBASE + (guest >> 8).
 * MB (x17) already holds RT_MEMBASE. In.marks == 1 emits strb (NOT safe with SSBU_RB_LOOK=1);
 * In.marks == 2 emits stlrb (release semantics for Arm ordering with SSBU_RB_LOOK=1, default).
 * Never touches NZCV flags. The value written must be 1 (hle_rb_marks.h, hle_rb_look.h).
 * Idea, 256-byte block and 128-byte reach: AlephZeroChill (osu-dragoon, GPL-3.0; Dragoon, MIT). */
static void emit_mark_from(J *j, int src, int dst, int t) {
    if (!j->in->marks || FAULT(42)) return;
    e(j, 0x8B402000 | (u32)src << 16 | (u32)MB << 5 | (u32)dst);                       /* add xdst, MB, xsrc, lsr #8 */
    e(j, 0x52800020 | (u32)t);                                                         /* mov wt, #1 */
    e(j, (j->in->marks == 1 ? 0x39000000u : 0x089FFC00u) | (u32)dst << 5 | (u32)t);    /* strb / stlrb wt, [xdst] */
}
static void emit_mark(J *j, int a, int t) { emit_mark_from(j, a, a, t); }
static int by_place(const void *a, const void *b) { const Mark *p = a, *q = b; return p->at < q->at ? -1 : p->at > q->at; }
static int plain_store(const Ins *x, i64 *d, int *size) {
    if (x->k != K_MEM || !x->st || x->atomic || x->mode == M_REG) return 0;
    if (x->mode == M_STRUCT && x->rm != 255 && x->rm != 31) return 0;
    *d = (x->mode == M_POST || x->mode == M_STRUCT) ? 0 : x->imm;
    *size = x->stsz;
    return 1;
}
typedef struct { u32 rn, age, last; i64 lo, hi, cum; u8 count; } MGroup;
static void flush_mgroup(J *j, MGroup *g) {
    GROW(j->mk, j->nmk, j->cmk, 1);
    Mark m = { g->last, (u8)g->rn, g->count, (i32)(g->lo - g->cum) };
    j->mk[j->nmk++] = m;
}
static void flush_all_mgroups(J *j, MGroup *g, int *ng) {
    for (int q = 0; q < *ng; q++) flush_mgroup(j, &g[q]);
    *ng = 0;
}
static void plan_marks(J *j) {
    j->nmk = j->mk_next = 0;
    for (u32 b = 0; b < j->nb; b++) {
        Blk *blk = &j->b[b]; MGroup g[16]; int ng = 0; u32 age[32] = {0}, from = j->nmk; i64 cum[32] = {0};
        for (u32 i = blk->first; i < blk->end; i++) {
            Ins *x = &j->i[i]; i64 d; int size, k = -1;
            int barrier = x->k == K_BL || x->k == K_BLR || x->k == K_SVC || x->k == K_TICKS || x->k == K_TRAP
                       || x->k == K_FENCE || x->k == K_CLREX || x->k == K_LXR || x->k == K_SXR || x->atomic;
            if (barrier) {
                flush_all_mgroups(j, g, &ng);
                for (int r = 0; r < 32; r++) age[r]++, cum[r] = 0;
                continue;
            }
            if (plain_store(x, &d, &size)) {
                x->coalesced = 1;
                if (x->rn < 31) {
                    i64 lo = cum[x->rn] + d, hi = lo + size;
                    for (int q = 0; q < ng && k < 0; q++) if (g[q].rn == x->rn && g[q].age == age[x->rn]) {
                        i64 a = g[q].lo < lo ? g[q].lo : lo, z = g[q].hi > hi ? g[q].hi : hi;
                        i64 rel = a - cum[x->rn];
                        if (z - a <= MARK_REACH && rel > -(1 << 23) && rel < (1 << 23)) {
                            k = q; g[q].lo = a; g[q].hi = z;
                            if (g[q].count < 255) g[q].count++;
                        }
                    }
                    if (k < 0) {
                        if (ng == 16) { flush_mgroup(j, &g[0]); memmove(g, g + 1, sizeof g - sizeof *g); ng = 15; }
                        k = ng++; g[k].rn = x->rn; g[k].age = age[x->rn]; g[k].lo = lo; g[k].hi = hi; g[k].count = 1;
                    }
                }
            }
            int wb_const = x->k == K_MEM && ((x->mode == M_POST || x->mode == M_PRE) || (x->mode == M_STRUCT && x->rm == 31));
            for (u32 w = (u32)x->def; w; w &= w - 1) {
                int r = __builtin_ctz(w);
                if (r >= 31) continue;
                i64 delta = 0; int tracked = 0;
                if (r == x->rn && wb_const) delta = x->imm, tracked = 1;
                else if (x->k == K_ADDI && x->rd == r && x->rn == r) delta = x->imm, tracked = 1;
                if (tracked) {
                    i64 ncum = cum[r] + delta;
                    for (int q = 0; q < ng; ) {
                        i64 rel = g[q].lo - ncum;
                        if (g[q].rn == (u32)r && g[q].age == age[r] && (rel <= -(1 << 23) || rel >= (1 << 23))) {
                            flush_mgroup(j, &g[q]); memmove(g + q, g + q + 1, (size_t)(ng - q - 1) * sizeof *g); ng--;
                        } else q++;
                    }
                    cum[r] = ncum;
                } else {
                    age[r]++; cum[r] = 0;
                }
            }
            if (k >= 0) { g[k].last = i; g[k].cum = cum[g[k].rn]; }
        }
        flush_all_mgroups(j, g, &ng);
        if (j->nmk - from > 1) qsort(j->mk + from, j->nmk - from, sizeof(Mark), by_place);
    }
}
static void marks_after(J *j, u32 q) {
    while (j->mk_next < j->nmk && j->mk[j->mk_next].at < q) j->mk_next++;
    for (; j->mk_next < j->nmk && j->mk[j->mk_next].at == q; j->mk_next++) {
        const Mark *mk = &j->mk[j->mk_next];
        if (FAULT(43) && mk->count > 1 && !j->fault_hit) { j->fault_hit = 1; continue; }
        int g = rd(j, mk->rn, T0);
        j->ag[0] = -1;
        if (!mk->d) emit_mark_from(j, g, AREG[0], T2);
        else { addi(j, AREG[0], g, mk->d); emit_mark(j, AREG[0], T2); }
    }
}
static void memop(J *j, Ins *x) {
    u32 w = x->w; int g = x->rn;
    /* (the operands first: a slot's register must not land where the address is) */
    vneed(j, x->use);
    int out[4] = {0}, t = 0; const int T[3] = {T0, T1, T2};
    int b = base_of(j, g, x->imm);
    for (int i = 0; i < x->nf; i++) {
        int f = x->f[i].g, h;
        if (x->f[i].rw == W) h = wr(j, f, FAULT(11) ? T0 : T[t]); else h = rd(j, f, T[t]);
        if (h == T[t]) t++;
        out[i] = h; w = (w & ~(31u << x->f[i].pos)) | (u32)h << x->f[i].pos;
    }
    w = (w & ~(31u << 5)) | (u32)b << 5;
    if (FAULT(29) && x->mode == M_REG) w |= 3u << 13;
    int pair = (w >> 27 & 7) == 5, wb = 0;
    if (x->mode == M_STRUCT) {
        if (x->rm != 255) { w &= ~(1u << 23 | 31u << 16); wb = 1; }
    } else if (x->mode == M_POST || x->mode == M_PRE) {
        if (g == SP) { if (!FAULT(10)) j->dirty |= G(SP); }
        else {
            wb = 1;
            if (pair) { w = (w & ~(3u << 23)) | 2u << 23; if (x->mode == M_POST) w &= ~(127u << 15); }
            else { w &= ~(3u << 10); if (x->mode == M_POST) w &= ~(0x1FFu << 12); }
        }
    }
    e(j, w);
    if (j->in->marks && x->st && !x->coalesced) {
        int ai = b == AREG[0] ? 1 : 0, a = AREG[ai];
        j->ag[ai] = -1;
        subr(j, a, b, MB);
        if (x->mode == M_REG) {
            int rm_h = (int)(w >> 16 & 31), opt = (int)(w >> 13 & 7), sh = (w >> 12 & 1) ? __builtin_ctz(x->stsz) : 0;
            e(j, 0x8B200000 | (u32)rm_h << 16 | (u32)opt << 13 | (u32)sh << 10 | (u32)a << 5 | (u32)a);
        } else if (x->mode == M_POST) {
            if (g == SP) addi(j, a, a, -x->imm);
        } else if (x->mode == M_PRE) {
            if (g != SP) addi(j, a, a, x->imm);
        } else if (x->mode == M_OFF && x->imm) {
            addi(j, a, a, x->imm);
        }
        emit_mark(j, a, T0);
    }
    for (int i = 0; i < x->nf; i++) if (x->f[i].rw & W) wrote(j, x->f[i].g, out[i]);
    vdid(j, x->def);
    if (!wb || (FAULT(9) && pair)) return;
    if (x->mode == M_STRUCT && x->rm != 31) {
        int m = rd(j, x->rm, T0);
        if (g == SP) { addr(j, j->home[SP], j->home[SP], m); j->dirty |= G(SP); }
        else { int n = rd(j, g, T1), d = wr(j, g, T1); addr(j, d, n, m); wrote(j, g, d); }
    } else if (g == SP) { addi(j, j->home[SP], j->home[SP], x->imm); j->dirty |= G(SP); }
    else if (j->konst >> g & 1) konst(j, g, j->k[g] + (u64)x->imm);
    else { int n = rd(j, g, T1), d = wr(j, g, T1); addi(j, d, n, x->imm); wrote(j, g, d); }
}

/* after the context is right and the callee's address known: the call itself, with its landing pad if it has one */
static void docall(J *j, u32 pc, u32 sym, int reg) {   /* (sym 0: through reg) */
    const Pad *p = pad_at(j->in, pc); mov(j, 0, j->ctx);
    u32 at = j->nc;
    if (sym) ext(j, X_BL, sym); else e(j, 0xD63F0000 | reg << 5);
    if (p && inside(j, p->lp)) { GROW(j->site, j->nsite, j->csite, 1); Site s = {at, j->nc, 0, p->lp, (u8)p->any_sp}; j->site[j->nsite++] = s; }
}
static void padsp(J *j, u32 pc) {                                                      /* (the pad compares SP: in its home before the call) */
    const Pad *p = pad_at(j->in, pc); if (p && !FAULT(7) && inside(j, p->lp) && !(j->inreg >> SP & 1)) fill(j, SP);
}
/* a plugin's flags go out of a function at its calls and returns and come in after a call and at the entry, in the top bits of the
 * context's FPSR (tools/lift.py FLAGS_IN, FLAGS_OUT) */
static void flagsout(J *j) {
    if (!j->in->xfer) return;
    e(j, 0xD53B4200 | T0); e(j, 0xD35CFC00 | T0 << 5 | T0); e(j, 0xB9400000 | 772 / 4 << 10 | j->ctx << 5 | T1);   /* mrs, lsr #28, ldr */
    e(j, 0x33040C00 | T0 << 5 | T1); if (!FAULT(40)) e(j, 0xB9000000 | 772 / 4 << 10 | j->ctx << 5 | T1);            /* bfi #28, #4, str */
}
static void flagsin(J *j) { e(j, 0xB9400000 | 772 / 4 << 10 | j->ctx << 5 | T0); if (!FAULT(41)) e(j, 0xD51B4200 | T0); }
static void tail(J *j, u32 t) {
    if (j->in->entry[t >> 2] & (E_HOOKABLE | E_SETJMP)) { j->left = LEFT_HOOK; return; }
    flagsout(j);
    sync(j, ~0ull); mov(j, 0, j->ctx); epilogue(j); ext(j, X_B, S_FIXED + t / 4);
}

/* the last instruction of a block that jumps to t: a block here, another function, or nowhere (a trap) */
static void jump(J *j, Ins *x, u32 pc, u32 next) {
    u32 t = x->target; int here = inside(j, t), cond = x->k != K_B;
    if (!here && !entry_of(j, t)) { trapcode(j, WHY_UNSUP, -1, j->in->base + pc); return; }
    u32 tb = here ? j->blk_of[(t - j->start) / 4] : 0, nx = next;
    u64 H = here ? wantH(j, tb) : 0, C = here ? wantC(j, tb) : ~0ull;
    if (cond && nx != ~0u) { H |= wantH(j, nx); C |= wantC(j, nx); } else if (cond) C = ~0ull;
    conform(j, H, C);
    if (!cond) { if (!here) { tail(j, t); return; } if (tb != nx) go(j, 0x14000000, 0, tb); return; }
    u32 w = x->w; int r = x->k == K_BCOND ? 0 : rd(j, x->nf ? x->f[0].g : ZR, T0);
    if (x->k != K_BCOND) w = (w & ~31u) | (u32)r;
    if (FAULT(14) && x->k == K_CBZ) w &= ~(1u << 31);
    int kind = x->k == K_TBZ ? 2 : 1, lng = !here || j->far || (kind == 2 ? j->n > 1200 && !FAULT(100) : j->n > 40000);   /* (FAULT(100): no mistake, the second try's test) */
    if (!lng) { go(j, w & (kind == 2 ? ~(0x3FFFu << 5) : ~(0x7FFFFu << 5)), kind, tb); return; }
    /* the other way round, over a long jump */
    if (!FAULT(13)) w = x->k == K_BCOND ? w ^ 1 : w ^ 1u << 24;
    u32 at = j->nc; e(j, 0);
    if (here) go(j, 0x14000000, 0, tb); else { u64 a = j->inreg, d = j->dirty, k = j->konst; tail(j, t); j->inreg = a; j->dirty = d; j->konst = k; }
    u32 dist = j->nc - at;
    j->c[at] = kind == 2 ? (w & ~(0x3FFFu << 5)) | dist << 5 : (w & ~(0x7FFFFu << 5)) | dist << 5;
}
static void table(J *j, Ins *x, u32 pc, const Tab *t) {
    if (!t->n) { trapcode(j, WHY_TABLE, -1, j->in->base + pc); return; }
    const u32 *ts = j->in->targets + t->first; u32 lo = ts[0], hi = ts[t->n - 1]; u64 H = 0, C = 0;
    for (u32 i = 0; i < t->n; i++) { u32 b = j->blk_of[(ts[i] - j->start) / 4]; H |= wantH(j, b); C |= wantC(j, b); }
    conform(j, H, C);
    int r = rd(j, x->rn == 31 ? ZR : x->rn, T0); u32 span = (hi - lo) / 4 + 1;
    /* (no compare: the flags may be live) T1 = (r - lo) ror 2: its place in the table, or past any table */
    movk(j, AREG[0], j->in->base + lo); subr(j, T1, r, AREG[0]); e(j, 0x93C00800 | T1 << 16 | T1 << 5 | T1);
    int bits = 32 - __builtin_clz(span); u32 size = 1u << bits;
    e(j, 0xD340FC00 | (u32)bits << 16 | T1 << 5 | AREG[0]);                             /* lsr x16, T1, bits */
    u32 miss = j->nc; e(j, 0xB5000000 | AREG[0]);                                       /* cbnz x16, miss */
    u32 adr = j->nc; e(j, 0); e(j, 0xB8A07800 | T1 << 16 | AREG[0] << 5 | T1);          /* adr x16, table; ldrsw T1, [x16, T1, lsl 2] */
    addr(j, AREG[0], AREG[0], T1); e(j, 0xD61F0000 | AREG[0] << 5);
    u32 m = j->nc; j->c[miss] |= (m - miss) << 5; { u64 a = j->inreg, d = j->dirty, k = j->konst; trapcode(j, WHY_MISS, x->rn == 31 ? ZR : x->rn, 0); j->inreg = a; j->dirty = d; j->konst = k; }
    u32 at = j->nc; j->c[adr] = 0x10000000 | (at - adr) << 5 | AREG[0];
    for (u32 i = 0, q = 0; i < size; i++) {
        while (q < t->n && ts[q] < lo + 4 * i) q++;
        if (q < t->n && (ts[q] == lo + 4 * i || FAULT(12))) { GROW(j->tabat, j->ntabs, j->ctabs, 1); j->tabat[j->ntabs++] = at; GROW(j->fix, j->nfix, j->cfix, 1); Fix f = {j->nc, j->blk_of[(ts[q] - j->start) / 4], 3}; j->fix[j->nfix++] = f; e(j, at); }
        else e(j, (m - at) * 4);
    }
}

static void insn(J *j, Ins *x, u32 pc, u32 next) {
    switch (x->k) {
    case K_NOP: return;
    case K_CONST: konst(j, x->rd, (u64)x->imm); return;
    case K_ADDI:
        if (x->rd == SP && x->rn == SP) { if (!(j->inreg >> SP & 1)) fill(j, SP); addi(j, j->home[SP], j->home[SP], x->imm); j->dirty |= G(SP); return; }
        if (x->rd != SP && j->konst >> x->rn & 1) { konst(j, x->rd, j->k[x->rn] + (u64)x->imm * (FAULT(35) ? 2 : 1)); return; }
        plain(j, x); return;
    case K_PLAIN: plain(j, x); return;
    case K_MEM: memop(j, x); return;
    case K_B: case K_BCOND: case K_CBZ: case K_TBZ: jump(j, x, pc, next); return;
    case K_BL: {
        if (!entry_of(j, x->target) && !(x->target < j->in->img_len)) { j->left = LEFT_TARGET; return; }
        int ex = j->exact || j->in->entry[x->target >> 2] & E_EXACT;
        if (j->in->entry[x->target >> 2] & E_SETJMP) { j->left = LEFT_SETJMP; return; }
        if (j->in->entry[x->target >> 2] & E_HOOKABLE) { j->left = LEFT_HOOK; return; }
        padsp(j, pc); konst(j, 30, j->in->base + pc + (FAULT(6) ? 0 : 4)); sync(j, ex || j->careful ? ~0ull : SYNC); docall(j, pc, S_FIXED + x->target / 4, 0);
        after_call(j, ex ? ~0ull : CALLER | ALLV); return; }
    case K_BLR: {
        padsp(j, pc); if (FAULT(28)) konst(j, 30, j->in->base + pc + 4);
        int r = rd(j, x->rn == 31 ? ZR : x->rn, T2); mov(j, T2, r);
        konst(j, 30, j->in->base + pc + 4); sync(j, j->exact || j->careful ? ~0ull : SYNC);
        mov(j, 0, T2);
        /* (the lookup stands in the C path's try too: it throws nothing) */
        ext(j, X_BL, S_LOOKUP); mov(j, 8, 0); docall(j, pc, 0, 8); after_call(j, j->exact ? ~0ull : CALLER | ALLV); return; }
    case K_BR: {
        const Tab *t = tab_at(j->in, pc); if (t) { table(j, x, pc, t); return; }
        int r = rd(j, x->rn == 31 ? ZR : x->rn, T2); mov(j, T2, r); sync(j, ~0ull); mov(j, 0, T2); ext(j, X_BL, S_LOOKUP);
        mov(j, 16, 0); mov(j, 0, j->ctx); epilogue(j); e(j, 0xD61F0200); return; }
    case K_RET: sync(j, FAULT(31) ? ~PERSIST : ~0ull); epilogue(j); e(j, 0xD65F03C0); return;
    case K_SVC: sync(j, j->exact || j->careful ? ~0ull : SYNC); movk(j, 1, (u64)x->imm & (FAULT(30) ? 0xFF : ~0ull)); mov(j, 0, j->ctx); ext(j, X_BL, S_SVC); after_call(j, j->exact ? ~0ull : CALLER | ALLV); return;
    case K_TRAP: trapcode(j, x->why, -1, j->in->base + pc); return;
    case K_FENCE: e(j, 0xD5033BBF); return;
    case K_CLREX: if (!FAULT(27)) stx(j, 31, 31, j->exslot); return;
    case K_MRS: { int d = wr(j, x->rd, T0); if (x->sf) ldx(j, d, j->ctx, (u32)x->imm); else e(j, 0xB9400000 | (u32)x->imm / 4 << 10 | j->ctx << 5 | d); wrote(j, x->rd, d); return; }
    case K_MSR: { int r = rd(j, x->rd == 31 ? ZR : x->rd, T0); if (x->sf) stx(j, r, j->ctx, (u32)x->imm); else e(j, 0xB9000000 | (u32)x->imm / 4 << 10 | j->ctx << 5 | r); return; }
    case K_TICKS: sync(j, CALLER | ALLV); ext(j, X_BL, S_TICKS); mov(j, T0, 0); after_call(j, FAULT(24) ? 0 : CALLER | ALLV);
        if (x->rd != 31) { int d = wr(j, x->rd, T0); mov(j, d, T0); wrote(j, x->rd, d); } return;
    case K_ZVA: { int r = rd(j, x->rn == 31 ? ZR : x->rn, T0); e(j, 0x927AE400 | r << 5 | T0); addr(j, T0, T0, MB); for (u32 i = 0; i < (FAULT(20) ? 3 : 4); i++) e(j, 0xA9007C00 | i * 2 << 15 | T0 << 5 | 31);
        if (j->in->marks) { j->ag[0] = -1; subr(j, AREG[0], T0, MB); emit_mark(j, AREG[0], T2); } return; }
    case K_LXR: {
        int b = base_of(j, x->rn, 0), g = rd(j, x->rn, T0); stx(j, g, 31, j->exslot);
        e(j, (x->sf ? 0x08DFFC00 : 0x39400000) | (u32)x->mode << 30 | b << 5 | T0); stx(j, T0, 31, j->exslot + 8);
        if (x->rm != 31) { int d = wr(j, x->rm, T0); mov(j, d, T0); wrote(j, x->rm, d); } return; }
    case K_SXR: {
        int b = base_of(j, x->rn, 0), g = rd(j, x->rn, T1); ldx(j, T0, 31, j->exslot); e(j, 0xCA000000 | g << 16 | T0 << 5 | T0);
        int v = rd(j, x->rm == 31 ? ZR : x->rm, T1);
        u32 f1 = j->nc; e(j, 0); ldx(j, T0, 31, j->exslot + 8);
        e(j, 0x08E0FC00 | (u32)x->mode << 30 | T0 << 16 | b << 5 | v);                 /* casal T0, v, [b] */
        if (j->in->marks) { int ai = b == AREG[0] ? 1 : 0, a = AREG[ai]; j->ag[ai] = -1; subr(j, a, b, MB); emit_mark(j, a, T2); }
        /* (the bits compared are the store's, as in cas##N: the load before it may have been a wider one) */
        ldx(j, T2, 31, j->exslot + 8); e(j, (x->mode < 3 && !FAULT(37) ? 0x4A000000 : 0xCA000000) | T2 << 16 | T0 << 5 | T0);
        if (x->mode < 2 && !FAULT(37)) e(j, (x->mode ? 0x53003C00 : 0x53001C00) | T0 << 5 | T0);     /* uxth, uxtb */
        j->c[f1] = 0xB5000000 | (j->nc - f1) << 5 | T0;                                /* (T0 is not 0 on the way that skips: rs = T0 != 0) */
        if (FAULT(19)) j->c[f1] = 0xD503201F;
        /* rs = T0 != 0 without the flags: (T0 | -T0) >> 63 */
        e(j, 0xCB000000 | T0 << 16 | 31 << 5 | T2); e(j, 0xAA000000 | T2 << 16 | T0 << 5 | T0); e(j, 0xD37FFC00 | T0 << 5 | T0);
        stx(j, 31, 31, j->exslot);
        if (x->rd != 31) { int d = wr(j, x->rd, T0); mov(j, d, T0); wrote(j, x->rd, d); } return; }
    default: j->left = LEFT_FORM;
    }
}

/* ------------------------------------------------------------------ a function */
static int ends(Ins *x) { return x->k == K_B || x->k == K_BR || x->k == K_RET || (x->k == K_TRAP && x->why != WHY_UNSUP); }
static void function(J *j, const Fn *f) {
    In *in = j->in; u32 n = j->n = f->size / 4; j->start = f->start; j->left = 0; j->nc = j->nfix = j->next = j->nsite = j->ntabs = 0;
    GROW(j->i, 0, j->cap, n + 1); j->blk_of = realloc(j->blk_of, 4 * (n + 2)); memset(j->blk_of, 0, 4 * (n + 2));
    int calls = 0; u64 used = 0; u32 cnt[32] = {0}; j->careful = (in->entry[f->start >> 2] & E_CAREFUL) != 0; j->hasex = 0; j->exact = in->xfer || (in->entry[f->start >> 2] & E_EXACT_CALLER) != 0;   /* (a plugin's outlined helpers use their caller's registers) */
#define LEAD(pc) do { u32 q_ = (pc); if (q_ < n) j->blk_of[q_] = 1; } while (0)
    LEAD(0);
    for (u32 q = 0; q < n; q++) {
        Ins *x = &j->i[q]; u32 pc = f->start + 4 * q; memset(x, 0, sizeof *x); memcpy(&x->w, in->img + pc, 4); decode(j, x, pc);
        if (x->k == K_LEAVE) { j->left = LEFT_FORM; return; }
        if (in->xfer) {
            if (x->k == K_BL || x->k == K_BLR) x->fr = x->fw = 1;
            if (x->k == K_RET || (x->k == K_BR && !tab_at(in, pc)) || ((x->k == K_B || x->k == K_BCOND || x->k == K_CBZ || x->k == K_TBZ) && !inside(j, x->target))) x->fr = 1;
        }
        if ((x->k == K_B || x->k == K_BCOND || x->k == K_CBZ || x->k == K_TBZ) && x->target >= in->img_len) { j->left = LEFT_TARGET; return; }
        for (int i = 0; i < x->nf; i++) cnt[x->f[i].g]++;
        used |= x->use | x->def; if (x->k == K_MEM && x->rn < 32) cnt[x->rn]++;
        switch (x->k) {
        case K_B: case K_BCOND: case K_CBZ: case K_TBZ: LEAD(q + 1); if (inside(j, x->target)) LEAD((x->target - f->start) / 4); else calls |= x->k == K_B ? 0 : 0;
            if (!inside(j, x->target) && !entry_of(j, x->target)) calls = 1; break;
        case K_BR: { const Tab *t = tab_at(in, pc); if (t) for (u32 i = 0; i < t->n; i++) LEAD((in->targets[t->first + i] - f->start) / 4); LEAD(q + 1); calls = 1; break; }
        case K_BL: case K_BLR: { const Pad *p = pad_at(in, pc); if (p && inside(j, p->lp)) { LEAD((p->lp - f->start) / 4); used |= G(SP); } calls = 1; used |= G(30); break; }
        case K_RET: LEAD(q + 1); break;
        case K_TRAP: LEAD(q + 1); calls = 1; break;
        case K_SVC: case K_TICKS: calls = 1; break;
        case K_LXR: case K_SXR: case K_CLREX: j->hasex = 1; calls = 1; cnt[x->rn & 31]++; break;
        default: break;
        }
    }
    if (!ends(&j->i[n - 1])) calls |= !entry_of(j, f->start + f->size);
    /* blocks */
    j->nb = 0;
    for (u32 q = 0; q < n; q++) if (j->blk_of[q]) { GROW(j->b, j->nb, j->cb, 1); memset(&j->b[j->nb], 0, sizeof *j->b); if (j->nb) j->b[j->nb - 1].end = q; j->b[j->nb].first = q; j->blk_of[q] = j->nb++; }
    j->b[j->nb - 1].end = n;
    u64 S = j->careful || j->exact ? ~0ull : SYNC;
    u8 *fl = calloc(j->nb, 3);                                                         /* flags: read before written, written, live in */
    for (u32 b = 0; b < j->nb; b++) {
        Blk *k = &j->b[b]; k->tab = ~0u;
        for (u32 q = k->first; q < k->end; q++) {
            Ins *x = &j->i[q]; u32 pc = f->start + 4 * q; int call = x->k == K_BL || x->k == K_BLR || x->k == K_SVC;
            u64 rdm = x->use, sy = 0, lost = 0;
            if (call) { sy = S; lost = j->exact || (x->k == K_BL && x->target < in->img_len && in->entry[x->target >> 2] & E_EXACT) ? ~0ull : CALLER | ALLV; if (lost == ~0ull) sy = ~0ull; }
            if (x->k == K_RET || x->k == K_TRAP || (x->k == K_BR && !tab_at(in, pc))) sy = ~0ull;
            if (x->k == K_TICKS) lost = 0;
            if (x->k == K_BR && tab_at(in, pc)) sy = ~0ull;                             /* (its miss is a trap) */
            if ((x->k == K_B || x->k == K_BCOND || x->k == K_CBZ || x->k == K_TBZ) && !inside(j, x->target)) sy = ~0ull;
            k->Huse |= rdm & ~k->Hkill; k->Luse |= (rdm | sy) & ~k->Lkill;
            k->Hkill |= x->def | lost; k->Lkill |= x->def;
            if (call && lost) k->Lkill |= lost & S;
            if (call) { u64 cl = FAULT(5) ? ~0ull : S | (lost == ~0ull ? ~0ull : 0); k->gen &= ~cl; k->kill |= cl; }
            if (x->k == K_TICKS) { k->gen &= ~(CALLER | ALLV); k->kill |= CALLER | ALLV; k->Hkill |= 0; }
            k->gen |= x->def;
            if (x->fr && !fl[3 * b + 1]) fl[3 * b] = 1;
            if (x->fw) fl[3 * b + 1] = 1;
        }
        Ins *x = &j->i[k->end - 1]; u32 pc = f->start + 4 * (k->end - 1);
        if ((x->k == K_B || x->k == K_BCOND || x->k == K_CBZ || x->k == K_TBZ) && inside(j, x->target)) k->succ[k->nsucc++] = j->blk_of[(x->target - f->start) / 4];
        if (x->k == K_BR && tab_at(in, pc)) k->tab = (u32)(tab_at(in, pc) - in->tab);
        if (!ends(x) && b + 1 < j->nb) k->succ[k->nsucc++] = b + 1;
        if (!ends(x) && b + 1 == j->nb) k->Luse |= ~k->Lkill;
    }
    /* flags: live into each block (a call leaves them as they are: they are the function's own), and the calls they live over,
     * whose code keeps them in the frame; what lands on a pad finds the ones its call had */
    int keeps = 0;
    for (int more = 1, last = 0; more || !last;) { last = !more; more = 0; for (u32 b = j->nb; b--;) {
        Blk *k = &j->b[b]; int o = 0; for (int s = 0; s < k->nsucc; s++) o |= fl[3 * k->succ[s] + 2];
        if (k->tab != ~0u) for (u32 i = 0; i < in->tab[k->tab].n; i++) o |= fl[3 * j->blk_of[(in->targets[in->tab[k->tab].first + i] - f->start) / 4] + 2];
        if (in->xfer && b == j->nb - 1 && !ends(&j->i[n - 1])) o = 1;
        int v = fl[3 * b] | (o && !fl[3 * b + 1]);
        if (j->careful || last) { v = o; for (u32 q = k->end; q-- > k->first;) {
            Ins *x = &j->i[q]; int call = x->k == K_BL || x->k == K_BLR || x->k == K_SVC || x->k == K_TICKS;
            const Pad *p = j->careful && (x->k == K_BL || x->k == K_BLR) ? pad_at(in, f->start + 4 * q) : 0;
            if (in->xfer && (x->k == K_BL || x->k == K_BLR)) v = 0;                    /* (the callee's come back) */
            if (p && inside(j, p->lp)) v |= fl[3 * j->blk_of[(p->lp - f->start) / 4] + 2];
            if (call && last && v) x->keep = 1, keeps = 1;
            if (x->fw) v = 0;
            if (x->fr) v = 1; } }
        if (v != fl[3 * b + 2]) fl[3 * b + 2] = (u8)v, more = 1; } }
    int flin = fl[2]; if (j->left) { free(fl); return; }
    for (int more = 1; more;) { more = 0; for (u32 b = j->nb; b--;) {
        Blk *k = &j->b[b]; u64 H = 0, L = 0;
        for (int s = 0; s < k->nsucc; s++) H |= j->b[k->succ[s]].H, L |= j->b[k->succ[s]].L;
        if (k->tab != ~0u) for (u32 i = 0; i < in->tab[k->tab].n; i++) { Blk *t = &j->b[j->blk_of[(in->targets[in->tab[k->tab].first + i] - f->start) / 4]]; H |= t->H; L |= t->L; }
        H = k->Huse | (H & ~k->Hkill); L = k->Luse | (L & ~k->Lkill);
        if (H != k->H || L != k->L) k->H = H, k->L = L, more = 1; } }
    for (int more = 1; more;) { more = 0; for (u32 b = 0; b < j->nb; b++) {
        Blk *k = &j->b[b]; u64 d = k->gen | (k->Din & ~k->kill);
        for (int s = 0; s < k->nsucc; s++) { Blk *t = &j->b[k->succ[s]]; u64 v = t->Din | (d & t->H); if (v != t->Din) t->Din = v, more = 1; }
        if (k->tab != ~0u) for (u32 i = 0; i < in->tab[k->tab].n; i++) { Blk *t = &j->b[j->blk_of[(in->targets[in->tab[k->tab].first + i] - f->start) / 4]]; u64 v = t->Din | (d & t->H); if (v != t->Din) t->Din = v, more = 1; } } }
    /* homes */
    for (int g = 0; g < 32; g++) j->home[g] = -1, j->slot[g] = 0;
    u64 vu = used >> 32; u32 slots = 0, hosts = 0; j->framed = (u8)calls; j->saved = 0;
    j->dsaved = (u32)(vu & 0xFF00); if (FAULT(21)) j->dsaved &= ~0x300u; if (j->dsaved) j->framed = 1;
    int ng = __builtin_popcount((u32)used);
    if (!j->framed && ng <= 11 && !(used & G(30) && 0)) {                              /* a leaf without a frame: only registers a callee may use */
        j->ctx = 0; int h = 1;
        for (int g = 0; g < 32; g++) if (used >> g & 1) { while (h == T2 || h == 11) h++; j->home[g] = h++; }
        j->t1 = 11;
    } else {
        j->t1 = 30;
        j->framed = 1; j->ctx = 19; hosts = 1u << 19; int order[32], no = 0;
        for (int g = 0; g < 32; g++) if (used >> g & 1) order[no++] = g;
        for (int a = 1; a < no; a++) for (int b = a; b && cnt[order[b]] > cnt[order[b - 1]]; b--) { int t = order[b]; order[b] = order[b - 1]; order[b - 1] = t; }
        if (used >> SP & 1) j->home[SP] = 20, hosts |= 1u << 20;
        int hp = 21, hc; u32 cf = 0x1FFF;                                              /* x0-x12 */
        for (int a = 0; a < no; a++) { int g = order[a]; if (CALLER >> g & 1 && g < 13) j->home[g] = g, cf &= ~(1u << g); }
        for (int a = 0; a < no; a++) { int g = order[a]; if (g == SP || j->home[g] >= 0) continue;
            if (CALLER >> g & 1) { if (cf) { hc = __builtin_ctz(cf); cf &= cf - 1; j->home[g] = hc; } }
            else if (hp < 29) hosts |= 1u << hp, j->home[g] = hp++;
            if (j->home[g] < 0) j->slot[g] = 8 * slots++, in->stats[3]++;
        }
        if (j->hasex) { slots += slots & 1; j->exslot = 8 * slots; slots += 2; }
        if (keeps) j->flslot = 8 * slots++;
        j->saved = hosts; int pairs = 0; for (int r = 19; r < 29; r += 2) pairs += (hosts >> r & 3) != 0; for (int r = 8; r < 16; r += 2) pairs += (j->dsaved >> r & 3) != 0;
        j->frame = 16 * pairs + (8 * slots + 15 & ~15u); in->stats[4]++;
    }
    /* code */
    if (in->marks) plan_marks(j);
    prologue(j); if (j->framed) mov(j, j->ctx, 0);
    mb(j); if (j->hasex) { stx(j, 31, 31, j->exslot); stx(j, 31, 31, j->exslot + 8); }
    if (in->xfer) flagsin(j); else if (flin && !FAULT(4)) e(j, 0xD51B421F);                                                        /* msr nzcv, xzr */
    j->inreg = j->dirty = j->konst = 0; j->ag[0] = j->ag[1] = -1; j->alast = 0;
    conform(j, j->b[0].H, 0);
    for (u32 b = 0; b < j->nb; b++) {
        Blk *k = &j->b[b]; k->at = j->nc; j->inreg = k->H; j->dirty = FAULT(3) ? 0 : k->Din; j->konst = 0; j->ag[0] = j->ag[1] = -1;
        u32 next = b + 1 < j->nb ? b + 1 : ~0u; Ins *x = 0;
#ifdef OCC_TEST
        if (in->stops) {                                                               /* (T0 and T1 hold nothing here) */
            e(j, 0xB8400000 | (u32)(-16 & 511) << 12 | j->ctx << 5 | T0); e(j, 0x51000400 | T0 << 5 | T0); e(j, 0xB8000000 | (u32)(-16 & 511) << 12 | j->ctx << 5 | T0);
            u32 at = j->nc; e(j, 0); u64 a = j->inreg, d = j->dirty;
            e(j, 0xD53B4200 | T2); sync(j, ~0ull); mov(j, 1, T2); movk(j, 2, k->first); mov(j, 0, j->ctx); ext(j, X_BL, S_STOPPED); j->inreg = a; j->dirty = d;
            j->c[at] = 0x35000000 | (j->nc - at) << 5 | T0;
        }
#endif
        for (u32 q = k->first; q < k->end; q++) { x = &j->i[q];
            if (x->keep) { e(j, 0xD53B4200 | T0); stx(j, T0, 31, j->flslot); }          /* mrs x14, nzcv */
            int over = x->k == K_BL || x->k == K_BLR;
            if (in->xfer && (over || x->k == K_RET || (x->k == K_BR && !tab_at(in, f->start + 4 * q)))) flagsout(j);
            insn(j, x, f->start + 4 * q, next); if (in->marks) marks_after(j, q); if (in->xfer && over) flagsin(j); else if (x->keep && !FAULT(38)) { ldx(j, T0, 31, j->flslot); e(j, 0xD51B4200 | T0); }
            if (j->left) { free(fl); return; } }
        if (ends(x)) continue;
        if (next != ~0u) { if (x->k != K_BCOND && x->k != K_CBZ && x->k != K_TBZ && x->k != K_TRAP) conform(j, wantH(j, next), wantC(j, next)); }
        else if (entry_of(j, f->start + f->size)) tail(j, f->start + f->size);
        else trapcode(j, WHY_END, -1, in->base + f->start + f->size);
    }
    for (u32 s = 0; s < j->nsite; s++) {                                               /* where the unwinder lands: x0 the exception */
        Site *t = &j->site[s]; t->stub = j->nc; mb(j); u32 b = j->blk_of[(t->lp - f->start) / 4];
        if (t->any && !FAULT(23)) e(j, 0x92800001); else subr(j, 1, j->home[SP], MB);
        movk(j, 2, in->base + t->lp + 4 * FAULT(33)); ext(j, X_BL, S_LANDED);
        j->inreg = j->dirty = j->konst = 0; j->ag[0] = j->ag[1] = -1; mb(j); conform(j, j->b[b].H, 0);
        if (fl[3 * b + 2] && !FAULT(39)) { ldx(j, T0, 31, j->flslot); e(j, 0xD51B4200 | T0); } go(j, 0x14000000, 0, b);
    }
#ifdef OCC_TEST
    for (u32 b = 0; in->way && b < j->nb; b++) {                                       /* a way into each block: the context right, the flags from the FPSR's top bits */
        if (in->nway < in->cway) { u32 *y = in->way + 6 * in->nway; y[0] = (u32)(f - in->fn); y[1] = j->b[b].first; y[2] = 4 * j->nc; y[3] = (u32)j->b[b].L; y[4] = (u32)(j->b[b].L >> 32); y[5] = fl[3 * b + 2]; } in->nway++;
        prologue(j); if (j->framed) mov(j, j->ctx, 0);
        mb(j); if (j->hasex) { stx(j, 31, 31, j->exslot); stx(j, 31, 31, j->exslot + 8); }
        j->inreg = j->dirty = j->konst = 0; j->ag[0] = j->ag[1] = -1; conform(j, j->b[b].H, 0);
        e(j, 0xB9400000 | 772 / 4 << 10 | j->ctx << 5 | T0); e(j, 0xD51B4200 | T0); if (!in->xfer || b) { e(j, 0x12006C00 | T0 << 5 | T0); e(j, 0xB9000000 | 772 / 4 << 10 | j->ctx << 5 | T0); }   /* (a plugin's stay there at its start: an import stub hands them on so) */
        go(j, 0x14000000, 0, b);
    }
#endif
    free(fl);
    for (u32 q = 0; q < j->nfix; q++) {
        Fix *x = &j->fix[q]; i64 d = (i64)j->b[x->blk].at - x->at;
        if (x->kind == 0) j->c[x->at] |= (u32)d & 0x3FFFFFF;
        else if (x->kind == 1) { if (d != sx((u64)d, 19)) { if (j->far) abort(); j->far = 1; return; } j->c[x->at] |= ((u32)d & 0x7FFFF) << 5; }
        else if (x->kind == 2) { if (d != sx((u64)d, 14)) { if (j->far) abort(); j->far = 1; return; } j->c[x->at] |= ((u32)d & 0x3FFF) << 5; }
        else j->c[x->at] = (u32)(((i64)j->b[x->blk].at - j->c[x->at]) * 4);
    }
}

#include "occ_macho.h"

uint64_t occ_compile(In *in) {
    J *j = calloc(1, sizeof *j); if (!j) abort(); j->in = in; j->o = obj_new(in); in->nmissing = 0;
    for (u64 q = 0; q < in->nfn; q++) {
        u64 ways = in->nway; j->far = 0; function(j, &in->fn[q]);
        if (j->far) { in->nway = ways; function(j, &in->fn[q]); in->stats[7]++; }
        in->result[q] = j->left; if (j->left) continue;
        in->stats[0] += j->n; in->stats[1] += j->nc; in->stats[2]++; put(j, &in->fn[q]);
    }
    int bad = in->stats[2] ? obj_write(j->o, in->path) : 0; obj_free(j->o);
    free(j->i); free(j->b); free(j->blk_of); free(j->c); free(j->fix); free(j->ext); free(j->site); free(j->tabat); free(j->mk); free(j);
    return bad ? ~0ull : in->stats[2];
}

/* the distinct words of the FP / SIMD space in the functions (the caller asks the lifter whether it knows them): how many */
uint64_t occ_words(const In *in, u32 *out, u64 cap) {
    u32 bits = 16, *set = calloc(1u << bits, 4); u64 n = 0; if (!set) abort();
    for (u64 q = 0; q < in->nfn; q++) for (u32 a = 0; a < in->fn[q].size; a += 4) {
        u32 w; memcpy(&w, in->img + in->fn[q].start + a, 4);
        if ((w >> 25 & 7) != 7 && (w & 0x3C000000) != 0x0C000000) continue;
        for (u32 h = w * 0x9E3779B1u >> (32 - bits);; h = (h + 1) & ((1u << bits) - 1)) {
            if (set[h] == w) break;
            if (set[h]) continue;
            set[h] = w; if (n < cap) out[n] = w; n++;
            if (n * 2 > 1ull << bits) {                                                /* (twice as big) */
                u32 *was = set, size = 1u << bits++; set = calloc(1u << bits, 4); if (!set) abort();
                for (u32 i = 0; i < size; i++) if (was[i]) { u32 k = was[i] * 0x9E3779B1u >> (32 - bits); while (set[k]) k = (k + 1) & ((1u << bits) - 1); set[k] = was[i]; }
                free(was);
            }
            break;
        }
    }
    free(set); return n;
}

/* tools/lift.py's tail_calls: every (function, function it jumps to without a call) of fn's nfn (offset, size) pairs, ent the
   entries in order; how many pairs there are, the first cap of them in out */
static int is_entry(const i64 *ent, u64 n, i64 a) {
    u64 lo = 0, all = n; while (n) { u64 h = n / 2; if (ent[lo + h] < a) lo += h + 1, n -= h + 1; else n = h; }
    return lo < all && ent[lo] == a;
}
static int jumps_to(u32 w, i64 pc, i64 *to) {
    if (w >> 26 == 5) *to = pc + ((i64)((u64)(w & 0x3FFFFFF) << 38) >> 36);
    else if ((w >> 25 & 0x3F) == 0x1A || (w >> 24 == 0x54 && !(w >> 4 & 1))) *to = pc + ((i64)((u64)(w >> 5 & 0x7FFFF) << 45) >> 43);
    else if ((w >> 25 & 0x3F) == 0x1B) *to = pc + ((i64)((u64)(w >> 5 & 0x3FFF) << 50) >> 48);
    else return 0;
    return 1;
}
uint64_t occ_tail_calls(const u8 *img, const i64 *fn, u64 nfn, const i64 *ent, u64 nent, i64 *out, u64 cap) {
    u64 n = 0;
#define ENTRY(a) is_entry(ent, nent, a)
#define PAIR(a, t) do { if (n < cap) out[2 * n] = (a), out[2 * n + 1] = (t); n++; } while (0)
    for (u64 q = 0; q < nfn; q++) {
        i64 a = fn[2 * q], size = fn[2 * q + 1], end = a + size, t; u32 w = 0;
        for (i64 pc = a; pc + 4 <= end; pc += 4) {
            memcpy(&w, img + pc, 4);
            if (jumps_to(w, pc, &t) && !(a <= t && t < end) && ENTRY(t)) PAIR(a, t);
        }
        if (size < 4 || !ENTRY(end)) continue;
        i64 last = a + (size & ~3ll) - 4; int ends;                                       /* (w: the word there) */
        if (w >> 26 == 5 || (w >> 24 == 0x54 && !(w >> 4 & 1) && (w & 15) >= 14)) { jumps_to(w, last, &t); ends = (a <= t && t < end) || ENTRY(t); }
        else ends = (w & 0xFFFFFC1F) == 0xD65F0000 || (w & 0xFFFFFC1F) == 0xD61F0000 || (w >> 24 == 0xD4 && (w & 0xFFE0001F) != 0xD4000001) || !(w >> 16) || w == 0xE7FFDEFE;
        if (!ends) PAIR(a, end);
    }
    return n;
}
