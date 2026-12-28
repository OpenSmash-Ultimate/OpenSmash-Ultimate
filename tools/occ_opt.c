/* occ, the optimising tier: AArch64 functions straight to x86-64 objects: COFF (Windows x64) or ELF (Linux).

tools/occ_opt.py loads this file as a DLL (compiled once by the build's own clang-cl) and hands it a module's image, the
functions to compile, their landing pads and jump tables (found by the lifter, tools/lift.py) and what it needs to know
about the statements it has no machine form for. Every form here is the machine form of the C the lifter writes for the
same instruction: same values, same flags, same memory accesses in the same order, same context (Cpu) at every call,
return, trap and landing pad; see tools/occ.py for the contract and tools/dev/occtest.py for the tests.

What makes the code fast (the C path's own list, tools/regcache.py and clang's):
  - guest registers live in host registers; the context's slot is a register's home, written only when something else
    reads it (a call: the caller-saved ones, x29 and SP; an exit or a call with a landing pad: all) and it is stale;
  - values, not registers, sit in host registers: a guest move costs nothing, constants are kept as constants;
  - liveness over the function's blocks drops what is overwritten before anything reads it, flags above all; a compare
    stays in EFLAGS for the branches and selects behind it;
  - at a loop's head the registers the loop uses are in host registers on every way in;
  - an exception reaches a landing pad through Windows' own scope tables: a call that may land costs nothing more.

Two switches of In say for which system. `sysv`: the calling convention - which registers the arguments are in (A0..A2),
which ones a call keeps (CSO), and whether the caller leaves home space (Windows) or a leaf has the red zone below RSP
(System V). `elf`: the object file - ELF with .eh_frame and a pad table that occ_<tag>_personality (tools/occ.py) reads, or
COFF with .pdata, .xdata and scope tables. Linux has both; sysv in a COFF object is a test's (tools/dev/occsweep.py
--sysv 1: the code Linux gets, run on Windows). With neither, the objects are what they were before there was a choice. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64;
typedef int8_t i8; typedef int32_t i32; typedef int64_t i64;
#ifdef _WIN32
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#define valloc occ_valloc       /* (glibc's stdlib.h has functions of these names) */
#define setstate occ_setstate
#endif

/* ------------------------------------------------------------------ interface (occ_opt.py's ctypes structures) */
typedef struct { u32 start, size; } Fn;
typedef struct { u32 pc, lp, any_sp, pad_; } Pad;            /* sorted by pc: a call whose exception lands at lp */
typedef struct { u32 pc, first, n, pad_; } Tab;              /* sorted by pc: a `br` with its targets; n 0: unresolved */
typedef struct { u32 w, kind, use, def, fuse, fdef, ex, pad_; } Word;   /* sorted by w: kind 0 helper, 1 trap, 2 leave the function */
enum { E_ENTRY = 1, E_HOOKABLE = 2, E_EXACT = 4, E_SETJMP = 8, E_EXACT_CALLER = 16, E_DEFINED = 32 };
typedef struct {
    const u8 *img; u64 img_len, base;
    const Fn *fn; u64 nfn;
    const u8 *entry;                                          /* E_* for each word of the image */
    const Pad *pad; u64 npad;
    const Tab *tab; u64 ntab;
    const u32 *targets;
    const Word *word; u64 nword;
    const char *tag;                                          /* the module's, in its helpers' names */
    const char *path;                                         /* the object to write */
    u8 *result;                                               /* for each function: 0 compiled, 1 left to the C path */
    u64 stats[8];                                             /* instructions, code bytes, helper calls, traps, functions the check left out, the last one's reason and place, write marks */
    u32 *missing; u64 cmissing, nmissing;                     /* called or jumped to, and no function the module defines */
    u64 isa;                                                  /* what the objects may use: 0 SSE2, 1 up to SSE4.2, 2 AVX2 and FMA too */
    u64 count;                                                /* measuring: each function counts its entries, instructions and write marks (.occcnt) */
    u64 xfer;                                                 /* a Skyline plugin: the flags cross calls (below, "plugins") */
    u64 open;                                                 /* a test's (tools/dev/occsweep.py): the functions are g_<address>, every call to an f_<address> of the test's */
    const u32 *enter; u64 nenter;                             /* and its (sorted): instructions the test can start a function at, chosen by the context's `thread` */
    u8 *reach;                                                /* and, a byte a word, the ones it can get to */
    u64 sysv, elf;                                            /* the System V calling convention; an ELF object (above) */
    u64 marks;                                                /* each store marks the 256 bytes of guest memory it is to ("write marks", below) */
} In;

/* ------------------------------------------------------------------ x86-64 */
enum { RAX, RCX, RDX, RBX, RSP, RBP, RSI, RDI, R8, R9, R10, R11, R12, R13, R14, R15 };
enum { O_, NO_, B_, AE_, E_, NE_, BE_, A_, S_, NS_, P_, NP_, L_, GE_, LE_, G_ };
#define SYSV (j->in->sysv != 0)
#define SCRATCH ((1u << RAX) | (1u << RCX) | (1u << RDX) | (1u << R8) | (1u << R9) | (1u << R10) | (1u << R11) | (SYSV ? 1u << RSI | 1u << RDI : 0))
#define A0 (SYSV ? RDI : RCX)                                 /* a call's arguments; the context is every function's first */
#define A1 (SYSV ? RSI : RDX)
#define A2 (SYSV ? RDX : R8)
static const u8 CSO[2][7] = {{RDI, RSI, RBP, R14, R15, R12, R13}, {RBP, R14, R15, R12, R13}};   /* what a call keeps, beside rbx: in the order they are taken */
#define NCS (SYSV ? 5 : 7)

/* guest register numbers: 0-30, 31 SP, 32 the zero register */
enum { SPG = 31, ZR = 32 };
#define FN (1ull << 32)
#define FZ (1ull << 33)
#define FC (1ull << 34)
#define FV (1ull << 35)
#define FLAGS (FN | FZ | FC | FV)
#define GALL 0xFFFFFFFFull
#define CALLER (0x7FFFFull | 1ull << 30)                      /* x0-x18, x30 */
#define CALLMEM (CALLER | 1ull << 29 | 1ull << 31)            /* what a callee may read */
#define PERSIST (0x3FF80000ull | 1ull << 31)                  /* x19-x29, SP: kept by a call */
#define GOFF(g) (8 * (g))                                     /* (Cpu: x[31], sp) */
#define VOFF(v) (256 + 16 * (v))

enum {
    I_NOP, I_CONST, I_ADDI, I_ADDR, I_ADDX, I_LOGI, I_LOGR, I_MOVK, I_BFM, I_EXTR, I_MADD, I_MADDL, I_MULH, I_ADC, I_CCMP,
    I_CSEL, I_REV, I_SHV, I_LD, I_ST, I_LDP, I_STP, I_LDAR, I_STLR,
    I_VLD, I_VST, I_VLDP, I_VSTP, I_VCONST, I_VFROMG, I_VMOV, I_VINS, I_VDUPS, I_GFROMV, I_VINSG,
    I_B, I_BCOND, I_CBZ, I_TBZ, I_BL, I_BLR, I_BR, I_RET, I_SVC, I_TRAP, I_FENCE, I_CLREX, I_HELP, I_ZVA, I_LEAVE,
    I_LXR, I_SXR,
    I_FARITH, I_VARITH, I_FCMP, I_FCSEL, I_FMOVS, I_FABS, I_FNEG, I_SCVTF, I_VLOGIC, I_VEXT, I_VDUP, I_VDUPG, I_VCVT, I_VNOT
};
/* I_FARITH, I_VARITH: sk is the SSE opcode's last byte (or FMA_, FMS_), sz 2 single, 3 double; the lanes of an NaN result
   are made Arm's by occ_<tag>_fp, out of line */
enum { F_SQRT = 0x51, F_ADD = 0x58, F_MUL = 0x59, F_SUB = 0x5C, F_DIV = 0x5E, F_MLA = 1, F_MLS = 2 };

typedef struct {
    u32 w; u8 op, sf, rd, rn, rm, ra, sk, sa, cond, sub, setf, sz, sgn, to64, mode, reg_off;
    u32 hlp;
    i64 imm;
    u64 use, def;
} Ins;

typedef struct {
    i8 h[32];            /* guest register -> host register, or -1 */
    u32 dirty, konst, zx;   /* the context's slot is stale; the value is the constant k[]; bits 32-63 are zero */
    u8 fs;               /* the flags (bits 0-3: N Z C V) whose slots hold them now: only for the check (flags_ok) */
    u8 fl, fctx, spok;   /* (fctx: a plugin's, the context's FPSR holds the flags too)
                            /* where the flags are; the frame's SP copy (for the landing pads' filter) is current */
    i8 xv[6]; u8 xd;     /* xmm0-5 -> guest vector register, or -1; which are not in the context yet */
    u64 k[32];
    /* only for the check (below): what is where by the code written, whatever the fields above say */
    u32 tc, vc, th[16]; i8 tx[6];   /* the guest registers, and the vector ones, whose value the context has; those each host register has; the one in each xmm */
} St;
enum { FL_SLOT, FL_SUB, FL_ADD, FL_CTX };               /* (FL_CTX: in FPSR alone, not read yet) */

typedef struct { u32 first, end; u32 npred; u8 reach, fixed, loop, fctx, whole, pad; i32 loop_end; u64 in, use, def; St *st; i32 at; } Blk;
typedef struct { u32 at, target; } Fix;                       /* a rel32 at `at` to block `target` (or stub: | 1u << 31) */
typedef struct { St *s; u32 target; i32 at; u32 back; i8 x; } Stub;   /* (back, x: a helper's, below: where it returns to, the result's xmm) */
typedef struct { u32 at, sym; u16 type; } Rel;
typedef struct { u32 begin, end, unwind; } PData;
typedef struct { u32 begin, end, lp; u8 any; u32 land; } Scope;   /* (land, ELF: the stub an exception comes to) */
typedef struct { u32 at, first, n; } TabOut;
typedef struct { u32 at; u8 rn; i32 d; } Mark;                /* after the instruction at: the address rn + d is marked */
typedef struct { u32 at, end; } Exit;                        /* a way out: where the frame starts to go, the end of its jump */

typedef struct { i8 b, x, s; i32 d; } Mem;                    /* base, index or -1, scale's log2, displacement */
typedef struct {
    In *in;
    /* the object */
    u8 *t; u32 n, cap;                                        /* .text */
    u8 *r; u32 rn, rcap;                                      /* .rdata */
    u32 dn;                                                   /* .data (RtCache slots, zero) */
    u8 *u; u32 un, ucap;                                      /* .xdata */
    Rel *rel, *urel; u32 nrel, crel, nurel, curel;
    PData *pd; u32 npd, cpd;
    u64 *cnt; u32 ncnt, ccnt;                                 /* .occcnt: guest address, entries, instructions run, write marks set */
    char *names; u32 nnames, cnames; struct { u32 name, value, size; i32 sect; } *sym; u32 nsym, csym;
    u32 *hash, chash;
    u32 plain_unwind[8][3];                                   /* offset + 1 of the handler-less UNWIND_INFOs */
    u32 str_at[8];
    u8 *lp; u32 nlp, clp; u32 cie[2];                         /* (ELF) the pad tables; offset + 1 of the CIEs: without, with a pad table. .eh_frame is u, urel */
    /* the function */
    u32 start, size, nins; Ins *ins; u32 cins; u64 *la;       /* la: live after each instruction */
    Blk *b; u32 nb, cb; u32 *blk_of;                          /* instruction -> the block it leads, + 1 */
    Fix *fix; u32 nfix, cfix; Stub *stub; u32 nstub, cstub; Scope *sc; u32 nsc, csc; TabOut *to; u32 nto, cto; u32 *tl; u32 ntl, ctl;
    i32 fcmp;                                                 /* the fcmp whose comparison the next user of the flags makes, or -1 */
    u32 vlock, stub_unwind; u8 bad;                           /* (bad: the check below failed, the function is left to the C path) */
    u8 framed, creg, nsave, has_ex; u32 cs, avail, frame, slots;   /* cs: the callee-saved host registers in use */
    u32 fb; Exit *ex; u32 nex, cex;                           /* fb: where the frame's own data starts, above the callees' home space */
    St s; u32 hm[16]; u32 lock; u32 i; u64 lb, lnow; u32 cur;
    St **arena; u32 narena, carena, arena_used;
    Mark *mk; u32 nmk, cmk, mk_next; Mem at_;                 /* the write marks; the address of the access just written */
} J;

#define GROW(p, n, c, more) do { if ((n) + (more) > (c)) { (c) = ((n) + (more)) * 2 + 64; (p) = realloc((p), (size_t)(c) * sizeof *(p)); if (!(p)) abort(); } } while (0)

/* The check. The code written is followed as it is written: every host register, xmm and context slot it writes loses or
   gets a guest register's value here, at the encoder, apart from what the compiler believes (St.h, dirty, xv, xd). Where a
   value is then read for a guest register, handed to a callee or at the way out, or carried over a jump, the two must
   agree; else the function goes to the C path. So a register or a slot read before it is written, on any way through the
   function, is found when it is compiled, not when a run happens to go there. */
#define WRONG(why) do { if (!j->bad) j->bad = (why), j->in->stats[5] = (why), j->in->stats[6] = j->in->base + j->start + 4ull * j->i; } while (0)
enum { W_FLAGS = 1, W_HOST, W_SLOT, W_VSLOT, W_XMM, W_CALL, W_OUT, W_JUMP, W_HELP, W_ROOM };
static void loses(J *j, int h) { j->s.th[h & 15] = 0; }
static void wrote_x(J *j, int x) { if (x < 6) j->s.tx[x] = -1; }
static int gpr_op(u32 op) { return op <= 0xFF || op >> 4 == 0x0F4 || (op >= 0x0FAF && op <= 0x0FBF) || op >> 4 == 0x0F9 || op == 0x0F50; }
static void ctx_op(J *j, int pfx, int w, u32 op, int reg, i32 d) {   /* an instruction with a context slot */
    St *s = &j->s;
    if (d < 256) {
        u32 g = 1u << (d >> 3);
        if (op == 0x89 && w) { if (s->th[reg] & g) s->tc |= g; else s->tc &= ~g; }
        else if (op == 0x88 || op == 0x89 || op == 0xC6 || op == 0xC7) s->tc &= ~g;
        else if (!(s->tc & g)) WRONG(W_SLOT);
        if (op == 0x8B && w) s->th[reg] = g;
    } else if (d < 768) {
        int v = (d - 256) >> 4;
        if (op == 0x0F29 && !pfx) { if (reg < 6 && s->tx[reg] == v) s->vc |= 1u << v; else s->vc &= ~(1u << v); }
        else if (op == 0x0F11 || op == 0x0FD6 || op <= 0xFF) s->vc &= ~(1u << v);
        else { if (!(s->vc >> v & 1)) WRONG(W_VSLOT); if (op == 0x0F28 && reg < 6) s->tx[reg] = (i8)v; }
    }
}
static void did_m(J *j, int pfx, int w, u32 op, int reg, int base, int x, i32 d) {
    if (gpr_op(op)) {
        int group = (op >= 0x80 && op <= 0x83) || op == 0xC6 || op == 0xC7 || op == 0xF6 || op == 0xF7 || op == 0x0FBA || op >> 4 == 0x0F9;
        int store = group || op == 0x88 || op == 0x89 || (op < 0x40 && ((op & 7) < 2 || op >> 3 == 7)) || op == 0x0FB0 || op == 0x0FB1;
        if (!store) loses(j, reg);
    } else if (op != 0x0F29 && op != 0x0F11 && op != 0x0FD6) wrote_x(j, reg);
    if (base == j->creg && x < 0 && d >= 0) ctx_op(j, pfx, w, op, reg, d);
}
static void did_r(J *j, int pfx, int w, u32 op, int reg, int rm) {
    St *s = &j->s;
    if (op == 0x8B) {                                         /* (the low half alone: the value still, if the rest of it is zero) */
        s->th[reg] = w ? s->th[rm] : s->th[rm] & s->zx;
    } else if (op == 0x87) { u32 t = s->th[reg]; s->th[reg] = s->th[rm]; s->th[rm] = t; }
    else if (op == 0x0F28) { i8 v = rm < 6 ? s->tx[rm] : -1; if (reg < 6) s->tx[reg] = v; }
    else if (op == 0x0F7E && pfx == 0x66) loses(j, rm);
    else if (op == 0x0F72 || op == 0x0F73) wrote_x(j, rm);
    else if (op == 0x0F2E) {}
    else if (!gpr_op(op)) wrote_x(j, reg);
    else if ((op >= 0x80 && op <= 0x83)) { if (reg != 7) loses(j, rm); }
    else if (op == 0xF6 || op == 0xF7) { if (reg >= 4) loses(j, 0), loses(j, 2); else if (reg >= 2) loses(j, rm); }
    else if (op == 0xC1 || op == 0xD1 || op == 0xD3 || op == 0xC7 || op >> 4 == 0x0F9) loses(j, rm);
    else if (op == 0x85 || op == 0x84 || op == 0x0FBA || op == 0xFF || (op < 0x40 && op >> 3 == 7)) {}
    else loses(j, reg);
}
static void did_ri(J *j, int d, u64 v) {                      /* (a constant: of those the compiler says are that) */
    u32 is = 0;
    for (u32 m = j->s.konst; m; m &= m - 1) { int g = __builtin_ctz(m); if (j->s.k[g] == v) is |= 1u << g; }
    j->s.th[d] = is;
}
/* The state block t starts with, as what is where: all the ways in must bring it, and its code counts on no more. */
static void contract(St *o, u32 live) {
    o->tc = live & ~o->dirty; o->vc = ~0u; memset(o->th, 0, sizeof o->th); memset(o->tx, -1, 6);
    for (u32 m = live; m; m &= m - 1) { int g = __builtin_ctz(m); if (o->h[g] >= 0) o->th[o->h[g]] |= 1u << g; }
}
static void arrive(J *j, u32 t) {
    if (j->b[t].fixed == 2) for (int g = 0; g < 32; g++) if (j->b[t].st->h[g] >= 0) WRONG(W_JUMP);
    const St *o = j->b[t].st; const St *s = &j->s;
    if (s->vc != ~0u) WRONG(W_JUMP);
    for (u32 m = (u32)j->b[t].in; m; m &= m - 1) {
        int g = __builtin_ctz(m);
        if (o->h[g] >= 0 && !(s->th[o->h[g]] >> g & 1)) WRONG(W_JUMP);
        if (!(o->dirty >> g & 1) && !(s->tc >> g & 1)) WRONG(W_JUMP);
    }
}
static void wants(J *j, u32 regs, int why) { if (regs & ~j->s.tc || j->s.vc != ~0u) WRONG(why); }

/* For tools/dev/occcases.c, which counts the ways through this file: what the code below is for, from here on */
#ifndef FOR
#define FOR(j, what, i) ((void)0)
#endif
enum { FOR_FUNCTION, FOR_DECODE, FOR_CODE, FOR_NEXT, FOR_STUB };   /* the function; instruction i's decoding, its code, the way from i into the next block; stub i */

static void die(J *j, const char *what) { (void)j; fprintf(stderr, "occ_opt: %s\n", what); abort(); }

/* ------------------------------------------------------------------ encoder */
/* Room for the next bytes, and for a jump's distance put in later where the code ends now. reserve() makes it, for a whole instruction or
   a function's start at once; if that was not enough the function goes to the C path, and nothing is written past the table's end. */
static int room(J *j) { if (j->n + 16 <= j->cap) return 1; WRONG(W_ROOM); return 0; }
static void b1(J *j, u32 v) { if (room(j)) j->t[j->n++] = (u8)v; }
static void b4(J *j, u32 v) { if (room(j)) { memcpy(j->t + j->n, &v, 4); j->n += 4; } }
static void b8(J *j, u64 v) { if (room(j)) { memcpy(j->t + j->n, &v, 8); j->n += 8; } }
static Mem M(int b, i64 d) { Mem m = {(i8)b, -1, 0, (i32)d}; return m; }

static void opbytes(J *j, u32 op) {                           /* 0x0F.. two-byte and 0x0F38.. three-byte opcodes as written */
    if (op > 0xFFFF) b1(j, op >> 16);
    if (op > 0xFF) b1(j, op >> 8 & 0xFF);
    b1(j, op & 0xFF);
}
/* pfx: 0x66 / 0xF3 / 0xF2 or 0; w: REX.W; byte: reg is a byte register (REX for spl..dil) */
static void rm_m(J *j, int pfx, int w, u32 op, int reg, Mem m, int byte) {
    int rex = (w ? 8 : 0) | (reg >> 3 & 1) << 2 | (m.x >= 0 ? (m.x >> 3 & 1) << 1 : 0) | (m.b >> 3 & 1);
    if (pfx) b1(j, pfx);
    if (rex || (byte && reg >= 4)) b1(j, 0x40 | rex);
    opbytes(j, op);
    int sib = m.x >= 0 || (m.b & 7) == 4;
    int mod = m.d == 0 && (m.b & 7) != 5 ? 0 : m.d >= -128 && m.d <= 127 ? 1 : 2;
    b1(j, mod << 6 | (reg & 7) << 3 | (sib ? 4 : m.b & 7));
    if (sib) b1(j, m.s << 6 | (m.x >= 0 ? m.x & 7 : 4) << 3 | (m.b & 7));
    if (mod == 1) b1(j, m.d & 0xFF);
    else if (mod == 2) b4(j, (u32)m.d);
    did_m(j, pfx, w, op, reg, m.b, m.x, m.d);
}
static void rm_r(J *j, int pfx, int w, u32 op, int reg, int rm, int byte) {
    int rex = (w ? 8 : 0) | (reg >> 3 & 1) << 2 | (rm >> 3 & 1);
    if (pfx) b1(j, pfx);
    if (rex || (byte && (reg >= 4 || rm >= 4))) b1(j, 0x40 | rex);
    opbytes(j, op);
    b1(j, 0xC0 | (reg & 7) << 3 | (rm & 7));
    did_r(j, pfx, w, op, reg, rm);
}
static void mov_rr(J *j, int d, int s, int w) { rm_r(j, 0, w, 0x8B, d, s, 0); }
static int fits32(i64 v) { return v == (i32)v; }
/* never touches the flags */
static void mov_ri(J *j, int d, u64 v) {
    if (v <= 0xFFFFFFFFu) { if (d >> 3) b1(j, 0x41); b1(j, 0xB8 | (d & 7)); b4(j, (u32)v); }
    else if (fits32((i64)v)) { rm_r(j, 0, 1, 0xC7, 0, d, 0); b4(j, (u32)v); }
    else { b1(j, 0x48 | (d >> 3 & 1)); b1(j, 0xB8 | (d & 7)); b8(j, v); }
    did_ri(j, d, v);
}
/* sz: log2 of the bytes. A load zero-extends to 64 bits; signed: to 32 (zero above) or 64 */
static void load(J *j, int d, Mem m, int sz, int sgn, int to64) {
    if (!sgn || sz == 3) {
        if (sz == 3) rm_m(j, 0, 1, 0x8B, d, m, 0);
        else if (sz == 2) rm_m(j, 0, 0, 0x8B, d, m, 0);
        else rm_m(j, 0, 0, sz ? 0x0FB7 : 0x0FB6, d, m, 0);
    } else if (sz == 2) rm_m(j, 0, 1, 0x63, d, m, 0);
    else rm_m(j, 0, to64, sz ? 0x0FBF : 0x0FBE, d, m, 0);
}
static void store(J *j, Mem m, int s, int sz) {
    if (sz == 0) rm_m(j, 0, 0, 0x88, s, m, 1);
    else rm_m(j, sz == 1 ? 0x66 : 0, sz == 3, 0x89, s, m, 0);
}
static void store_imm(J *j, Mem m, i64 v, int sz) {           /* (sz 3: v fits a signed 32-bit immediate) */
    if (sz == 0) { rm_m(j, 0, 0, 0xC6, 0, m, 0); b1(j, v & 0xFF); }
    else { rm_m(j, sz == 1 ? 0x66 : 0, sz == 3, 0xC7, 0, m, 0); if (sz == 1) { b1(j, v & 0xFF); b1(j, v >> 8 & 0xFF); } else b4(j, (u32)v); }
    if (sz == 3 && m.b == j->creg && m.x < 0 && m.d >= 0 && m.d < 256) { int g = m.d >> 3; if (j->s.konst >> g & 1 && j->s.k[g] == (u64)v) j->s.tc |= 1u << g; }
}
static void lea(J *j, int d, Mem m, int w) {
    if (m.x < 0 && m.d == 0) { if (d != m.b || !w) mov_rr(j, d, m.b, w); return; }
    rm_m(j, 0, w, 0x8D, d, m, 0);
}
enum { ADD = 0, OR = 1, ADC = 2, SBB = 3, AND = 4, SUB = 5, XOR = 6, CMP = 7 };
static void alu_rr(J *j, int op, int d, int s, int w) { rm_r(j, 0, w, op << 3 | 3, d, s, 0); }
static void alu_ri(J *j, int op, int d, i32 v, int w) {
    if (v >= -128 && v <= 127) { rm_r(j, 0, w, 0x83, op, d, 0); b1(j, v & 0xFF); }
    else { rm_r(j, 0, w, 0x81, op, d, 0); b4(j, (u32)v); }
}
static void alu_mi8(J *j, int op, Mem m, int v) { rm_m(j, 0, 0, 0x80, op, m, 0); b1(j, v & 0xFF); }   /* byte [m] op imm8 */
static void test_rr(J *j, int a, int b, int w) { rm_r(j, 0, w, 0x85, b, a, 0); }
enum { ROL = 0, ROR = 1, SHL = 4, SHR = 5, SAR = 7 };
static void sh_ri(J *j, int op, int d, int n, int w) {
    if (!n) return;
    if (n == 1) rm_r(j, 0, w, 0xD1, op, d, 0);
    else { rm_r(j, 0, w, 0xC1, op, d, 0); b1(j, n); }
}
static void unary(J *j, int ext, int d, int w) { rm_r(j, 0, w, 0xF7, ext, d, 0); }   /* 2 not, 3 neg, 4 mul, 5 imul */
static void setcc_r(J *j, int cc, int d) { rm_r(j, 0, 0, 0x0F90 | cc, 0, d, 1); }
static void setcc_m(J *j, int cc, Mem m) { rm_m(j, 0, 0, 0x0F90 | cc, 0, m, 0); }
static void sym_ref(J *j, u32 sym, u16 type) { GROW(j->rel, j->nrel, j->crel, 1); j->rel[j->nrel].at = j->n; j->rel[j->nrel].sym = sym; j->rel[j->nrel++].type = type; b4(j, 0); }

/* ------------------------------------------------------------------ symbols */
static u32 symbol(J *j, const char *name) {
    u32 h = 2166136261u;
    for (const char *p = name; *p; p++) h = (h ^ (u8)*p) * 16777619u;
    if ((j->nsym + 1) * 2 > j->chash) {
        u32 c = j->chash ? j->chash * 2 : 4096, *n = calloc(c, 4);
        for (u32 k = 0; k < j->nsym; k++) {
            u32 g = 2166136261u;
            for (const char *p = j->names + j->sym[k].name; *p; p++) g = (g ^ (u8)*p) * 16777619u;
            while (n[g & (c - 1)]) g++;
            n[g & (c - 1)] = k + 1;
        }
        free(j->hash); j->hash = n; j->chash = c;
    }
    for (;; h++) {
        u32 *e = &j->hash[h & (j->chash - 1)];
        if (!*e) {
            u32 len = (u32)strlen(name) + 1;
            GROW(j->sym, j->nsym, j->csym, 1); GROW(j->names, j->nnames, j->cnames, len);
            memcpy(j->names + j->nnames, name, len);
            j->sym[j->nsym].name = j->nnames; j->sym[j->nsym].value = j->sym[j->nsym].size = 0; j->sym[j->nsym].sect = 0;
            j->nnames += len;
            return (*e = ++j->nsym) - 1;
        }
        if (!strcmp(j->names + j->sym[*e - 1].name, name)) return *e - 1;
    }
}
static u32 fsym(J *j, const char *pre, u64 v) { char s[64]; snprintf(s, sizeof s, "%s%llx", pre, (unsigned long long)v); return symbol(j, s); }
static void call_sym(J *j, u32 sym) { b1(j, 0xE8); sym_ref(j, sym, 4); }
static void jmp_sym(J *j, u32 sym) { b1(j, 0xE9); sym_ref(j, sym, 4); }
static void rip_sym(J *j, u32 op, int reg, u32 sym, u32 add) {   /* op reg, [rip + sym + add] (64-bit) */
    b1(j, 0x48 | (reg >> 3 & 1) << 2); opbytes(j, op); b1(j, 5 | (reg & 7) << 3); loses(j, reg);
    sym_ref(j, sym, 4); memcpy(j->t + j->n - 4, &add, 4);
}

/* ------------------------------------------------------------------ decoding */
static i64 sxt(u64 v, int bits) { return (i64)(v << (64 - bits)) >> (64 - bits); }
static u64 bit(int g) { return g == ZR ? 0 : 1ull << g; }
static int bitmask(int n, int imms, int immr, int size, u64 *out) {
    u32 v = (u32)n << 6 | (~imms & 0x3F); int len = -1;
    for (int k = 6; k >= 0; k--) if (v >> k & 1) { len = k; break; }
    if (len < 1) return 0;
    int levels = (1 << len) - 1, s = imms & levels, r = immr & levels, e = 1 << len;
    if (s == levels) return 0;
    u64 ones = s == 63 ? ~0ull : (1ull << (s + 1)) - 1, em = e == 64 ? ~0ull : (1ull << e) - 1;
    u64 el = r ? ((ones >> r) | (ones << (e - r))) & em : ones, m = 0;
    for (int k = 0; k < size; k += e) m |= el << k;
    *out = m;
    return 1;
}
static u64 cond_use(int c) {
    switch (c >> 1) { case 0: return FZ; case 1: return FC; case 2: return FN; case 3: return FV; case 4: return FC | FZ;
                      case 5: return FN | FV; case 6: return FZ | FN | FV; default: return 0; }
}
static const Word *word_info(const In *in, u32 w) {
    u64 lo = 0, hi = in->nword;
    while (lo < hi) { u64 m = (lo + hi) / 2; if (in->word[m].w < w) lo = m + 1; else hi = m; }
    return lo < in->nword && in->word[lo].w == w ? &in->word[lo] : 0;
}

/* The instruction as this file compiles it; I_HELP for the ones it does not. The encodings the lifter rejects (its
   Unsupported) are among those: occ_opt.py asks the lifter about each such word and says in `word` what it is. */
static void decode(const In *in, u32 pc, u32 w, Ins *n) {
    memset(n, 0, sizeof *n);
    n->w = w; n->op = I_HELP;
    int sf = w >> 31, rd = w & 31, rn = w >> 5 & 31, rm = w >> 16 & 31, op0 = w >> 25 & 15, size = sf ? 64 : 32;
    int zd = rd == 31 ? ZR : rd, zn = rn == 31 ? ZR : rn, zm = rm == 31 ? ZR : rm;   /* (31 as the zero register) */
    n->sf = (u8)sf;
    if (w == 0xD503201F) { n->op = I_NOP; return; }
    if (op0 == 8 || op0 == 9) {
        int op = w >> 23 & 7;
        if (op <= 1) {
            i64 imm = sxt((w >> 5 & 0x7FFFF) << 2 | (w >> 29 & 3), 21);
            n->op = I_CONST; n->rd = (u8)zd; n->imm = (i64)(in->base + (sf ? (pc & ~0xFFFu) + (u64)(imm << 12) : pc + (u64)imm));
        } else if (op == 2) {
            n->op = I_ADDI; n->sub = w >> 30 & 1; n->setf = w >> 29 & 1; n->rn = (u8)rn; n->rd = (u8)(n->setf ? zd : rd);
            n->imm = (i64)(w >> 10 & 0xFFF) << (w >> 22 & 1 ? 12 : 0);
        } else if (op == 4) {
            u64 m;
            if ((w >> 22 & 1 && !sf) || !bitmask(w >> 22 & 1, w >> 10 & 63, w >> 16 & 63, size, &m)) return;
            if (!sf) m &= 0xFFFFFFFFu;
            n->op = I_LOGI; n->sk = w >> 29 & 3; n->setf = n->sk == 3; n->rn = (u8)zn; n->rd = (u8)(n->setf ? zd : rd); n->imm = (i64)m;
        } else if (op == 5) {
            int opc = w >> 29 & 3, sh = (w >> 21 & 3) * 16; u64 v = (u64)(w >> 5 & 0xFFFF) << sh;
            if (sh >= size || opc == 1) return;
            n->rd = (u8)zd;
            if (opc == 3) { n->op = I_MOVK; n->imm = w >> 5 & 0xFFFF; n->sa = (u8)sh; n->use = bit(zd); }
            else { n->op = I_CONST; if (opc == 0) v = ~v; if (!sf) v &= 0xFFFFFFFFu; n->imm = (i64)v; }
        } else if (op == 6) {
            int opc = w >> 29 & 3, r = w >> 16 & 63, s = w >> 10 & 63;
            if ((int)(w >> 22 & 1) != sf || opc == 3 || (!sf && (r > 31 || s > 31))) return;
            n->op = I_BFM; n->sk = (u8)opc; n->sa = (u8)r; n->ra = (u8)s; n->rn = (u8)zn; n->rd = (u8)zd;
            n->use = bit(zn) | (opc == 1 ? bit(zd) : 0);
        } else if (op == 7) {
            if (w >> 29 & 3 || w >> 21 & 1 || (int)(w >> 22 & 1) != sf || (int)(w >> 10 & 63) >= size) return;
            n->op = I_EXTR; n->sa = w >> 10 & 63; n->rn = (u8)zn; n->rm = (u8)zm; n->rd = (u8)zd; n->use = bit(zm) | (n->sa ? bit(zn) : 0);
        } else return;
        n->def = bit(n->rd);
        if (n->op == I_ADDI || n->op == I_LOGI) n->use = bit(n->rn);
        if (n->setf) n->def |= FLAGS;
        return;
    }
    if ((op0 & 7) == 5) {
        n->rn = (u8)zn; n->rm = (u8)zm; n->rd = (u8)zd; n->use = bit(zn) | bit(zm); n->def = bit(zd);
        if (!(w >> 28 & 1)) {
            int kind = w >> 22 & 3, amt = w >> 10 & 63;
            if (!(w >> 24 & 1)) {
                if (amt >= size) goto help;
                n->op = I_LOGR; n->ra = w >> 21 & 1; n->mode = w >> 29 & 3; n->setf = n->mode == 3; n->sk = (u8)kind; n->sa = (u8)amt;
            } else {
                n->sub = w >> 30 & 1; n->setf = w >> 29 & 1;
                if (!(w >> 21 & 1)) {
                    if (kind == 3 || amt >= size) goto help;
                    n->op = I_ADDR; n->sk = (u8)kind; n->sa = (u8)amt;
                } else {
                    if (kind) goto help;
                    n->op = I_ADDX; n->sk = w >> 13 & 7; n->sa = w >> 10 & 7;
                    n->rn = (u8)rn; n->rd = (u8)(n->setf ? zd : rd); n->use = bit(rn) | bit(zm); n->def = bit(n->rd);
                }
            }
            if (n->setf) n->def |= FLAGS;
            return;
        }
        if (w >> 24 & 1) {
            int op31 = w >> 21 & 7, o0 = w >> 15 & 1, ra = w >> 10 & 31;
            if (w >> 29 & 3) goto help;
            n->ra = (u8)(ra == 31 ? ZR : ra); n->sub = (u8)o0; n->use |= bit(n->ra);
            if (op31 == 0) n->op = I_MADD;
            else if (!sf) goto help;
            else if (op31 == 1 || op31 == 5) { n->op = I_MADDL; n->sgn = op31 == 1; }
            else if ((op31 == 2 || op31 == 6) && !o0) { n->op = I_MULH; n->sgn = op31 == 2; n->use = bit(zn) | bit(zm); }
            else goto help;
            return;
        }
        int op2 = w >> 21 & 15, setf = w >> 29 & 1;
        if (op2 == 0 && !(w >> 10 & 63)) {
            n->op = I_ADC; n->sub = w >> 30 & 1; n->setf = (u8)setf; n->use |= FC; if (setf) n->def |= FLAGS;
            return;
        }
        if (op2 == 2 && setf && !(w >> 10 & 1) && !(w >> 4 & 1)) {
            n->op = I_CCMP; n->sub = w >> 30 & 1; n->cond = w >> 12 & 15; n->sk = w & 15; n->mode = w >> 11 & 1; n->imm = rm;
            n->rd = ZR; n->def = FLAGS; n->use = bit(zn) | (n->mode ? 0 : bit(zm)) | cond_use(n->cond);
            return;
        }
        if (op2 == 4 && !setf && !(w >> 11 & 1)) {
            n->op = I_CSEL; n->cond = w >> 12 & 15; n->sk = (u8)((w >> 30 & 1) * 2 + (w >> 10 & 1)); n->use |= cond_use(n->cond);
            return;
        }
        if (op2 == 6 && !setf) {
            int opc = w >> 10 & 63;
            if (w >> 30 & 1) {
                if (!rm && ((opc == 3 && sf) || (opc == 2 && !sf))) { n->op = I_REV; n->use = bit(zn); return; }
            } else if (opc >= 8 && opc <= 11) { n->op = I_SHV; n->sk = (u8)(opc - 8); return; }
        }
        goto help;
    }
    if ((op0 & 5) == 4) {
        int group = w >> 27 & 7, vec = w >> 26 & 1, sz = w >> 30, rt = rd, zt = zd;
        n->rn = (u8)rn; n->rd = (u8)(vec ? rt : zt); n->to64 = 1; n->rm = ZR;
        if (group == 1) {
            if (vec || w >> 24 & 3) goto help;
            int o2 = w >> 23 & 1, ld = w >> 22 & 1;
            if (!o2 && !(w >> 21 & 1) && rn != 31 && (w >> 10 & 31) == 31) {   /* ldxr / ldaxr, stxr / stlxr */
                if (ld && rm != 31) goto help;
                n->op = ld ? I_LXR : I_SXR; n->sz = (u8)sz; n->use = bit(rn) | (ld ? 0 : bit(zt)); n->rm = (u8)zm;
                n->def = ld ? bit(zt) : bit(zm);
                return;
            }
            if (!o2 || w >> 21 & 1) goto help;
            if (!(w >> 15 & 1) || (rt == 31 && ld)) goto help;   /* (ldlar / stllr: the lifter says) */
            n->op = ld ? I_LDAR : I_STLR; n->sz = (u8)sz; n->use = bit(rn) | (ld ? 0 : bit(zt)); n->def = ld ? bit(zt) : 0;
            return;
        }
        if (group == 3 && !(w >> 24 & 3)) {
            i64 at = (i64)pc + (sxt(w >> 5 & 0x7FFFF, 19) << 2);
            if (vec) {
                if (sz > 2) goto help;
                n->op = I_VLD; n->sz = (u8)(2 + sz); n->rn = ZR; n->mode = 9; n->imm = (i64)in->base + at;
                return;
            }
            if (sz == 3) { n->op = I_NOP; return; }
            if (at < 0 || (u64)at + (sz == 1 ? 8 : 4) > in->img_len) goto help;
            u64 v = 0; memcpy(&v, in->img + at, sz == 1 ? 8 : 4);
            if (sz == 2) v = (u64)(i64)(i32)v;
            n->op = I_CONST; n->imm = (i64)v; n->def = bit(zt);
            return;
        }
        if (group == 5) {
            int mode = w >> 23 & 3, ld = w >> 22 & 1, rt2 = w >> 10 & 31;
            if (vec) { if (sz > 2) goto help; n->sz = (u8)(2 + sz); }
            else { if (sz == 3 || (sz == 1 && !ld)) goto help; n->sz = sz == 2 ? 3 : 2; n->sgn = sz == 1; }
            n->op = (u8)(vec ? (ld ? I_VLDP : I_VSTP) : (ld ? I_LDP : I_STP));
            n->ra = (u8)(vec ? rt2 : rt2 == 31 ? ZR : rt2);
            n->imm = sxt(w >> 15 & 0x7F, 7) << n->sz; n->mode = (u8)(mode == 1 ? 1 : mode == 3 ? 3 : 0);
            n->use = bit(rn); if (!vec) { if (ld) n->def = bit(n->rd) | bit(n->ra); else n->use |= bit(n->rd) | bit(n->ra); }
            if (n->mode) n->def |= bit(rn);
            return;
        }
        if (group != 7) goto help;
        int opc = w >> 22 & 3, ld;
        if (vec) { if (opc >= 2 && sz) goto help; n->sz = (u8)(opc >= 2 ? 4 : sz); ld = opc & 1; }
        else {
            ld = opc != 0; n->sz = (u8)sz; n->sgn = opc >= 2; n->to64 = opc != 3;
            if ((opc == 2 && sz == 3) || (opc == 3 && sz >= 2)) goto help;
        }
        n->op = (u8)(vec ? (ld ? I_VLD : I_VST) : (ld ? I_LD : I_ST));
        n->use = bit(rn); if (!vec) { if (ld) n->def = bit(zt); else n->use |= bit(zt); }
        if (w >> 24 & 1) { n->imm = (i64)(w >> 10 & 0xFFF) << n->sz; return; }
        int mode = w >> 10 & 3;
        if (!(w >> 21 & 1)) {
            n->imm = sxt(w >> 12 & 0x1FF, 9);
            if (mode == 2) goto help;                          /* (unprivileged: the lifter says) */
            n->mode = (u8)mode; if (mode) n->def |= bit(rn);
            return;
        }
        if (mode != 2 || !(w >> 14 & 1)) goto help;
        n->reg_off = 1; n->rm = (u8)zm; n->sk = w >> 13 & 7; n->sa = (u8)(w >> 12 & 1 ? n->sz : 0); n->use |= bit(zm);
        return;
    }
    if (op0 == 10 || op0 == 11) {
        n->use = n->def = 0;
        if ((w >> 26 & 0x1F) == 5) { n->op = w >> 31 ? I_BL : I_B; n->imm = (i64)pc + (sxt(w & 0x3FFFFFF, 26) << 2); }
        else if ((w >> 25 & 0x3F) == 0x1A) { n->op = I_CBZ; n->rn = (u8)zd; n->sub = w >> 24 & 1; n->imm = (i64)pc + (sxt(w >> 5 & 0x7FFFF, 19) << 2); n->use = bit(zd); }
        else if ((w >> 25 & 0x3F) == 0x1B) { n->op = I_TBZ; n->rn = (u8)zd; n->sub = w >> 24 & 1; n->sa = (u8)(w >> 31 << 5 | (w >> 19 & 31)); n->imm = (i64)pc + (sxt(w >> 5 & 0x3FFF, 14) << 2); n->use = bit(zd); }
        else if (w >> 24 == 0x54 && !(w >> 4 & 1)) { n->op = I_BCOND; n->cond = w & 15; n->imm = (i64)pc + (sxt(w >> 5 & 0x7FFFF, 19) << 2); n->use = cond_use(n->cond); if (n->cond >= 14) n->op = I_B; }
        else if ((w & 0xFFE0001F) == 0xD4000001) { n->op = I_SVC; n->imm = w >> 5 & 0xFFFF; }
        else if (w >> 24 == 0xD4) { n->op = I_TRAP; n->sk = 1; }
        else if ((w & 0xFFFFF01F) == 0xD503201F) n->op = I_NOP;
        else if ((w & 0xFFFFF01F) == 0xD503301F) n->op = (w >> 5 & 7) == 2 ? I_CLREX : I_FENCE;
        else if ((w & 0xFFFFFC1F) == 0xD63F0000) { n->op = I_BLR; n->rn = (u8)zn; n->use = bit(zn); }
        else if ((w & 0xFFFFFC1F) == 0xD65F0000) n->op = I_RET;
        else if ((w & 0xFFFFFC1F) == 0xD61F0000) { n->op = I_BR; n->rn = (u8)zn; n->use = bit(zn); }
        else if (w >> 20 == 0xD53 || w >> 20 == 0xD51) goto help;
        else if (w >> 19 == 0x1AA1) { if ((w >> 5 & 0x3FFF) == 0x1BA1) goto help; n->op = I_NOP; }
        else { n->op = I_TRAP; n->sk = 0; }
        return;
    }
    if ((op0 & 7) == 7) {
        n->rn = (u8)rn; n->rd = (u8)rd;
        if ((w & 0xFFE01FE0) == 0x1E201000 || (w & 0xFFE01FE0) == 0x1E601000) {   /* fmov Sd / Dd, #imm (lift.fp_imm8) */
            u32 i8_ = w >> 13 & 0xFF; int b6 = i8_ >> 6 & 1;
            u64 e = (u64)(b6 ^ 1) << 10 | (u64)(b6 ? 0xFF : 0) << 2 | (i8_ >> 4 & 3);
            u64 d = (u64)(i8_ >> 7) << 63 | e << 52 | (u64)(i8_ & 15) << 48; double v; memcpy(&v, &d, 8);
            n->op = I_VCONST;
            if (w >> 22 & 1) n->imm = (i64)d; else { float f = (float)v; u32 b; memcpy(&b, &f, 4); n->imm = b; }
            return;
        }
        if ((w & 0xFFFFFC00) == 0x1E270000 || (w & 0xFFFFFC00) == 0x9E670000) { n->op = I_VFROMG; n->rn = (u8)zn; n->sz = sf ? 3 : 2; n->use = bit(zn); return; }
        if ((w & 0xFFFFFC00) == 0x1E260000 || (w & 0xFFFFFC00) == 0x9E660000) { n->op = I_GFROMV; n->rd = (u8)zd; n->sz = sf ? 3 : 2; n->def = bit(zd); return; }
        if ((w & 0xFFE0FC00) == 0x4EA01C00 && rm == rn) { n->op = I_VMOV; return; }   /* orr Vd.16b, Vn.16b, Vn.16b */
        if ((w & 0xFFFFFFE0) == 0x6F00E400 || (w & 0xFFFFFFE0) == 0x2F00E400) { n->op = I_VCONST; n->imm = 0; return; }   /* movi #0 */
        if ((w & 0xFFE08400) == 0x6E000400) {                  /* mov Vd.T[i], Vn.T[j] */
            int i5 = w >> 16 & 31, i4 = w >> 11 & 15, k;
            if (!i5) goto help;
            for (k = 0; !(i5 >> k & 1); k++) {}
            if ((k != 2 && k != 3) || (k == 2 && !in->isa)) goto help;
            n->op = I_VINS; n->sz = (u8)k; n->sa = (u8)(i5 >> (k + 1)); n->ra = (u8)(i4 >> k);
            return;
        }
        if ((w & 0xFFE0FC00) == 0x5E000400) {                  /* mov Sd / Dd, Vn.T[i] */
            int i5 = w >> 16 & 31, k;
            if (!i5) goto help;
            for (k = 0; !(i5 >> k & 1); k++) {}
            if ((k != 2 && k != 3) || (k == 2 && !in->isa)) goto help;
            n->op = I_VDUPS; n->sz = (u8)k; n->ra = (u8)(i5 >> (k + 1));
            return;
        }
        n->rm = (u8)rm; n->sz = w >> 22 & 1 ? 3 : 2;
        if ((w & 0xFFA00000) == 0x1E200000) {                  /* scalar, single or double */
            int dbl = w >> 22 & 1; (void)dbl;
            switch (w >> 10 & 3) {
            case 2: {
                static const u8 op[4] = {F_MUL, F_DIV, F_ADD, F_SUB};
                if ((w >> 12 & 15) > 3) goto help;
                n->op = I_FARITH; n->sk = op[w >> 12 & 15]; return;
            }
            case 3: n->op = I_FCSEL; n->cond = w >> 12 & 15; n->use = cond_use(n->cond); return;
            case 0:
                if ((w >> 10 & 63) == 8 && !(w & 7)) { n->op = I_FCMP; n->mode = w >> 3 & 1; n->rd = 0; n->def = FLAGS; return; }
                if ((w >> 10 & 31) == 16) switch (w >> 15 & 63) {
                case 0: n->op = I_FMOVS; return;
                case 1: n->op = I_FABS; return;
                case 2: n->op = I_FNEG; return;
                case 3: n->op = I_FARITH; n->sk = F_SQRT; n->rm = n->rn; return;
                }
                if ((w & 0xFFBEFC00) == 0x1E220000) { n->op = I_SCVTF; n->sf = 0; n->sgn = !(w >> 16 & 1); n->rn = (u8)zn; n->use = bit(zn); return; }
            }
            goto help;
        }
        if ((w & 0xFFBFFC00) == 0x9E220000) { n->op = I_SCVTF; n->sf = 1; n->sgn = 1; n->rn = (u8)zn; n->use = bit(zn); return; }
        int q = w >> 30 & 1; n->mode = (u8)q; n->sa = 255;
        if ((w & 0x9F20FC00) == 0x0E20D400 || (w & 0x9F20FC00) == 0x0E20FC00 || (w & 0x9F20FC00) == 0x0E20DC00 || (w & 0x9F20FC00) == 0x0E20CC00) {
            int u = w >> 29 & 1, s1 = w >> 23 & 1, o = w >> 10 & 63;
            if (w >> 22 & 1 && !q) goto help;
            if (o == 0x35 && !u) n->sk = s1 ? F_SUB : F_ADD;
            else if (o == 0x37 && u && !s1) n->sk = F_MUL;
            else if (o == 0x3F && u && !s1 && q) n->sk = F_DIV;
            else if (o == 0x33 && !u && in->isa == 2) n->sk = s1 ? F_MLS : F_MLA;
            else goto help;
            n->op = I_VARITH; return;
        }
        if ((w & 0xBF80F400) == 0x0F809000 || ((w & 0xBF80B400) == 0x0F801000 && in->isa == 2)) {   /* by element */
            if (w >> 22 & 1) goto help;
            n->sk = (w >> 12 & 15) == 9 ? F_MUL : w >> 14 & 1 ? F_MLS : F_MLA;
            n->sa = (u8)((w >> 11 & 1) << 1 | (w >> 21 & 1)); n->op = I_VARITH; return;
        }
        if ((w & 0x9F20FC00) == 0x0E201C00) { n->op = I_VLOGIC; n->sk = (u8)((w >> 29 & 1) << 2 | (w >> 22 & 3)); return; }
        if ((w & 0xBFE08400) == 0x2E000000 && (q ? in->isa > 0 : !(w >> 14 & 1))) { n->op = I_VEXT; n->sa = w >> 11 & 15; return; }
        if ((w & 0xBFE0FC00) == 0x0E000400 || (w & 0xBFE0FC00) == 0x0E000C00) {
            int k = rm & 4 ? 2 : 3;
            if ((rm & 7) != 4 && (rm & 15) != 8) goto help;
            if (k == 3 && !q) goto help;
            n->sz = (u8)k; n->sa = (u8)(rm >> (k + 1)); n->op = w >> 11 & 1 ? I_VDUPG : I_VDUP;
            if (n->op == I_VDUPG) { n->rn = (u8)zn; n->use = bit(zn); }
            return;
        }
        if ((w & 0xFFFFFC00) == 0x4E21D800) { n->op = I_VCVT; return; }
        if ((w & 0xFFFFFC00) == 0x6E205800) { n->op = I_VNOT; n->sk = 0; return; }
        if ((w & 0xFFFFFC00) == 0x6EA0F800) { n->op = I_VNOT; n->sk = 1; return; }
        if ((w & 0xFFFFFC00) == 0x4EA0F800) { n->op = I_VNOT; n->sk = 2; return; }
        n->rm = 0;
        goto help;
    }
    if (w >> 16 == 0 || w == 0xE7FFDEFE) { n->op = I_TRAP; n->sk = 2; return; }
    n->op = I_TRAP; n->sk = 0;
    return;
help:
    n->op = I_HELP; n->use = n->def = 0; n->setf = 0;
}

/* ------------------------------------------------------------------ registers */
static Mem G(J *j, int g) { return M(j->creg, GOFF(g)); }
static Mem slot(J *j, int k) { return M(RSP, j->slots + 4 * k); }   /* nf zf cf vf */
static void pend(J *j, u64 need) {                            /* the flags in EFLAGS that are needed, to their slots; EFLAGS stay */
    if (j->s.fl == FL_SLOT || j->s.fl == FL_CTX) return;
    if (need & FN) setcc_m(j, S_, slot(j, 0));
    if (need & FZ) setcc_m(j, E_, slot(j, 1));
    if (need & FC) setcc_m(j, j->s.fl == FL_SUB ? AE_ : B_, slot(j, 2));
    if (need & FV) setcc_m(j, O_, slot(j, 3));
    j->s.fs |= (u8)(need >> 32 & 15);
}
/* The check: flags about to be read from their slots, here or in the block jumped to, are there. (A jump that forgot
   them would only show in a run that takes it and then goes another way for it: no test of runs is sure to.) */
static void flags_ok(J *j, u64 need) {
    if (j->s.fl == FL_SLOT && j->fcmp < 0 && (need >> 32 & 15) & ~(u32)j->s.fs) WRONG(W_FLAGS);
}
/* plugins (tools/lift.py FLAGS_IN, FLAGS_OUT): a function gets the flags in bits 28-31 of the context's FPSR and leaves
   them there at every call, tail call and return, and nothing is kept in host registers over a call. Most functions
   never read what they get: which blocks start with FPSR current is known before (analyse: Blk.fctx), the flags are
   loaded where something reads them, and written back only if an instruction has set them since. */
#define FPSR 772
#define THREAD 792                                            /* (Cpu.thread) */
static void flags_load(J *j, u64 need) {                      /* FPSR's flags that are needed, to their slots (EFLAGS not kept) */
    if (j->s.fl != FL_CTX) return;
    for (int k = 0; k < 4; k++) if (need >> (32 + k) & 1) { rm_m(j, 0, 0, 0x0FBA, 4, M(j->creg, FPSR), 0); b1(j, 31 - k); setcc_m(j, B_, slot(j, k)); }
    j->s.fl = FL_SLOT; j->s.fs |= (u8)(need >> 32 & 15);
}
static void flags_out(J *j) {                                 /* the flags to FPSR: rax is free */
    if (!j->in->xfer || j->s.fctx) return;
    pend(j, FLAGS); j->s.fl = FL_SLOT;
    rm_m(j, 0, 0, 0x0FB6, RAX, slot(j, 0), 0);
    for (int k = 1; k < 4; k++) { alu_rr(j, ADD, RAX, RAX, 0); rm_m(j, 0, 0, 0x0A, RAX, slot(j, k), 1); }
    sh_ri(j, SHL, RAX, 28, 0);
    rm_m(j, 0, 0, 0x81, AND, M(j->creg, FPSR), 0); b4(j, 0x0FFFFFFF);
    rm_m(j, 0, 0, 0x09, RAX, M(j->creg, FPSR), 0);
}
#define EFLAGS_FREE(j) ((j)->s.fl == FL_SLOT || (j)->s.fl == FL_CTX)
static void clob(J *j) { if (!EFLAGS_FREE(j)) { pend(j, j->lb & FLAGS); j->s.fl = FL_SLOT; } }   /* before anything that changes EFLAGS */

static void unmap(J *j, int g) { int h = j->s.h[g]; if (h >= 0) { j->hm[h] &= ~(1u << g); j->s.h[g] = -1; } }
static int alloc(J *j, int cs);
static void put(J *j, int g) {                                /* the register to its slot */
    St *s = &j->s; int h = s->h[g];
    if (!(s->dirty >> g & 1)) return;
    s->dirty &= ~(1u << g);
    if (h >= 0) { store(j, G(j, g), h, 3); return; }
    if (!(s->konst >> g & 1)) die(j, "a stale register with no value");
    if (fits32((i64)s->k[g])) { store_imm(j, G(j, g), (i64)s->k[g], 3); return; }
    u32 l = j->lock; h = alloc(j, 0); mov_ri(j, h, s->k[g]); store(j, G(j, g), h, 3); j->lock = l;
}
static void evict(J *j, int h) {
    for (u32 m = j->hm[h]; m; m &= m - 1) {
        int g = __builtin_ctz(m);
        if ((j->s.dirty >> g & 1) && (j->lb | j->lnow) >> g & 1 && !(j->s.konst >> g & 1)) {
            store(j, G(j, g), h, 3); j->s.dirty &= ~(1u << g);
        } else if (!((j->lb | j->lnow) >> g & 1)) j->s.dirty &= ~(1u << g), j->s.konst &= ~(1u << g);
        j->s.h[g] = -1;
    }
    j->hm[h] = 0;
}
/* A free host register, locked for this instruction. cs: a callee-saved one if there is one. */
static int alloc(J *j, int cs) {
    static const u8 order_[4][15] = {{RAX, RDX, RCX, R8, R9, R10, R11, RDI, RSI, RBP, R14, R15, R12, R13, RBX},
                                     {RDI, RSI, RBP, R14, R15, R12, R13, RBX, RAX, RDX, RCX, R8, R9, R10, R11},
                                     {RAX, RDX, RCX, RSI, RDI, R8, R9, R10, R11, RBP, R14, R15, R12, R13, RBX},
                                     {RBP, R14, R15, R12, R13, RBX, RAX, RDX, RCX, RSI, RDI, R8, R9, R10, R11}};
    const u8 (*order)[15] = order_ + (SYSV ? 2 : 0);
    u32 can = j->avail & ~j->lock;
    for (int k = 0; k < 15; k++) { int h = order[cs][k]; if (can >> h & 1 && !j->hm[h]) { j->lock |= 1u << h; return h; } }
    if (!can) die(j, "out of registers");
    /* the one whose values are needed last */
    u32 left = can, e = j->b[j->cur].end;
    for (u32 k = j->i + 1; k < e && k < j->i + 200 && left & (left - 1); k++) {
        u64 u = j->ins[k].use;
        for (u32 m = left; m && left & (left - 1); m &= m - 1) { int h = __builtin_ctz(m); if (j->hm[h] & u) left &= ~(1u << h); }
    }
    int h = 31 - __builtin_clz(left);
    evict(j, h); j->lock |= 1u << h;
    return h;
}
static int wants_cs(J *j, int g) { return g != ZR && PERSIST >> g & 1 && j->cs; }
static void map(J *j, int g, int h) { unmap(j, g); j->s.h[g] = (i8)h; j->hm[h] |= 1u << g; }
static void zero(J *j, int h) { if (EFLAGS_FREE(j)) alu_rr(j, XOR, h, h, 0); else mov_ri(j, h, 0); }
/* The host register with guest register g's value, locked for this instruction. */
static int use(J *j, int g) {
    St *s = &j->s; int h;
    if (g == ZR) { h = alloc(j, 0); zero(j, h); return h; }
    if ((h = s->h[g]) >= 0) { if (!(s->th[h] >> g & 1)) WRONG(W_HOST); j->lock |= 1u << h; return h; }
    h = alloc(j, wants_cs(j, g));
    if (s->konst >> g & 1) mov_ri(j, h, s->k[g]);
    else load(j, h, G(j, g), 3, 0, 0);
    map(j, g, h);
    return h;
}
static int isk(J *j, int g, u64 *v) {
    if (g == ZR) { *v = 0; return 1; }
    if (j->s.konst >> g & 1) { *v = j->s.k[g]; return 1; }
    return 0;
}
/* g now has the value in h (h: free, or of values nobody needs any more). zx: bits 32-63 are zero */
static void def(J *j, int g, int h, int zx) {
    if (g == ZR) return;
    map(j, g, h);
    for (int q = 0; q < 16; q++) j->s.th[q] &= ~(1u << g);
    j->s.th[h] |= 1u << g; j->s.tc &= ~(1u << g);
    j->s.dirty |= 1u << g; j->s.konst &= ~(1u << g);
    if (zx) j->s.zx |= 1u << g; else j->s.zx &= ~(1u << g);
    if (g == SPG) j->s.spok = 0;
}
static void defk(J *j, int g, u64 v) {
    if (g == ZR) return;
    unmap(j, g);
    for (int q = 0; q < 16; q++) j->s.th[q] &= ~(1u << g);
    j->s.tc &= ~(1u << g);
    j->s.dirty |= 1u << g; j->s.konst |= 1u << g; j->s.k[g] = v;
    if (v >> 32) j->s.zx &= ~(1u << g); else j->s.zx |= 1u << g;
    if (g == SPG) j->s.spok = 0;
}
/* Whether the instruction may write over h (a source's register): no guest register but rd still needs its value. */
static int over(J *j, int h, int rd) { return !(j->hm[h] & ~(u32)bit(rd) & (u32)j->lnow); }
static void take(J *j, int h) {                               /* h's guest registers let go of it (their values are dead) */
    for (u32 m = j->hm[h]; m; m &= m - 1) { int g = __builtin_ctz(m); j->s.h[g] = -1; j->s.dirty &= ~(1u << g); j->s.konst &= ~(1u << g); }
    j->hm[h] = 0;
}
/* A register for rd's new value: the one that has its old one, when nothing else is in it and the instruction does not
   read it (a value that goes round a loop stays where the loop's head has it). */
static int fresh(J *j, int rd) {
    int h = rd == ZR ? -1 : j->s.h[rd];
    if (h >= 0 && !(j->lock >> h & 1) && j->hm[h] == 1u << rd && !(j->ins[j->i].use >> rd & 1)) { j->lock |= 1u << h; return h; }
    return alloc(j, wants_cs(j, rd));
}
/* A register that holds a's value (in h) and may be written: h itself, or a copy. keep: hosts h must not be (another operand's) */
static int copy(J *j, int h, int rd, int w, u32 keep) {
    if (over(j, h, rd) && !(keep >> h & 1)) { take(j, h); return h; }
    int d = fresh(j, rd); mov_rr(j, d, h, w); return d;
}

/* ------------------------------------------------------------------ vector registers: xmm0-5, written back late */
static void vput(J *j, int x) { if (j->s.xd >> x & 1) { rm_m(j, 0, 0, 0x0F29, x, M(j->creg, VOFF(j->s.xv[x])), 0); j->s.xd &= ~(1 << x); } }
static void vflush(J *j) { for (int x = 0; x < 6; x++) if (j->s.xv[x] >= 0) vput(j, x); }
static void vdrop(J *j) { memset(j->s.xv, -1, 6); j->s.xd = 0; }
static int vfind(J *j, int v) { for (int x = 0; x < 6; x++) if (j->s.xv[x] == v) return x; return -1; }
static int valloc(J *j, int not1, int not2) {
    for (int x = 0; x < 6; x++) if (j->s.xv[x] < 0 && x != not1 && x != not2 && !(j->vlock >> x & 1)) return x;
    for (int k = 0; k < 6; k++) { int x = (int)((j->i + k) % 6); if (x != not1 && x != not2 && !(j->vlock >> x & 1)) { vput(j, x); j->s.xv[x] = -1; return x; } }
    die(j, "out of xmm registers");
    return 0;
}
static int vuse(J *j, int v, int not1) {
    int x = vfind(j, v);
    if (x < 0) { x = valloc(j, not1, -1); rm_m(j, 0, 0, 0x0F28, x, M(j->creg, VOFF(v)), 0); j->s.xv[x] = (i8)v; }
    else if (j->s.tx[x] != v) WRONG(W_XMM);
    return x;
}
static void vdef(J *j, int v, int x) {
    int o = vfind(j, v);
    if (o >= 0 && o != x) { j->s.xv[o] = -1; j->s.xd &= ~(1 << o); }
    if (j->s.xv[x] >= 0 && j->s.xv[x] != v) vput(j, x);
    j->s.xv[x] = (i8)v; j->s.xd |= 1 << x;
    for (int q = 0; q < 6; q++) if (j->s.tx[q] == v) j->s.tx[q] = -1;
    j->s.tx[x] = (i8)v; j->s.vc &= ~(1u << v);
}

static St *newst(J *j);
/* For the instructions with several: a register that stays until the instruction ends (or vfree). */
static int vkeep(J *j, int v) { int x = vuse(j, v, -1); j->vlock |= 1u << x; return x; }
static int vtemp(J *j) { int x = valloc(j, -1, -1); j->vlock |= 1u << x; return x; }
static void vfree(J *j, int x) { j->vlock &= ~(1u << x); }
static void movaps(J *j, int d, int s) { if (d != s) rm_r(j, 0, 0, 0x0F28, d, s, 0); }
/* d = the low single (sz 2) or double of s, zeros above; no flags */
static void low(J *j, int d, int s, int sz) {
    if (sz == 3) rm_r(j, 0xF3, 0, 0x0F7E, d, s, 0);           /* movq */
    else if (j->in->isa) { rm_r(j, 0x66, 0, 0x0F3A21, d, s, 0); b1(j, 0xE); }   /* insertps */
    else { rm_r(j, 0, 0, 0x0F57, d, d, 0); rm_r(j, 0xF3, 0, 0x0F10, d, s, 0); }   /* xorps, movss (d is not s) */
}
/* The NaN results' way: when cc, the instruction again by the module's occ_<tag>_fp (tools/occ.py), which leaves rd right in the context,
   then on from here with it in x. Before vdef: the state is what the instruction started with. */
static void again(J *j, int cc, int x) {
    GROW(j->stub, j->nstub, j->cstub, 1);
    Stub *b = &j->stub[j->nstub]; memset(b, 0, sizeof *b);
    b->s = newst(j); *b->s = j->s; b->target = ~2u; b->at = (i32)j->i; b->x = (i8)x;
    b1(j, 0x0F); b1(j, 0x80 | cc); GROW(j->fix, j->nfix, j->cfix, 1);
    j->fix[j->nfix].at = j->n; j->fix[j->nfix++].target = 1u << 31 | j->nstub++; b4(j, 0);
    b->back = j->n;
}

/* ------------------------------------------------------------------ blocks, states, edges */
static St *newst(J *j) {
    if (j->arena_used == j->narena) { GROW(j->arena, j->narena, j->carena, 1); j->arena[j->narena++] = malloc(sizeof(St)); }
    return j->arena[j->arena_used++];
}
static void empty(St *s) { memset(s, 0, sizeof *s); memset(s->h, -1, 32); memset(s->xv, -1, 6); memset(s->tx, -1, 6); s->tc = s->vc = ~0u; }
static void setstate(J *j, const St *s) {
    j->s = *s; memset(j->hm, 0, sizeof j->hm);
    for (int g = 0; g < 32; g++) if (s->h[g] >= 0) j->hm[s->h[g]] |= 1u << g;
}
/* The state a block with several ways in starts with, made from the first one reached: registers only, one guest register
   each, and at a loop's head the ones the loop uses, marked stale if the loop writes them. */
static void join_state(J *j, u32 t, St *o) {
    Blk *b = &j->b[t]; St *s = &j->s; u32 taken = 0, live = (u32)b->in, keep = live;
    empty(o);
    u32 luse = 0, ldef = 0, cnt[32] = {0}; int calls = 0;
    if (b->loop) {
        u32 first = b->first, e = (u32)b->loop_end;
        if (e - first > 3000) { luse = ldef = live; calls = 1; }
        else for (u32 k = first; k < e; k++) {
            Ins *n = &j->ins[k]; u32 u = (u32)n->use, d = (u32)n->def;
            if (n->op == I_BL || n->op == I_BLR || n->op == I_SVC || n->op == I_HELP) { calls = 1; u = n->op == I_BLR ? (u32)bit(n->rn) : 0; if (n->op == I_HELP) d = (u32)n->def; else d = 0; }
            if (n->op == I_RET || n->op == I_TRAP) u = d = 0;
            luse |= u | d; ldef |= d;
            for (u32 m = u | d; m; m &= m - 1) cnt[__builtin_ctz(m)]++;
        }
        keep &= luse;
    }
    u32 hosts = b->loop && calls ? j->cs : j->avail;
    /* the most used first, so that a shortage takes the least used */
    for (int pass = 0; pass < 2; pass++)
        for (u32 m = keep; m; m &= m - 1) {
            int g = __builtin_ctz(m), h = s->h[g];
            if (pass == 0 && h >= 0 && !(taken >> h & 1) && hosts >> h & 1) { o->h[g] = (i8)h; taken |= 1u << h; }
        }
    if (b->loop) {
        u32 miss = 0;
        for (u32 m = keep; m; m &= m - 1) { int g = __builtin_ctz(m); if (o->h[g] < 0 && (!calls || PERSIST >> g & 1)) miss |= 1u << g; }
        /* (two registers left free for the loop's temporaries) */
        while (miss && __builtin_popcount(hosts & ~taken) > (calls ? 0 : 2)) {
            int best = -1;
            for (u32 m = miss; m; m &= m - 1) { int g = __builtin_ctz(m); if (best < 0 || cnt[g] > cnt[best]) best = g; }
            miss &= ~(1u << best);
            if (cnt[best] < 1) continue;
            u32 f = hosts & ~taken, pf = f & (PERSIST >> best & 1 ? ~SCRATCH : SCRATCH); if (pf) f = pf;
            int h = __builtin_ctz(f); o->h[best] = (i8)h; taken |= 1u << h;
        }
        /* live through the loop, not used in it: where they are, while there is room */
        for (u32 m = live & ~luse; m; m &= m - 1) {
            int g = __builtin_ctz(m), h = s->h[g];
            if (h >= 0 && !(taken >> h & 1) && hosts >> h & 1 && __builtin_popcount(hosts & ~taken) > 3) { o->h[g] = (i8)h; taken |= 1u << h; }
        }
    }
    for (int g = 0; g < 32; g++) if (o->h[g] >= 0) {
        if (s->dirty >> g & 1 || (b->loop && ldef >> g & 1)) o->dirty |= 1u << g;
    }
}
/* Whether the way from the current state into t's needs no code. */
static int same(J *j, const St *s, u32 t) {
    const St *o = j->b[t].st; u32 live = (u32)j->b[t].in;
    if (s->xd) return 0;
    if (s->fl == FL_CTX && !j->b[t].fctx && j->b[t].in & FLAGS) return 0;
    for (u32 m = live; m; m &= m - 1) {
        int g = __builtin_ctz(m);
        if (o->h[g] >= 0 && o->h[g] != s->h[g]) return 0;
        if (s->dirty >> g & 1 && !(o->h[g] >= 0 && o->dirty >> g & 1)) return 0;
    }
    return 1;
}
/* The code that turns the current state (j->s) into t's. EFLAGS are free here. */
static void conform(J *j, u32 t) {
    const St *o = j->b[t].st; St *s = &j->s; u32 live = (u32)j->b[t].in;
    vflush(j);
    if (!j->b[t].fctx) flags_load(j, j->b[t].in & FLAGS);
    u32 big = 0;
    for (u32 m = live & s->dirty; m; m &= m - 1) {
        int g = __builtin_ctz(m);
        if (o->h[g] >= 0 && o->dirty >> g & 1) continue;
        if (s->h[g] < 0 && !fits32((i64)s->k[g])) { big |= 1u << g; continue; }
        if (s->h[g] >= 0) store(j, G(j, g), s->h[g], 3); else store_imm(j, G(j, g), (i64)s->k[g], 3);
    }
    /* moves between host registers, in an order that loses nothing */
    i8 from[16]; int left = 0; u32 load_ = 0;
    memset(from, -1, 16);
    for (u32 m = live; m; m &= m - 1) {
        int g = __builtin_ctz(m), h = o->h[g];
        if (h < 0) continue;
        if (s->h[g] < 0) load_ |= 1u << g;
        else if (s->h[g] != h) { from[h] = s->h[g]; left++; }
    }
    while (left) {
        int moved = 0;
        for (int d = 0; d < 16; d++) if (from[d] >= 0) {
            int busy = 0;
            for (int k = 0; k < 16; k++) if (k != d && from[k] == d) busy = 1;
            if (busy) continue;
            mov_rr(j, d, from[d], 1); from[d] = -1; left--; moved = 1;
        }
        if (!moved) {                                         /* only cycles left */
            int d = 0; while (from[d] < 0) d++;
            int a = from[d]; rm_r(j, 0, 1, 0x87, d, a, 0);    /* xchg d, a: d has its value; what was d's is in a */
            from[d] = -1; left--;
            for (int k = 0; k < 16; k++) if (from[k] == d) from[k] = (i8)a; else if (from[k] == a) from[k] = (i8)d;
            for (int k = 0; k < 16; k++) if (from[k] == k) { from[k] = -1; left--; }
        }
    }
    u32 used = 0;
    for (int g = 0; g < 32; g++) if (o->h[g] >= 0) used |= 1u << o->h[g];
    if (big) {
        u32 f = j->avail & ~used; int push = !f, h = push ? RAX : __builtin_ctz(f);
        for (u32 m = big; m; m &= m - 1) {
            int g = __builtin_ctz(m);
            if (push) {                                       /* (no register free: two halves) */
                store_imm(j, M(j->creg, GOFF(g)), (i32)s->k[g], 2); store_imm(j, M(j->creg, GOFF(g) + 4), (i32)(s->k[g] >> 32), 2); s->tc |= 1u << g;
            } else { mov_ri(j, h, s->k[g]); store(j, G(j, g), h, 3); }
        }
    }
    for (u32 m = load_; m; m &= m - 1) {
        int g = __builtin_ctz(m), h = o->h[g];
        if (s->konst >> g & 1) mov_ri(j, h, s->k[g]); else load(j, h, G(j, g), 3, 0, 0);
    }
}
static void fixup(J *j, u32 target) { GROW(j->fix, j->nfix, j->cfix, 1); j->fix[j->nfix].at = j->n; j->fix[j->nfix++].target = target; b4(j, 0); }
static void jump(J *j, int cc, u32 target) {                  /* to a block or a stub; cc < 0: always */
    if (cc < 0) b1(j, 0xE9); else { b1(j, 0x0F); b1(j, 0x80 | cc); }
    fixup(j, target);
}
/* Give block t its state if it has none yet; whether t takes the current one whole. */
static int settle(J *j, u32 t) {
    Blk *b = &j->b[t];
    if (b->st) return 0;
    b->st = newst(j);
    if (b->npred == 1 && !b->fixed) { *b->st = j->s; b->whole = 1; return 1; }
    if (b->fixed == 2) empty(b->st);                          /* (a landing pad that is jumped to as well: an exception comes with everything in the context) */
    else join_state(j, t, b->st);
    return 0;
}
static void reserve(J *j, u32 more) { GROW(j->t, j->n, j->cap, more); }
/* The jump to block t: cc < 0 always, else when cc (EFLAGS as they are now). */
static void edge(J *j, u32 t, int cc) {
    Blk *b = &j->b[t];
    int whole = settle(j, t);
    if (!whole) {                                              /* (also a block with one way in that was written before it: its flags are in the slots) */
        pend(j, b->in & FLAGS);
        if (j->s.fl != FL_CTX) { u8 fl = j->s.fl; j->s.fl = FL_SLOT; flags_ok(j, b->in); j->s.fl = fl; }
    }
    if (whole || same(j, &j->s, t)) { if (!whole) arrive(j, t); jump(j, cc, t); return; }
    if (cc >= 0) {
        GROW(j->stub, j->nstub, j->cstub, 1);
        St *c = newst(j); *c = j->s;
        j->stub[j->nstub].s = c; j->stub[j->nstub].target = t;
        jump(j, cc, 1u << 31 | j->nstub++);
        return;
    }
    St keep = j->s; u32 hm[16]; memcpy(hm, j->hm, sizeof hm);
    conform(j, t); arrive(j, t); jump(j, -1, t);
    j->s = keep; memcpy(j->hm, hm, sizeof hm);
}

/* ------------------------------------------------------------------ function pieces */
static void restore(J *j) {                                   /* the first argument = c, the stack as at entry */
    if (j->creg != A0) mov_rr(j, A0, j->creg, 1);
    if (j->in->elf && (j->frame || j->nsave)) { GROW(j->ex, j->nex, j->cex, 1); j->ex[j->nex].at = j->n; j->ex[j->nex++].end = 0; }
    if (j->frame) alu_ri(j, ADD, RSP, (i32)j->frame, 1);
    const u8 *order = CSO[SYSV];
    for (int k = NCS - 1; k >= 0; k--) if (j->cs >> order[k] & 1) { if (order[k] >> 3) b1(j, 0x41); b1(j, 0x58 | (order[k] & 7)); }
    if (j->creg == RBX) b1(j, 0x5B);
}
static void gone(J *j) { if (j->nex && !j->ex[j->nex - 1].end) j->ex[j->nex - 1].end = j->n; }   /* (the jump behind restore is written) */
static void flush(J *j, u32 mask) { for (u32 m = j->s.dirty & mask; m; m &= m - 1) put(j, __builtin_ctz(m)); }
static u32 str_sym(J *j, int which) {
    static const char *const text[5] = {"unsupported", "exception-generating instruction", "udf", "jump table miss", "fell off the end of a function"};
    static const char *const name[5] = {"$why0", "$why1", "$why2", "$why3", "$why4"};
    if (!j->str_at[which]) {
        u32 len = (u32)strlen(text[which]) + 1;
        GROW(j->r, j->rn, j->rcap, len); memcpy(j->r + j->rn, text[which], len);
        u32 s = symbol(j, name[which]); j->sym[s].sect = 2; j->sym[s].value = j->rn; j->str_at[which] = s + 1; j->rn += len;
    }
    return j->str_at[which] - 1;
}
static void trap_code(J *j, u64 pc, int reg, int why) {       /* rt_trap(c, pc or the value in reg, why): the context is right */
    if (reg >= 0) { if (reg != A1) mov_rr(j, A1, reg, 1); } else mov_ri(j, A1, pc);
    if (j->creg != A0) mov_rr(j, A0, j->creg, 1);
    rip_sym(j, 0x8D, A2, str_sym(j, why), 0);
    call_sym(j, symbol(j, "rt_trap")); b1(j, 0xCC);
    j->in->stats[3]++;
}
static int hooked(J *j, u32 target) { return j->in->entry[target >> 2] & E_HOOKABLE; }

/* ------------------------------------------------------------------ calls */
static const Pad *pad_at(J *j, u32 pc) {
    const In *in = j->in; u64 lo = 0, hi = in->npad;
    while (lo < hi) { u64 m = (lo + hi) / 2; if (in->pad[m].pc < pc) lo = m + 1; else hi = m; }
    return lo < in->npad && in->pad[lo].pc == pc ? &in->pad[lo] : 0;
}
static u32 callee(J *j, u32 target) {                         /* f_<address>, noted when nothing defines it */
    In *in = j->in;
    u32 had = j->nsym, sym = fsym(j, "f_", in->base + target);
    if (sym >= had && !(in->entry[target >> 2] & E_DEFINED)) { if (in->nmissing < in->cmissing) in->missing[in->nmissing] = target; in->nmissing++; }
    return sym;
}
static void after_call(J *j, u64 lost) {
    for (int h = 0; h < 16; h++) if (SCRATCH >> h & 1) j->s.th[h] = 0; else j->s.th[h] &= ~(u32)lost;
    j->s.tc |= (u32)lost; memset(j->s.tx, -1, 6); j->s.vc = ~0u;
    vdrop(j);
    for (u32 m = (u32)lost; m; m &= m - 1) unmap(j, __builtin_ctz(m));
    j->s.dirty &= ~(u32)lost; j->s.konst &= ~(u32)lost; j->s.zx &= ~(u32)lost;
    if (lost >> SPG & 1) j->s.spok = 0;
}
static u32 pad_begin(J *j, const Pad *p) {
    if (p && !p->any_sp && !j->s.spok) {
        int h = j->s.h[SPG];
        if (h < 0) { h = RAX; load(j, h, G(j, SPG), 3, 0, 0); }
        store(j, M(RSP, j->fb + 0x28), h, 3); j->s.spok = 1;
    }
    return j->n;
}
static void pad_end(J *j, const Pad *p, u32 begin) {
    if (!p) return;
    GROW(j->sc, j->nsc, j->csc, 1);
    j->sc[j->nsc].begin = begin; j->sc[j->nsc].end = j->n + 1; j->sc[j->nsc].lp = p->lp; j->sc[j->nsc++].any = (u8)p->any_sp;
}
static void do_call(J *j, Ins *n, u32 pc) {
    const In *in = j->in; const Pad *p = pad_at(j, pc);
    int exact = in->xfer || in->entry[j->start >> 2] & E_EXACT_CALLER;
    int direct = n->op == I_BL, inside = direct && n->imm >= 0 && (u64)n->imm < in->img_len;
    if (inside && in->entry[n->imm >> 2] & E_EXACT) exact = 1;
    int t = -1;
    if (n->op == I_BLR) t = use(j, n->rn);                     /* (read before x30 is written: blr x30) */
    if (n->op != I_SVC) {
        defk(j, 30, in->base + pc + 4);                        /* (the target may be x30 itself: t stays locked and holds it) */
    }
    u64 mem = exact || p ? GALL : CALLMEM;
    if (t >= 0 && t != A0) {                                   /* the target to the first argument now, while its host register still holds it */
        u32 l = j->lock;
        vflush(j); clob(j);
        if (j->hm[A0]) { j->lock |= 1u << t; evict(j, A0); }
        mov_rr(j, A0, t, 1); j->lock = l | 1u << A0;
    }
    if (t >= 0) j->lock |= 1u << A0;
    vflush(j); clob(j);
    flush(j, (u32)mem);
    for (int h = 0; h < 16; h++) if (SCRATCH >> h & 1 && j->hm[h]) evict(j, h);
    if (n->op != I_SVC) flags_out(j);
    u32 at = pad_begin(j, p);
    wants(j, (u32)n->use & (u32)mem, W_CALL);
    if (n->op == I_SVC) {
        mov_ri(j, A1, (u64)n->imm); if (j->creg != A0) mov_rr(j, A0, j->creg, 1);
        call_sym(j, symbol(j, "rt_svc"));
    } else if (n->op == I_BLR) {
        call_sym(j, symbol(j, "rt_lookup")); mov_rr(j, A0, j->creg, 1); rm_r(j, 0, 0, 0xFF, 2, RAX, 0);
    } else if (!inside) {
        mov_ri(j, A0, in->base + (u64)n->imm); call_sym(j, symbol(j, "rt_lookup")); mov_rr(j, A0, j->creg, 1); rm_r(j, 0, 0, 0xFF, 2, RAX, 0);
    } else if (hooked(j, (u32)n->imm)) {
        rip_sym(j, 0x8B, RAX, fsym(j, "rt_hook_", in->base + (u64)n->imm), 8); mov_rr(j, A0, j->creg, 1); rm_r(j, 0, 0, 0xFF, 2, RAX, 0);
    } else { mov_rr(j, A0, j->creg, 1); call_sym(j, callee(j, (u32)n->imm)); }
    pad_end(j, p, at);
    after_call(j, exact ? GALL : CALLER);
    if (in->xfer && n->op != I_SVC) j->s.fl = FL_CTX;
}
static void do_tail(J *j, i64 target, int h) {                /* a jump to another function; h >= 0: `br`, the address in h */
    const In *in = j->in; int direct = 0;
    if (h >= 0) {
        int stub = j->ins[j->i].sk;                            /* an import stub: its target kept in a cache (rt_target) */
        j->lock |= 1u << h; flush(j, ~0u); vflush(j);
        if (h != A0) mov_rr(j, A0, h, 1);
        if (!stub) flags_out(j);
        if (stub) {
            char s[64]; snprintf(s, sizeof s, "occ_%s_target", in->tag);
            u32 d = symbol(j, "$cache"); j->sym[d].sect = 3;
            rip_sym(j, 0x8D, A1, d, j->dn); j->dn += 16;
            call_sym(j, symbol(j, s));
        } else call_sym(j, symbol(j, "rt_lookup"));
    } else {
        flush(j, ~0u); vflush(j); flags_out(j);
        if (target < 0 || (u64)target >= in->img_len) { mov_ri(j, A0, in->base + (u64)target); call_sym(j, symbol(j, "rt_lookup")); }
        else if (hooked(j, (u32)target)) rip_sym(j, 0x8B, RAX, fsym(j, "rt_hook_", in->base + (u64)target), 8);
        else direct = 1;
    }
    wants(j, ~0u, W_OUT);
    restore(j);
    if (direct) jmp_sym(j, callee(j, (u32)target));
    else { b1(j, 0x48); b1(j, 0xFF); b1(j, 0xE0); }           /* rex.w jmp rax: an epilogue's indirect tail jump, for the unwinder */
    gone(j);
}

/* ------------------------------------------------------------------ conditions */
/* The x86 condition that means guest condition `cond`, the flags as they are; from the slots it compares first. */
static int cc_of(J *j, int cond) {
    int inv = cond & 1, base = cond >> 1, fl = j->s.fl, cc;
    if (fl != FL_SLOT && !(fl == FL_ADD && base == 4)) {
        static const u8 sub[7] = {E_, AE_, S_, O_, A_, GE_, G_};
        cc = base == 1 && fl == FL_ADD ? B_ : sub[base];
        return cc ^ inv;
    }
    if (fl != FL_SLOT) { pend(j, (j->lb | FC | FZ) & FLAGS); j->s.fl = FL_SLOT; }
    if (base < 4) { alu_mi8(j, CMP, slot(j, base == 0 ? 1 : base == 1 ? 2 : base == 2 ? 0 : 3), 0); return NE_ ^ inv; }
    int t = alloc(j, 0);
    if (base == 4) { load(j, t, slot(j, 1), 0, 0, 0); alu_ri(j, XOR, t, 1, 0); rm_m(j, 0, 0, 0x22, t, slot(j, 2), 1); cc = NE_; }   /* (zf ^ 1) & cf */
    else {
        load(j, t, slot(j, 0), 0, 0, 0); rm_m(j, 0, 0, 0x32, t, slot(j, 3), 1);                                                    /* nf ^ vf */
        if (base == 6) rm_m(j, 0, 0, 0x0A, t, slot(j, 1), 1);                                                                      /* | zf */
        cc = E_;
    }
    return cc ^ inv;
}

/* ucomis of fcmp's operands (swap: the second against the first): Arm's flags from x86's by the condition. */
static void ucomi(J *j, const Ins *n, int swap) {
    int a = vkeep(j, n->rn), b;
    if (n->mode) { b = vtemp(j); rm_r(j, 0, 0, 0x0F57, b, b, 0); } else b = vkeep(j, n->rm);
    rm_r(j, n->sz == 3 ? 0x66 : 0, 0, 0x0F2E, swap ? b : a, swap ? a : b, 0);
}
/* The condition of an fcmp put off to here: x86's, or NE_ / E_ with *parity: "not equal or unordered", "equal and ordered" */
static int fcc(J *j, int cond, int *parity) {
    static const struct { u8 cc, swap; } how[14] = {{E_, 0}, {NE_, 0}, {BE_, 1}, {A_, 1}, {A_, 1}, {BE_, 1}, {P_, 0}, {NP_, 0},
                                                    {B_, 1}, {AE_, 1}, {AE_, 0}, {B_, 0}, {A_, 0}, {BE_, 0}};
    const Ins *n = &j->ins[j->fcmp]; j->fcmp = -1;
    ucomi(j, n, how[cond].swap); *parity = cond < 2;
    return how[cond].cc;
}
static int cc_sel(J *j, int cond) { int p; return j->fcmp >= 0 ? fcc(j, cond, &p) : cc_of(j, cond); }
static int is_call(int op) { return op == I_BL || op == I_BLR || op == I_SVC || op == I_HELP; }
/* Whether the fcmp at i can wait for the one instruction that reads its flags. */
static int put_off(J *j, u32 i) {
    if (!(j->la[i] & FLAGS)) return 0;
    for (u32 k = i + 1, e = j->b[j->cur].end; k < e; k++) {
        const Ins *n = &j->ins[k];
        if (n->use & FLAGS) return !(j->la[k] & FLAGS) && n->cond < 14 && (n->op == I_BCOND || n->op == I_FCSEL || (n->op == I_CSEL && n->cond > 1));
        if (n->op >= I_VLD || n->def & FLAGS || is_call(n->op)) return 0;
    }
    return 0;
}

/* ------------------------------------------------------------------ addresses and accesses */
static void ext(J *j, int d, int s, int option) {             /* lift.extended, before its shift */
    switch (option) {
    case 0: rm_r(j, 0, 0, 0x0FB6, d, s, 1); break;
    case 1: rm_r(j, 0, 0, 0x0FB7, d, s, 0); break;
    case 2: mov_rr(j, d, s, 0); break;
    case 4: rm_r(j, 0, 1, 0x0FBE, d, s, 1); break;
    case 5: rm_r(j, 0, 1, 0x0FBF, d, s, 0); break;
    case 6: rm_r(j, 0, 1, 0x63, d, s, 0); break;
    default: if (d != s) mov_rr(j, d, s, 1);
    }
}
static Mem addr(J *j, Ins *n) {                               /* a load or store's address (its base register's value kept where mode needs it) */
    if (n->mode == 9) { int h = alloc(j, 0); mov_ri(j, h, (u64)n->imm); return M(h, 0); }
    u64 k;
    if (n->reg_off) {
        int b = use(j, n->rn);
        if (isk(j, n->rm, &k)) {
            i64 v = n->sk == 2 ? (i64)(u32)k : n->sk == 6 ? (i64)(i32)k : (i64)k;
            v = (i64)((u64)v << n->sa);
            if (n->sk != 0 && n->sk != 1 && n->sk != 4 && n->sk != 5 && fits32(v)) return M(b, v);
        }
        int x = use(j, n->rm);
        if (n->sk == 3 || n->sk == 7 || (n->sk == 2 && n->rm != ZR && j->s.zx >> n->rm & 1)) {}
        else { int t = alloc(j, 0); ext(j, t, x, n->sk); x = t; }
        if (n->sa <= 3) { Mem m = {(i8)b, (i8)x, (i8)n->sa, 0}; return m; }
        int t = alloc(j, 0); mov_rr(j, t, x, 1);
        if (!EFLAGS_FREE(j)) clob(j);
        sh_ri(j, SHL, t, n->sa, 1);
        Mem m = {(i8)b, (i8)t, 0, 0}; return m;
    }
    int b = use(j, n->rn);
    return M(b, n->mode == 1 ? 0 : n->imm);
}
static void writeback(J *j, Ins *n) {                         /* base += imm (pre- and post-index), after the access: no flags touched */
    if (!n->mode || n->mode == 9) return;
    u64 k;
    if (isk(j, n->rn, &k)) { defk(j, n->rn, k + (u64)n->imm); return; }
    int b = use(j, n->rn), d = over(j, b, n->rn) ? b : -1;
    if (d >= 0) take(j, b); else d = fresh(j, n->rn);
    lea(j, d, M(b, n->imm), 1); def(j, n->rn, d, 0);
}
static void st_val(J *j, int g, Mem m, int sz) {
    u64 k;
    if (isk(j, g, &k) && (g == ZR || j->s.h[g] < 0) && (sz < 3 || fits32((i64)k))) { store_imm(j, m, (i64)k, sz); return; }
    store(j, m, use(j, g), sz);
}
static void shift_into(J *j, int d, int kind, int n, int w) { static const u8 op[4] = {SHL, SHR, SAR, ROR}; sh_ri(j, op[kind], d, n, w); }

/* lift.addsub's flags, or the result alone: d = a op b, b a register or (hb < 0) the immediate imm */
static void addsub(J *j, Ins *n, int hb, i64 imm) {
    int w = n->sf, rd = n->rd, a; u32 blk = hb >= 0 ? 1u << hb : 0;
    u64 k;
    if (n->rn == ZR && !n->setf && n->sub && hb >= 0) {        /* neg */
        int d = copy(j, hb, rd, w, 0); clob(j); unary(j, 3, d, w); def(j, rd, d, !w); return;
    }
    int need = n->setf && j->la[j->i] & FLAGS;
    if (!need && rd == ZR) return;
    a = use(j, n->rn);
    if (!need) {
        if (hb < 0 || !n->sub) {
            i64 v = n->sub ? -imm : imm;
            if (hb < 0) {
                if (v == 0 && w) { if (rd != n->rn) def(j, rd, a, n->rn != ZR && j->s.zx >> n->rn & 1); return; }
                if (EFLAGS_FREE(j) && over(j, a, rd)) { take(j, a); if (v == 128) alu_ri(j, SUB, a, -128, w); else alu_ri(j, ADD, a, (i32)v, w); def(j, rd, a, !w); return; }
                int d = over(j, a, rd) ? (take(j, a), a) : fresh(j, rd);
                lea(j, d, M(a, v), w); def(j, rd, d, !w); return;
            }
            if (EFLAGS_FREE(j) && over(j, a, rd)) { take(j, a); alu_rr(j, ADD, a, hb, w); def(j, rd, a, !w); return; }
            if (EFLAGS_FREE(j) && over(j, hb, rd)) { take(j, hb); alu_rr(j, ADD, hb, a, w); def(j, rd, hb, !w); return; }
            int d = fresh(j, rd); Mem m = {(i8)a, (i8)hb, 0, 0}; rm_m(j, 0, w, 0x8D, d, m, 0); def(j, rd, d, !w); return;
        }
        int d = copy(j, a, rd, w, blk); clob(j); alu_rr(j, SUB, d, hb, w); def(j, rd, d, !w);
        return;
    }
    int op = n->sub ? SUB : ADD, d = a;
    if (rd == ZR && n->sub) {
        clob(j);
        if (hb >= 0) alu_rr(j, CMP, a, hb, w);
        else if (imm == 0) test_rr(j, a, a, w);                /* (the flags of a - 0: CF and OF clear either way) */
        else if (fits32(imm)) alu_ri(j, CMP, a, (i32)imm, w);
        else die(j, "immediate");
    } else {
        d = rd == ZR ? alloc(j, 0) : -1;
        if (d >= 0) mov_rr(j, d, a, w); else d = copy(j, a, rd, w, blk);
        clob(j);
        if (hb >= 0) alu_rr(j, op, d, hb, w); else alu_ri(j, op, d, (i32)imm, w);
        def(j, rd, d, !w);
    }
    j->s.fl = n->sub ? FL_SUB : FL_ADD;
    (void)k;
}
static void logic(J *j, Ins *n, int op, int hb, u64 imm) {    /* op: 0 and, 1 or, 2 xor, 3 ands; hb < 0: the immediate */
    static const u8 x86[4] = {AND, OR, XOR, AND};
    int w = n->sf, rd = n->rd, a = use(j, n->rn), t = hb;
    int need = op == 3 && j->la[j->i] & FLAGS;
    if (op == 3 && !need && rd == ZR) return;
    if (hb < 0 && !w) imm = (u64)(i64)(i32)(u32)imm;           /* (32-bit: any pattern is an imm32) */
    if (hb < 0 && !fits32((i64)imm) && !(op != 1 && op != 2 && imm <= 0xFFFFFFFFu && !need)) { t = alloc(j, 0); mov_ri(j, t, imm); }
    if (rd == ZR) {                                            /* tst */
        clob(j);
        if (t >= 0) test_rr(j, a, t, w);
        else { rm_r(j, 0, w, 0xF7, 0, a, 0); b4(j, (u32)imm); }
        j->s.fl = FL_ADD;
        return;
    }
    if (hb < 0 && t < 0 && !need && (op == 0 || op == 3) && (imm == 0xFF || imm == 0xFFFF)) {
        int d = over(j, a, rd) ? (take(j, a), a) : fresh(j, rd); rm_r(j, 0, 0, imm == 0xFF ? 0x0FB6 : 0x0FB7, d, a, 1); def(j, rd, d, 1); return;
    }
    if (hb >= 0 && !need && !over(j, a, rd) && over(j, hb, rd)) { int s = a; a = hb; t = s; }   /* (commutes) */
    int d = copy(j, a, rd, w, t >= 0 && t != a ? 1u << t : 0);
    clob(j);
    int zx = !w;
    if (t >= 0) alu_rr(j, x86[op], d, t == a && d != a ? a : t, w);
    else {
        int ww = w; if (w && (op == 0 || op == 3) && imm <= 0xFFFFFFFFu && !need) ww = 0, zx = 1;   /* (and with a 32-bit mask) */
        if (ww != w && imm == 0xFFFFFFFFu) mov_rr(j, d, d, 0); else alu_ri(j, x86[op], d, (i32)(u32)imm, ww);
    }
    def(j, rd, d, zx);
    if (need) j->s.fl = FL_ADD;                                /* (and: C = CF = 0, V = OF = 0) */
}
static int shifted(J *j, int g, int kind, int amt, int w) {   /* a register with lift.shifted's value of g: g's own when nothing is done */
    int h = use(j, g);
    if (!amt) return h;
    if (!w && kind != 0) { /* the 32-bit forms read the low half: the shifts below do */ }
    int t = alloc(j, 0); mov_rr(j, t, h, w); clob(j); shift_into(j, t, kind, amt, w);
    return t;
}

/* ------------------------------------------------------------------ one instruction. Returns whether the next one may run after it */
static int insn(J *j, Ins *n, u32 pc) {
    int w = n->sf, rd = n->rd; u64 k, k2;
    switch (n->op) {
    case I_NOP: break;
    case I_CONST: defk(j, rd, (u64)n->imm); break;
    case I_ADDI:
        if (!n->setf && isk(j, n->rn, &k)) { u64 v = n->sub ? k - (u64)n->imm : k + (u64)n->imm; defk(j, rd, w ? v : (u32)v); break; }
        addsub(j, n, -1, n->imm); break;
    case I_ADDR:
        if (!n->setf && !n->sub && n->rn != ZR && n->sk == 0 && n->sa >= 1 && n->sa <= 3 && rd != ZR && w) {   /* lea d, [a + b * 2^n] */
            int a = use(j, n->rn), b = use(j, n->rm), d = over(j, a, rd) ? (take(j, a), a) : over(j, b, rd) ? (take(j, b), b) : fresh(j, rd);
            Mem m = {(i8)a, (i8)b, (i8)n->sa, 0}; rm_m(j, 0, 1, 0x8D, d, m, 0); def(j, rd, d, 0); break;
        }
        if (isk(j, n->rm, &k) && n->sa == 0) {
            i64 v = w ? (i64)k : (i64)(i32)k;
            if (fits32(v) && v != (i32)0x80000000) {
                if (n->rn == ZR && !n->setf) { u64 r = n->sub ? 0 - (u64)v : (u64)v; defk(j, rd, w ? r : (u32)r); break; }
                if (n->setf || v) { addsub(j, n, -1, v); break; }
            }
        }
        addsub(j, n, shifted(j, n->rm, n->sk, n->sa, w), 0); break;
    case I_ADDX: {
        int h = use(j, n->rm), t = h;
        if ((n->sk & 3) != 3 || n->sa) {
            if (!n->setf && !n->sub && rd != ZR && n->sa <= 3 && w) {   /* add x, x, w, sxtw #s */
                int a = use(j, n->rn);
                if (!((n->sk & 3) == 3 || (n->sk == 2 && n->rm != ZR && j->s.zx >> n->rm & 1))) { t = alloc(j, 0); ext(j, t, h, n->sk); }
                int d = over(j, a, rd) ? (take(j, a), a) : fresh(j, rd);
                Mem m = {(i8)a, (i8)t, (i8)n->sa, 0}; rm_m(j, 0, 1, 0x8D, d, m, 0); def(j, rd, d, 0); break;
            }
            t = alloc(j, 0); ext(j, t, h, n->sk); if (n->sa) { clob(j); sh_ri(j, SHL, t, n->sa, 1); }
        }
        addsub(j, n, t, 0); break;
    }
    case I_LOGI:
        if (n->rn == ZR && n->sk != 3) { defk(j, rd, n->sk == 0 ? 0 : (u64)n->imm); break; }
        if (n->sk != 3 && isk(j, n->rn, &k)) { u64 v = n->sk == 0 ? k & (u64)n->imm : n->sk == 1 ? k | (u64)n->imm : k ^ (u64)n->imm; defk(j, rd, w ? v : (u32)v); break; }
        logic(j, n, n->sk, -1, (u64)n->imm); break;
    case I_LOGR: {
        if (rd == ZR && !n->setf) break;
        if (n->mode == 1 && n->rn == ZR) {                     /* mov / mvn (shifted) */
            if (isk(j, n->rm, &k) && !n->sa) { u64 v = n->ra ? ~k : k; defk(j, rd, w ? v : (u32)v); break; }
            int h = use(j, n->rm);
            if (!n->sa && !n->ra && (w || j->s.zx >> n->rm & 1)) { int z = j->s.zx >> n->rm & 1; def(j, rd, h, z); break; }
            int d = copy(j, h, rd, w, 0);
            if (!n->sa && !n->ra && d == h) mov_rr(j, d, d, 0);
            if (n->sa) { clob(j); shift_into(j, d, n->sk, n->sa, w); }
            if (n->ra) unary(j, 2, d, w);
            def(j, rd, d, !w); break;
        }
        int b = shifted(j, n->rm, n->sk, n->sa, w);
        if (n->ra) { if (!n->sa) { int t = alloc(j, 0); mov_rr(j, t, b, w); b = t; } unary(j, 2, b, w); }
        logic(j, n, n->mode, b, 0); break;
    }
    case I_MOVK: {
        if (rd == ZR) break;
        u64 m = 0xFFFFull << n->sa, v = (u64)n->imm << n->sa;
        if (isk(j, rd, &k)) { u64 r = (k & ~m) | v; defk(j, rd, w ? r : (u32)r); break; }
        int d = copy(j, use(j, rd), rd, w, 0); clob(j);
        u64 nm = ~m; if (!w) nm = (u64)(i64)(i32)(u32)nm;
        if (fits32((i64)nm)) alu_ri(j, AND, d, (i32)nm, w); else { int t = alloc(j, 0); mov_ri(j, t, nm); alu_rr(j, AND, d, t, w); }
        if (v) { if (!w) v = (u64)(i64)(i32)(u32)v; if (fits32((i64)v)) alu_ri(j, OR, d, (i32)v, w); else { int t = alloc(j, 0); mov_ri(j, t, v); alu_rr(j, OR, d, t, w); } }
        def(j, rd, d, !w); break;
    }
    case I_BFM: {
        int r = n->sa, s = n->ra, size = w ? 64 : 32, opc = n->sk;
        if (rd == ZR) break;
        int h = use(j, n->rn), width, lsb;
        if (s >= r) {                                          /* extract */
            width = s - r + 1;
            if (opc == 1) goto insert;
            if (r == 0 && (width == 8 || width == 16 || width == 32) && !(width == 32 && !w)) {
                int d = over(j, h, rd) ? (take(j, h), h) : fresh(j, rd);
                if (opc == 2) { if (width == 32) mov_rr(j, d, h, 0); else rm_r(j, 0, 0, width == 8 ? 0x0FB6 : 0x0FB7, d, h, 1); }
                else rm_r(j, 0, w, width == 8 ? 0x0FBE : width == 16 ? 0x0FBF : 0x63, d, h, 1);
                def(j, rd, d, opc == 2 || !w); break;
            }
            int d = copy(j, h, rd, w, 0); clob(j);
            if (s == size - 1) sh_ri(j, opc == 2 ? SHR : SAR, d, r, w);
            else if (opc == 2 && width < 32) { sh_ri(j, SHR, d, r, w); if (width == 8 || width == 16) rm_r(j, 0, 0, width == 8 ? 0x0FB6 : 0x0FB7, d, d, 1); else alu_ri(j, AND, d, (1 << width) - 1, 0); }
            else { sh_ri(j, SHL, d, size - 1 - s, w); sh_ri(j, opc == 2 ? SHR : SAR, d, size - width, w); }
            def(j, rd, d, !w || (opc == 2 && width <= 32)); break;
        }
        width = s + 1; lsb = size - r;                         /* insert in zeros */
        if (opc == 1) goto insert;
        {
            int d = copy(j, h, rd, w, 0); clob(j);
            if (width + lsb < size || opc == 0) { sh_ri(j, SHL, d, size - width, w); sh_ri(j, opc == 2 ? SHR : SAR, d, size - width - lsb, w); }
            else sh_ri(j, SHL, d, lsb, w);
            def(j, rd, d, !w); break;
        }
    insert: {
            /* (dst & ~(m << at)) | ((src >> r) & m) << at */
            int at = s >= r ? 0 : size - r; if (s < r) width = s + 1;
            u64 m = width == 64 ? ~0ull : (1ull << width) - 1, nm = ~(m << at);
            int t = alloc(j, 0); mov_rr(j, t, h, w); clob(j);
            sh_ri(j, SHL, t, size - (s >= r ? s + 1 : width), w); sh_ri(j, SHR, t, size - width, w); sh_ri(j, SHL, t, at, w);
            if (!w) nm = (u64)(i64)(i32)(u32)nm;
            int o = use(j, rd), d = copy(j, o, rd, w, 0);
            if (fits32((i64)nm)) alu_ri(j, AND, d, (i32)nm, w); else { int q = alloc(j, 0); mov_ri(j, q, nm); alu_rr(j, AND, d, q, w); }
            alu_rr(j, OR, d, t, w); def(j, rd, d, !w); break;
        }
    }
    case I_EXTR: {
        if (rd == ZR) break;
        int size = w ? 64 : 32, a = use(j, n->rm);
        if (!n->sa) { if (w) { def(j, rd, a, 0); break; } int d = over(j, a, rd) ? (take(j, a), a) : fresh(j, rd); mov_rr(j, d, a, 0); def(j, rd, d, 1); break; }
        if (n->rn == n->rm) { int d = copy(j, a, rd, w, 0); clob(j); sh_ri(j, ROR, d, n->sa, w); def(j, rd, d, !w); break; }
        int b = use(j, n->rn), t = alloc(j, 0); mov_rr(j, t, b, w); clob(j); sh_ri(j, SHL, t, size - n->sa, w);
        int d = copy(j, a, rd, w, 0); sh_ri(j, SHR, d, n->sa, w); alu_rr(j, OR, d, t, w); def(j, rd, d, !w); break;
    }
    case I_MADD: case I_MADDL: {
        if (rd == ZR) break;
        int a = use(j, n->rn), b = use(j, n->rm), ac = n->ra == ZR ? -1 : use(j, n->ra), t;
        if (n->op == I_MADDL) {
            t = alloc(j, 0); ext(j, t, a, n->sgn ? 6 : 2);
            int q = b; if (!(!n->sgn && n->rm != ZR && j->s.zx >> n->rm & 1)) { q = alloc(j, 0); ext(j, q, b, n->sgn ? 6 : 2); }
            clob(j); rm_r(j, 0, 1, 0x0FAF, t, q, 0);
        } else {
            if (ac < 0 && !n->sub) { t = copy(j, a, rd, w, b != a ? 1u << b : 0); clob(j); rm_r(j, 0, w, 0x0FAF, t, b == a ? t : b, 0); def(j, rd, t, !w); break; }
            t = alloc(j, 0); mov_rr(j, t, a, w); clob(j); rm_r(j, 0, w, 0x0FAF, t, b, 0);
        }
        if (ac < 0) { if (n->sub) unary(j, 3, t, w); }
        else if (!n->sub) alu_rr(j, ADD, t, ac, w);
        else { int d = copy(j, ac, rd, w, 1u << t); alu_rr(j, SUB, d, t, w); def(j, rd, d, !w); break; }
        def(j, rd, t, !w); break;
    }
    case I_MULH: {                                             /* rdx:rax = rax * b */
        if (rd == ZR) break;
        int a = use(j, n->rn), b = use(j, n->rm), t = b;
        clob(j);
        /* rax and rdx freed: whatever is there and is not an operand goes; an operand there is copied first */
        if (b == RAX || b == RDX) { u32 l = j->lock; j->lock |= 1u << RAX | 1u << RDX; t = alloc(j, 0); mov_rr(j, t, b, 1); j->lock |= l; }
        if (j->hm[RAX]) evict(j, RAX);
        if (a != RAX) mov_rr(j, RAX, a, 1);
        if (j->hm[RDX]) evict(j, RDX);
        unary(j, n->sgn ? 5 : 4, t, 1);
        def(j, rd, RDX, 0); break;
    }
    case I_ADC: {
        int a = use(j, n->rn), b = use(j, n->rm), d = alloc(j, rd != ZR && wants_cs(j, rd));
        mov_rr(j, d, a, w);
        /* CF = cf for adc, !cf for sbb */
        pend(j, j->la[j->i] & ~n->def & FLAGS);
        if (j->s.fl == FL_SLOT) { alu_mi8(j, CMP, slot(j, 2), 1); if (!n->sub) b1(j, 0xF5); }
        else if (n->sub != (j->s.fl == FL_SUB)) b1(j, 0xF5);   /* cmc */
        j->s.fl = FL_SLOT;
        alu_rr(j, n->sub ? SBB : ADC, d, b, w); def(j, rd, d, !w);
        if (n->setf) j->s.fl = n->sub ? FL_SUB : FL_ADD;
        break;
    }
    case I_CCMP: {
        u64 need = j->la[j->i] & FLAGS;
        int a = use(j, n->rn), b = n->mode ? -1 : use(j, n->rm), t = alloc(j, 0);
        if (!need) break;
        /* the constant flags as a compare (or an add, for ccmn) of two constants that gives the bits somebody reads */
        static const struct { u32 a, b; } pair[] = {{0, 0}, {1, 0}, {0, 1}, {5, 0xFFFFFFF0u}, {0x80000000u, 1}, {0x7FFFFFFFu, 0xFFFFFFFFu}, {0x80000000u, 0}, {0xFFFFFFFFu, 0xFFFFFFFFu}, {0xFFFFFFFFu, 1},
                                                    {0x80000000u, 0x80000000u}, {0x7FFFFFFFu, 1}, {0xFFFFFFFFu, 0x80000000u}, {0, 0x80000000u}, {0xC0000000u, 0xC0000000u}};
        int found = -1; u64 want = (n->sk & 8 ? FN : 0) | (n->sk & 4 ? FZ : 0) | (n->sk & 2 ? FC : 0) | (n->sk & 1 ? FV : 0);
        for (u32 q = 0; q < sizeof pair / sizeof *pair && found < 0; q++) {
            u32 x = pair[q].a, y = pair[q].b, r = n->sub ? x - y : x + y;
            u64 f = (r >> 31 ? FN : 0) | (r ? 0 : FZ) | ((n->sub ? x >= y : r < x) ? FC : 0) | (((n->sub ? (x ^ y) & (x ^ r) : ~(x ^ y) & (x ^ r)) >> 31) ? FV : 0);
            if (!((f ^ want) & need)) found = (int)q;
        }
        int always = n->cond >= 14, cc = always ? 0 : cc_of(j, n->cond);
        if (found < 0) {                                       /* (no such pair: both ways to the slots) */
            u32 el = 0, dn = 0;
            if (!always) { b1(j, 0x0F); b1(j, 0x80 | (cc ^ 1)); el = j->n; b4(j, 0); }
            j->s.fl = FL_SLOT;
            if (!n->sub) { mov_rr(j, t, a, w); if (b < 0) alu_ri(j, ADD, t, (i32)n->imm, w); else alu_rr(j, ADD, t, b, w); }
            else if (b < 0) alu_ri(j, CMP, a, (i32)n->imm, w); else alu_rr(j, CMP, a, b, w);
            j->s.fl = n->sub ? FL_SUB : FL_ADD; pend(j, need); j->s.fl = FL_SLOT;
            if (!always) {
                b1(j, 0xE9); dn = j->n; b4(j, 0);
                u32 v = j->n - el - 4; memcpy(j->t + el, &v, 4);
                for (int q = 0; q < 4; q++) if (need >> (32 + q) & 1) store_imm(j, slot(j, q), n->sk >> (3 - q) & 1, 0);
                v = j->n - dn - 4; memcpy(j->t + dn, &v, 4);
            }
            break;
        }
        u32 el = 0;
        if (!always) { b1(j, 0x70 | (cc ^ 1)); el = j->n; b1(j, 0); }
        if (!n->sub) { mov_rr(j, t, a, w); if (b < 0) alu_ri(j, ADD, t, (i32)n->imm, w); else alu_rr(j, ADD, t, b, w); }
        else if (b < 0) { if (n->imm) alu_ri(j, CMP, a, (i32)n->imm, w); else test_rr(j, a, a, w); } else alu_rr(j, CMP, a, b, w);
        if (!always) {
            b1(j, 0xEB); u32 dn = j->n; b1(j, 0);
            j->t[el] = (u8)(j->n - el - 1);
            mov_ri(j, t, pair[found].a); alu_ri(j, n->sub ? CMP : ADD, t, (i32)pair[found].b, 0);
            j->t[dn] = (u8)(j->n - dn - 1);
        }
        j->s.fl = n->sub ? FL_SUB : FL_ADD;
        break;
    }
    case I_CSEL: {
        if (rd == ZR) break;
        int c = n->cond, alt = n->sk;
        if (c >= 14) { int a = use(j, n->rn), d = copy(j, a, rd, 1, 0); if (!w) mov_rr(j, d, a, 0); def(j, rd, d, !w); break; }
        if (n->rn == ZR && n->rm == ZR && alt == 1) {          /* cset */
            int cc = cc_sel(j, c), d = fresh(j, rd); setcc_r(j, cc ^ 1, d); rm_r(j, 0, 0, 0x0FB6, d, d, 1); def(j, rd, d, 1); break;
        }
        int a = use(j, n->rn), b = use(j, n->rm), d;
        if (alt == 0) {
            int cc = cc_sel(j, c);
            if (!over(j, b, rd) && over(j, a, rd) && a != b) { d = copy(j, a, rd, w, 0); rm_r(j, 0, w, 0x0F40 | (cc ^ 1), d, b, 0); }
            else { d = copy(j, b, rd, w, a != b ? 1u << a : 0); rm_r(j, 0, w, 0x0F40 | cc, d, a == b ? d : a, 0); }
            def(j, rd, d, !w); break;                          /* (cmov r32 zero-extends whether it moves or not) */
        }
        d = copy(j, b, rd, w, 1u << a);                        /* (none of these touches the flags) */
        if (alt == 1) lea(j, d, M(d, 1), w);
        else { unary(j, 2, d, w); if (alt == 3) lea(j, d, M(d, 1), w); }
        int cc = cc_sel(j, c);
        rm_r(j, 0, w, 0x0F40 | cc, d, a, 0); def(j, rd, d, !w); break;
    }
    case I_REV: {
        if (rd == ZR) break;
        int d = copy(j, use(j, n->rn), rd, w, 0);
        if (w || d >> 3) b1(j, 0x40 | (w ? 8 : 0) | (d >> 3 & 1));
        b1(j, 0x0F); b1(j, 0xC8 | (d & 7)); loses(j, d); def(j, rd, d, !w); break;
    }
    case I_SHV: {                                              /* the count's low bits, as x86 takes it */
        static const u8 op[4] = {SHL, SHR, SAR, ROR};
        if (rd == ZR) break;
        if (isk(j, n->rm, &k)) { int d = copy(j, use(j, n->rn), rd, w, 0); clob(j); sh_ri(j, op[n->sk], d, (int)(k & (w ? 63 : 31)), w); if (!w && !(k & 31)) mov_rr(j, d, d, 0); def(j, rd, d, !w); break; }
        int a = use(j, n->rn), b = use(j, n->rm), d;
        clob(j);
        if (b != RCX) {
            if (a == RCX) { int t = alloc(j, 0); mov_rr(j, t, a, 1); a = t; }
            if (j->hm[RCX]) { evict(j, RCX); }
            mov_rr(j, RCX, b, 0); j->lock |= 1u << RCX;
        }
        if (over(j, a, rd) && a != RCX && a != b) { take(j, a); d = a; }
        else { d = alloc(j, wants_cs(j, rd)); mov_rr(j, d, a, w); }
        rm_r(j, 0, w, 0xD3, op[n->sk], d, 0); if (!w) mov_rr(j, d, d, 0);   /* (a 32-bit shift by 0 leaves the top half) */
        def(j, rd, d, !w); break;
    }
    case I_LD: {
        Mem m = addr(j, n);
        if (rd == ZR) { writeback(j, n); break; }              /* (nothing is read, as the C path's /O2 drops it) */
        if (n->mode) {
            int d = fresh(j, rd); load(j, d, m, n->sz, n->sgn, n->to64); writeback(j, n);
            if (rd == n->rn) break;                            /* (the access, then the base: the base's value stays) */
            def(j, rd, d, !n->sgn ? n->sz < 3 : !n->to64); break;
        }
        int d = -1;
        if (over(j, m.b, rd)) { take(j, m.b); d = m.b; } else d = fresh(j, rd);
        load(j, d, m, n->sz, n->sgn, n->to64); def(j, rd, d, !n->sgn ? n->sz < 3 : !n->to64); break;
    }
    case I_ST: {
        Mem m = addr(j, n);
        if (n->mode == 1) m.d = 0;
        j->at_ = m;
        st_val(j, rd, m, n->sz); writeback(j, n); break;
    }
    case I_LDP: {
        int b = use(j, n->rn); Mem m = M(b, n->mode == 1 ? 0 : n->imm), m2 = m; m2.d += 1 << n->sz;
        int d1 = rd == ZR ? -1 : fresh(j, rd), d2;
        if (d1 >= 0) load(j, d1, m, n->sz, n->sgn, 1);
        d2 = n->ra == ZR ? -1 : fresh(j, n->ra);
        if (d2 >= 0) load(j, d2, m2, n->sz, n->sgn, 1);
        /* (lift: first, second, then the base) */
        if (n->mode && !(n->rn == rd || n->rn == n->ra)) { writeback(j, n); }
        if (d1 >= 0) def(j, rd, d1, !n->sgn && n->sz < 3);
        if (d2 >= 0) def(j, n->ra, d2, !n->sgn && n->sz < 3);
        if (n->mode && (n->rn == rd || n->rn == n->ra)) { int d = alloc(j, 0); lea(j, d, M(b, n->imm), 1); def(j, n->rn, d, 0); }
        break;
    }
    case I_STP: {
        int b = use(j, n->rn); Mem m = M(b, n->mode == 1 ? 0 : n->imm), m2 = m; m2.d += 1 << n->sz;
        st_val(j, rd, m, n->sz); st_val(j, n->ra, m2, n->sz); writeback(j, n); break;
    }
    case I_LDAR: { int b = use(j, n->rn), d = fresh(j, rd); load(j, d, M(b, 0), n->sz, 0, 0); def(j, rd, d, n->sz < 3); break; }
    case I_STLR: {                                             /* a sequentially consistent store: xchg */
        int b = use(j, n->rn), v = use(j, rd), t = alloc(j, 0); mov_rr(j, t, v, 1);
        rm_m(j, n->sz == 1 ? 0x66 : 0, n->sz == 3, n->sz ? 0x87 : 0x86, t, M(b, 0), 1); break;
    }
    case I_VLD: case I_VST: case I_VLDP: case I_VSTP: {
        Mem m; int pair = n->op == I_VLDP || n->op == I_VSTP, ld = n->op == I_VLD || n->op == I_VLDP;
        if (pair) { int b = use(j, n->rn); m = M(b, n->mode == 1 ? 0 : n->imm); } else m = addr(j, n);
        j->at_ = m;
        for (int q = 0; q <= pair; q++) {
            int v = q ? n->ra : rd; Mem a = m; if (q) a.d += 1 << n->sz;
            if (ld) {
                int x = vfind(j, v); if (x < 0) x = valloc(j, -1, -1);
                if (n->sz == 4) rm_m(j, 0, 0, 0x0F10, x, a, 0);
                else if (n->sz == 3) rm_m(j, 0xF3, 0, 0x0F7E, x, a, 0);          /* movq xmm, m64 */
                else if (n->sz == 2) rm_m(j, 0xF3, 0, 0x0F10, x, a, 0);          /* movss xmm, m32 */
                else { int t = alloc(j, 0); load(j, t, a, n->sz, 0, 0); rm_r(j, 0x66, 0, 0x0F6E, x, t, 0); }
                vdef(j, v, x);
            } else {
                int x = vuse(j, v, -1);
                if (n->sz == 4) rm_m(j, 0, 0, 0x0F11, x, a, 0);
                else if (n->sz == 3) rm_m(j, 0x66, 0, 0x0FD6, x, a, 0);          /* movq m64, xmm */
                else if (n->sz == 2) rm_m(j, 0xF3, 0, 0x0F11, x, a, 0);
                else { int t = alloc(j, 0); rm_r(j, 0x66, 0, 0x0F7E, x, t, 0); store(j, a, t, n->sz); }
            }
        }
        writeback(j, n); break;
    }
    case I_VCONST: {
        int x = vfind(j, rd); if (x < 0) x = valloc(j, -1, -1);
        if (!n->imm) rm_r(j, 0, 0, 0x0F57, x, x, 0);
        else { int t = alloc(j, 0); mov_ri(j, t, (u64)n->imm); rm_r(j, 0x66, (u64)n->imm >> 32 != 0, 0x0F6E, x, t, 0); }
        vdef(j, rd, x); break;
    }
    case I_VFROMG: {
        int x = vfind(j, rd); if (x < 0) x = valloc(j, -1, -1);
        if (isk(j, n->rn, &k) && !k) rm_r(j, 0, 0, 0x0F57, x, x, 0);
        else rm_r(j, 0x66, n->sz == 3, 0x0F6E, x, use(j, n->rn), 0);
        vdef(j, rd, x); break;
    }
    case I_GFROMV: { if (rd == ZR) break; int x = vuse(j, n->rn, -1), d = fresh(j, rd); rm_r(j, 0x66, n->sz == 3, 0x0F7E, x, d, 0); def(j, rd, d, n->sz == 2); break; }
    case I_VMOV: { if (rd == n->rn) break; int s = vuse(j, n->rn, -1), x = vfind(j, rd); if (x < 0) x = valloc(j, s, -1); rm_r(j, 0, 0, 0x0F28, x, s, 0); vdef(j, rd, x); break; }
    case I_VDUPS: {                                            /* the lane, zeros above */
        int s = vuse(j, n->rn, -1), x = vfind(j, rd); if (x < 0) x = valloc(j, s, -1);
        if (n->sz == 3) { if (n->ra) { if (x != s) rm_r(j, 0, 0, 0x0F28, x, s, 0); rm_r(j, 0x66, 0, 0x0F73, 3, x, 0); b1(j, 8); } else rm_r(j, 0xF3, 0, 0x0F7E, x, s, 0); }   /* psrldq 8 / movq */
        else { rm_r(j, 0x66, 0, 0x0F3A21, x, s, 0); b1(j, n->ra << 6 | 0xE); }                                                              /* insertps x[0] = s[ra], the rest 0 */
        vdef(j, rd, x); break;
    }
    case I_VINS: {
        int s = vuse(j, n->rn, -1), x = vuse(j, rd, s);
        if (n->sz == 2) { rm_r(j, 0x66, 0, 0x0F3A21, x, s, 0); b1(j, n->ra << 6 | n->sa << 4); }
        else { rm_r(j, 0x66, 0, 0x0FC6, x, s, 0);              /* shufpd: d0 from x, d1 from s: only for sa 1; for sa 0 the other way round, below */
            if (n->sa) b1(j, n->ra << 1);
            else { j->n -= (x >> 3 || s >> 3) ? 5 : 4; rm_r(j, n->ra ? 0 : 0xF2, 0, n->ra ? 0x0F12 : 0x0F10, x, s, 0); } }   /* movhlps x.d0 = s.d1 / movsd x.d0 = s.d0 */
        vdef(j, rd, x); break;
    }
    case I_LXR: {
        int a = use(j, n->rn), d = fresh(j, rd);
        store(j, M(RSP, j->fb + 0x10), a, 3); load(j, d, M(a, 0), n->sz, 0, 0); store(j, M(RSP, j->fb + 0x18), d, 3);
        def(j, rd, d, n->sz < 3); break;
    }
    case I_SXR: {                                              /* rm = !(rn is the monitor's address && cas(it, the value read, rd)) */
        clob(j);
        evict(j, RAX); j->lock |= 1u << RAX;
        if (j->creg == RAX) die(j, "rax");
        int a = use(j, n->rn), v = use(j, rd), d = alloc(j, 0);
        load(j, RAX, M(RSP, j->fb + 0x18), 3, 0, 0);
        rm_m(j, 0, 1, 0x3B, a, M(RSP, j->fb + 0x10), 0);               /* cmp a, [monitor] */
        b1(j, 0x75); u32 at = j->n; b1(j, 0);
        b1(j, 0xF0); rm_m(j, n->sz == 1 ? 0x66 : 0, n->sz == 3, n->sz ? 0x0FB1 : 0x0FB0, v, M(a, 0), n->sz == 0);
        j->t[at] = (u8)(j->n - at - 1);
        setcc_r(j, NE_, d); rm_r(j, 0, 0, 0x0FB6, d, d, 1); store_imm(j, M(RSP, j->fb + 0x10), 0, 3);
        def(j, n->rm, d, 1); break;
    }
    case I_FARITH: {
        int a = vkeep(j, n->rn), b = vkeep(j, n->rm), d = vtemp(j), p = n->sz == 3 ? 0xF2 : 0xF3, u = n->sz == 3 ? 0x66 : 0;
        clob(j);
        if (n->sk == F_SQRT) { rm_r(j, 0, 0, 0x0F57, d, d, 0); rm_r(j, p, 0, 0x0F51, d, a, 0); }
        else { low(j, d, a, n->sz); rm_r(j, p, 0, 0x0F00 | n->sk, d, b, 0); }
        rm_r(j, u, 0, 0x0F2E, d, d, 0); again(j, P_, d);
        vdef(j, rd, d); break;
    }
    case I_VARITH: {
        int half = !n->mode, u = n->sz == 3 ? 0x66 : 0, a = vkeep(j, n->rn), b = vkeep(j, n->rm), d, t;
        clob(j);
        if (n->sa != 255) { t = vtemp(j); rm_r(j, 0x66, 0, 0x0F70, t, b, 0); b1(j, n->sa * 0x55); vfree(j, b); b = t; }   /* pshufd */
        if (n->sk == F_MLA || n->sk == F_MLS) {
            int o = vkeep(j, rd); d = vtemp(j); movaps(j, d, o);
            /* vfmadd231ps / pd d, a, b; vfnmadd231 for fmls */
            b1(j, 0xC4); b1(j, 0xE0 | 2); b1(j, (n->sz == 3 ? 0x80 : 0) | (~a & 15) << 3 | 1); b1(j, n->sk == F_MLA ? 0xB8 : 0xBC); b1(j, 0xC0 | d << 3 | b); wrote_x(j, d);
        } else { d = vtemp(j); movaps(j, d, a); rm_r(j, u, 0, 0x0F00 | n->sk, d, b, 0); }
        if (half) rm_r(j, 0xF3, 0, 0x0F7E, d, d, 0);           /* (the upper half: zero, whatever its lanes were) */
        vfree(j, a); vfree(j, b);
        t = valloc(j, d, -1); movaps(j, t, d); rm_r(j, u, 0, 0x0FC2, t, d, 0); b1(j, 3);   /* cmpunordps / pd */
        int g = alloc(j, 0); rm_r(j, u, 0, 0x0F50, g, t, 0); test_rr(j, g, g, 0); again(j, NE_, d);
        vdef(j, rd, d); break;
    }
    case I_FCMP: {
        j->s.fl = FL_SLOT;
        if (put_off(j, j->i)) { j->fcmp = (i32)j->i; break; }
        u64 need = j->lnow & FLAGS;
        if (!need) break;
        ucomi(j, n, 1);
        if (need & FN) setcc_m(j, A_, slot(j, 0));
        if (need & FC) setcc_m(j, BE_, slot(j, 2));
        if (need & FV) setcc_m(j, P_, slot(j, 3));
        if (need & FZ) { int t = alloc(j, 0); setcc_m(j, E_, slot(j, 1)); setcc_r(j, NP_, t); rm_m(j, 0, 0, 0x20, t, slot(j, 1), 1); }
        break;
    }
    case I_FCSEL: {
        if (n->cond >= 14) { int a = vkeep(j, n->rn), d = vtemp(j); low(j, d, a, n->sz); vdef(j, rd, d); break; }
        if (j->fcmp >= 0) {                                    /* a mask of the comparison */
            static const struct { u8 imm, swap; } how[14] = {{0, 0}, {4, 0}, {5, 0}, {1, 0}, {1, 0}, {5, 0}, {3, 0}, {7, 0},
                                                             {6, 0}, {2, 0}, {2, 1}, {6, 1}, {1, 1}, {5, 1}};
            const Ins *q = &j->ins[j->fcmp]; int swap = how[n->cond].swap, x, y, t, m; j->fcmp = -1;
            x = vkeep(j, q->rn);
            if (q->mode) { y = vtemp(j); rm_r(j, 0, 0, 0x0F57, y, y, 0); } else y = vkeep(j, q->rm);
            t = vtemp(j); low(j, t, swap ? y : x, q->sz);
            rm_r(j, q->sz == 3 ? 0xF2 : 0xF3, 0, 0x0FC2, t, swap ? x : y, 0); b1(j, how[n->cond].imm);
            j->vlock = 1u << t;
            if (q->sz != n->sz) rm_r(j, 0x66, 0, 0x0F70, t, t, 0), b1(j, 0x50);   /* (a mask of the other width: spread the low word) */
            int a = vkeep(j, n->rn), d = vtemp(j); low(j, d, a, n->sz); vfree(j, a);
            rm_r(j, 0, 0, 0x0F54, d, t, 0);                    /* andps */
            int b = vkeep(j, n->rm); m = vtemp(j); low(j, m, b, n->sz);
            rm_r(j, 0, 0, 0x0F55, t, m, 0); rm_r(j, 0, 0, 0x0F56, d, t, 0);   /* andnps, orps */
            vdef(j, rd, d); break;
        }
        int a = vkeep(j, n->rn), b = vkeep(j, n->rm), d = vtemp(j), cc = cc_of(j, n->cond);
        low(j, d, a, n->sz);
        b1(j, 0x70 | cc); u32 at = j->n; b1(j, 0);
        low(j, d, b, n->sz); j->t[at] = (u8)(j->n - at - 1);
        vdef(j, rd, d); break;
    }
    case I_FMOVS: { int a = vkeep(j, n->rn), d = vtemp(j); low(j, d, a, n->sz); vdef(j, rd, d); break; }
    case I_FABS: case I_FNEG: {
        int a = vkeep(j, n->rn), d = vtemp(j), t = vtemp(j);
        low(j, d, a, n->sz);
        rm_r(j, 0x66, 0, 0x0F76, t, t, 0);                     /* ones, shifted to the sign bit (left) or to all but it (right) */
        if (n->op == I_FABS) { rm_r(j, 0x66, 0, 0x0F73, 2, t, 0); b1(j, n->sz == 3 ? 1 : 33); rm_r(j, 0, 0, 0x0F54, d, t, 0); }
        else { rm_r(j, 0x66, 0, 0x0F73, 6, t, 0); b1(j, 63); if (n->sz == 2) { rm_r(j, 0x66, 0, 0x0F73, 2, t, 0); b1(j, 32); }
               rm_r(j, 0xF3, 0, 0x0F7E, t, t, 0); rm_r(j, 0, 0, 0x0F57, d, t, 0); }
        vdef(j, rd, d); break;
    }
    case I_SCVTF: {
        int d = vtemp(j), a = use(j, n->rn), wide = n->sf;
        if (!n->sf && !n->sgn) { if (!(n->rn == ZR || j->s.zx >> n->rn & 1)) { int t = alloc(j, 0); mov_rr(j, t, a, 0); a = t; } wide = 1; }
        rm_r(j, 0, 0, 0x0F57, d, d, 0); rm_r(j, n->sz == 3 ? 0xF2 : 0xF3, wide, 0x0F2A, d, a, 0);
        vdef(j, rd, d); break;
    }
    case I_VLOGIC: {                                           /* sk: and bic orr orn, eor bsl bit bif */
        int a = vkeep(j, n->rn), b = vkeep(j, n->rm), d = vtemp(j);
        if (n->sk >= 5) {                                      /* o ^ ((o ^ x) & mask) */
            int o = vkeep(j, rd), base = n->sk == 5 ? b : o, x = a, mask = n->sk == 5 ? o : b;
            movaps(j, d, base); rm_r(j, 0, 0, 0x0F57, d, x, 0);
            if (n->sk == 7) { int t = vtemp(j); movaps(j, t, mask); rm_r(j, 0, 0, 0x0F55, t, d, 0); movaps(j, d, t); }
            else rm_r(j, 0, 0, 0x0F54, d, mask, 0);
            rm_r(j, 0, 0, 0x0F57, d, base, 0);
        } else if (n->sk == 1) { movaps(j, d, b); rm_r(j, 0, 0, 0x0F55, d, a, 0); }   /* andnps */
        else if (n->sk == 3) { rm_r(j, 0x66, 0, 0x0F76, d, d, 0); rm_r(j, 0, 0, 0x0F57, d, b, 0); rm_r(j, 0, 0, 0x0F56, d, a, 0); }
        else { movaps(j, d, a); rm_r(j, 0, 0, n->sk == 0 ? 0x0F54 : n->sk == 2 ? 0x0F56 : 0x0F57, d, b, 0); }
        if (!n->mode) rm_r(j, 0xF3, 0, 0x0F7E, d, d, 0);
        vdef(j, rd, d); break;
    }
    case I_VEXT: {
        int a = vkeep(j, n->rn), b = vkeep(j, n->rm), d = vtemp(j);
        if (n->mode) { movaps(j, d, b); rm_r(j, 0x66, 0, 0x0F3A0F, d, a, 0); b1(j, n->sa); }   /* palignr */
        else { movaps(j, d, a); rm_r(j, 0x66, 0, 0x0F6C, d, b, 0); rm_r(j, 0x66, 0, 0x0F73, 3, d, 0); b1(j, n->sa); rm_r(j, 0xF3, 0, 0x0F7E, d, d, 0); }
        vdef(j, rd, d); break;
    }
    case I_VDUP: {
        int a = vkeep(j, n->rn), d = vtemp(j);
        rm_r(j, 0x66, 0, 0x0F70, d, a, 0); b1(j, n->sz == 2 ? n->sa * 0x55 : n->sa ? 0xEE : 0x44);
        if (!n->mode) rm_r(j, 0xF3, 0, 0x0F7E, d, d, 0);
        vdef(j, rd, d); break;
    }
    case I_VDUPG: {
        int a = use(j, n->rn), d = vtemp(j);
        rm_r(j, 0x66, n->sz == 3, 0x0F6E, d, a, 0); rm_r(j, 0x66, 0, 0x0F70, d, d, 0); b1(j, n->sz == 2 ? 0 : 0x44);
        if (!n->mode) rm_r(j, 0xF3, 0, 0x0F7E, d, d, 0);
        vdef(j, rd, d); break;
    }
    case I_VCVT: { int a = vkeep(j, n->rn), d = vtemp(j); rm_r(j, 0, 0, 0x0F5B, d, a, 0); vdef(j, rd, d); break; }   /* cvtdq2ps */
    case I_VNOT: {                                             /* not, fneg .4s, fabs .4s */
        int a = vkeep(j, n->rn), d = vtemp(j);
        rm_r(j, 0x66, 0, 0x0F76, d, d, 0);
        if (n->sk) { rm_r(j, 0x66, 0, 0x0F72, n->sk == 1 ? 6 : 2, d, 0); b1(j, n->sk == 1 ? 31 : 1); }
        rm_r(j, 0, 0, n->sk == 2 ? 0x0F54 : 0x0F57, d, a, 0);
        vdef(j, rd, d); break;
    }
    case I_BL: case I_BLR: case I_SVC: do_call(j, n, pc); break;
    case I_FENCE: b1(j, 0x0F); b1(j, 0xAE); b1(j, 0xF0); break;
    case I_CLREX: store_imm(j, M(RSP, j->fb + 0x10), 0, 3); break;
    case I_HELP: {
        const Word *q = word_info(j->in, n->w); char s[64];
        vflush(j); clob(j);
        if ((n->use | n->def) & FLAGS) flags_load(j, (j->lb | n->use) & FLAGS);
        flush(j, (u32)(n->use | 0));
        for (int h = 0; h < 16; h++) if (SCRATCH >> h & 1 && j->hm[h]) evict(j, h);
        wants(j, (u32)n->use, W_HELP);
        mov_rr(j, A0, j->creg, 1); lea(j, A1, M(RSP, j->fb), 1);
        snprintf(s, sizeof s, "ow_%s_%08x", j->in->tag, n->w); call_sym(j, symbol(j, s));
        after_call(j, n->def & GALL); j->in->stats[2]++; (void)q;
        break;
    }
    case I_TRAP: flush(j, ~0u); vflush(j); trap_code(j, j->in->base + pc, -1, n->sk); return 0;
    case I_RET: flush(j, ~0u); vflush(j); flags_out(j); wants(j, ~0u, W_OUT); restore(j); b1(j, 0xC3); gone(j); return 0;
    }
    (void)k2;
    return 1;
}

/* ------------------------------------------------------------------ a function */
static const Tab *tab_at(const In *in, u32 pc) {
    u64 lo = 0, hi = in->ntab;
    while (lo < hi) { u64 m = (lo + hi) / 2; if (in->tab[m].pc < pc) lo = m + 1; else hi = m; }
    return lo < in->ntab && in->tab[lo].pc == pc ? &in->tab[lo] : 0;
}
/* What a jump to the module offset t does here: 0 to a block of the function, 1 a tail call, 2 (into another function's body) a trap */
static int where(J *j, i64 t) {
    if (t >= j->start && t < (i64)j->start + j->size) return 0;
    if (t < 0 || (u64)t >= j->in->img_len) return 1;
    return j->in->entry[t >> 2] & E_ENTRY ? 1 : 2;
}
static int is_branch(int op) { return op == I_B || op == I_BCOND || op == I_CBZ || op == I_TBZ; }

static u32 enter_from(const In *in, u32 pc) { u64 lo = 0, hi = in->nenter; while (lo < hi) { u64 m = (lo + hi) / 2; if (in->enter[m] < pc) lo = m + 1; else hi = m; } return (u32)lo; }
static int analyse(J *j) {
    const In *in = j->in; u32 n = j->nins = j->size / 4;
    if (n > j->cins) { j->cins = n * 2 + 256; free(j->ins); free(j->la); free(j->blk_of); j->ins = malloc(j->cins * sizeof(Ins)); j->la = malloc(j->cins * 8); j->blk_of = malloc((j->cins + 1) * 4); if (!j->ins || !j->la || !j->blk_of) abort(); }
    memset(j->blk_of, 0, (n + 1) * 4);
    j->has_ex = 0;
    j->blk_of[0] = 1;
    int calls = 0, need_frame = 0, shifts = 0, nans = 0;
    for (u32 i = 0; i < n; i++) {
        u32 pc = j->start + 4 * i, w; memcpy(&w, in->img + pc, 4);
        Ins *q = &j->ins[i]; FOR(j, FOR_DECODE, i); decode(in, pc, w, q);
        if (q->op == I_HELP) {
            const Word *x = word_info(in, w);
            if (!x || x->kind == 2) return 0;
            if (x->kind == 1) { q->op = I_TRAP; q->sk = 0; }
            else { q->use = x->use | (u64)x->fuse << 32; q->def = x->def | (u64)x->fdef << 32; if (x->ex) j->has_ex = 1; }
        }
        if (is_branch(q->op) && where(j, q->imm) == 2) { q->op = I_TRAP; q->sk = 0; q->use = q->def = 0; }
        if (q->op == I_BL && q->imm >= 0 && (u64)q->imm < in->img_len && in->entry[q->imm >> 2] & E_SETJMP) return 0;
        if (in->xfer && (is_branch(q->op) || q->op == I_BL) && (q->imm < 0 || (u64)q->imm >= in->img_len)) return 0;   /* (no flags cross there) */
        if (is_branch(q->op) && where(j, q->imm) == 0) j->blk_of[(q->imm - j->start) / 4] = 1;
        if (q->op == I_BR) {
            const Tab *t = tab_at(in, pc);
            if (t && !t->n) { q->op = I_TRAP; q->sk = 5; }
            else if (t) {
                q->mode = 1;
                for (u32 k = 0; k < t->n; k++) j->blk_of[(in->targets[t->first + k] - j->start) / 4] = 1;
                if ((u64)in->targets[t->first + t->n - 1] - in->targets[t->first] > 1u << 24) return 0;
            } else {
                u32 w0, w1; q->mode = 0;
                if (i == 3 && n == 4 && q->rn == 17) { memcpy(&w0, in->img + j->start, 4); memcpy(&w1, in->img + j->start + 4, 4); if ((w0 & 0x9F00001F) == 0x90000010 && (w1 & 0xFFC003FF) == 0xF9400211) q->sk = 1; }
            }
            need_frame = 1;
        }
        if (q->op == I_BL || q->op == I_BLR || q->op == I_SVC) {
            calls = 1; const Pad *p = pad_at(j, pc);
            if (p) { if (p->lp < j->start || p->lp >= j->start + j->size) return 0; j->blk_of[(p->lp - j->start) / 4] = 1; }
        }
        if (q->op == I_HELP) calls = 1;
        if (q->op == I_LXR || q->op == I_SXR) j->has_ex = need_frame = 1;
        if (q->op == I_FARITH || q->op == I_VARITH) nans = 1;
        if (q->op == I_TRAP || q->op == I_CLREX) need_frame = 1;
        if (q->op == I_SHV) shifts = 1;
        if (is_branch(q->op) && where(j, q->imm) == 1 && (q->imm < 0 || (u64)q->imm >= in->img_len)) need_frame = 1;
        int ends = is_branch(q->op) || q->op == I_BR || q->op == I_RET || q->op == I_TRAP;
        if (ends && i + 1 < n) j->blk_of[i + 1] = 1;
    }
    FOR(j, FOR_FUNCTION, 0);
    u32 e0 = 0, e1 = 0;                                       /* (a test's: enter[e0..e1) are this function's) */
    if (in->nenter) {
        e0 = enter_from(in, j->start);
        for (e1 = e0; e1 < in->nenter && in->enter[e1] < j->start + j->size; e1++) j->blk_of[(in->enter[e1] - j->start) / 4] = 1;
    }
    /* blocks */
    j->nb = 0;
    for (u32 i = 0; i < n; i++) if (j->blk_of[i]) {
        GROW(j->b, j->nb, j->cb, 1);
        if (j->nb) j->b[j->nb - 1].end = i;
        Blk *b = &j->b[j->nb]; memset(b, 0, sizeof *b); b->first = i; b->at = -1; j->blk_of[i] = ++j->nb;
    }
    j->b[j->nb - 1].end = n;
#define BLOCK(off) (j->blk_of[((off) - j->start) / 4] - 1)
    /* reachable blocks and their ways in */
    u32 *work = malloc((j->nb + 1) * 4), nw = 0; work[nw++] = 0; j->b[0].reach = 1; j->b[0].npred = 1; j->b[0].fixed = 1;
#define GO(x) do { u32 x_ = (x); j->b[x_].npred++; if (!j->b[x_].reach) { j->b[x_].reach = 1; work[nw++] = x_; } } while (0)
    for (u32 k = e0; k < e1; k++) { u32 t = BLOCK(in->enter[k]); j->b[t].fixed = 2; GO(t); }
    while (nw) {
        u32 b = work[--nw]; Blk *q = &j->b[b]; Ins *l = &j->ins[q->end - 1];
        for (u32 i = q->first; i < q->end; i++) if (j->ins[i].op == I_BL || j->ins[i].op == I_BLR) {
            const Pad *p = pad_at(j, j->start + 4 * i); if (p) { u32 t = BLOCK(p->lp); j->b[t].fixed = 2; j->b[t].pad = 1; GO(t); }
        }
        if (is_branch(l->op) && where(j, l->imm) == 0) GO(BLOCK((u32)l->imm));
        if (l->op == I_BR && l->mode) { const Tab *t = tab_at(in, j->start + 4 * (q->end - 1)); for (u32 k = 0; k < t->n; k++) { u32 x = BLOCK(in->targets[t->first + k]); j->b[x].npred++; if (!j->b[x].fixed) j->b[x].fixed = 1; if (!j->b[x].reach) { j->b[x].reach = 1; work[nw++] = x; } } }
        if (l->op != I_B && l->op != I_BR && l->op != I_RET && l->op != I_TRAP && b + 1 < j->nb) GO(b + 1);
    }
    free(work);
    if (in->reach) for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) memset(in->reach + j->start / 4 + j->b[b].first, 1, j->b[b].end - j->b[b].first);
    /* loops: a jump back makes its target a head; the loop, all up to the last such jump */
    int loops = 0;
    for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) {
        Ins *l = &j->ins[j->b[b].end - 1];
        if (is_branch(l->op) && where(j, l->imm) == 0) { u32 t = BLOCK((u32)l->imm); if (t <= b) { j->b[t].loop = 1; j->b[t].loop_end = (i32)j->b[b].end; loops = 1; } }
    }
    /* what is live: at a call what the callee may read, at the ways out everything */
    for (u32 b = 0; b < j->nb; b++) {
        Blk *q = &j->b[b]; q->use = q->def = q->in = 0;
        if (!q->reach) continue;
        for (u32 i = q->first; i < q->end; i++) {
            Ins *l = &j->ins[i];
            if (l->op == I_BL || l->op == I_BLR || l->op == I_SVC) {
                const Pad *p = pad_at(j, j->start + 4 * i);
                int ex = in->xfer || in->entry[j->start >> 2] & E_EXACT_CALLER || (l->op == I_BL && l->imm >= 0 && (u64)l->imm < in->img_len && in->entry[l->imm >> 2] & E_EXACT);
                l->use |= p || ex ? GALL : CALLMEM; if (l->op != I_SVC) l->use &= ~(1ull << 30);
                if (l->op == I_BLR) l->use |= bit(l->rn);
                l->def = ex ? GALL : CALLER;
                if (in->xfer && l->op != I_SVC) l->use |= FLAGS, l->def |= FLAGS;
            } else if (l->op == I_RET || l->op == I_TRAP || (l->op == I_BR && !l->mode)) l->use |= in->xfer && l->op != I_TRAP && !(l->op == I_BR && l->sk) ? GALL | FLAGS : GALL;
            else if (is_branch(l->op) && where(j, l->imm) == 1) l->use |= in->xfer ? GALL | FLAGS : GALL;
        }
        if (q->end == n && !(j->ins[n - 1].op == I_B || j->ins[n - 1].op == I_BR || j->ins[n - 1].op == I_RET || j->ins[n - 1].op == I_TRAP)) q->in = GALL;   /* (runs off the end: below) */
        for (u32 i = q->end; i-- > q->first;) { Ins *l = &j->ins[i]; q->use = (q->use & ~l->def) | l->use; q->def |= l->def; }
    }
#define OUT(b, o) do { Blk *q_ = &j->b[b]; Ins *l_ = &j->ins[q_->end - 1]; o = 0; \
        if (is_branch(l_->op) && where(j, l_->imm) == 0) o |= j->b[BLOCK((u32)l_->imm)].in; \
        if (l_->op == I_BR && l_->mode) { const Tab *t_ = tab_at(in, j->start + 4 * (q_->end - 1)); for (u32 k_ = 0; k_ < t_->n; k_++) o |= j->b[BLOCK(in->targets[t_->first + k_])].in; } \
        if (l_->op != I_B && l_->op != I_BR && l_->op != I_RET && l_->op != I_TRAP) { if ((b) + 1 < j->nb) o |= j->b[(b) + 1].in; else o |= in->xfer ? GALL | FLAGS : GALL; } } while (0)
    for (u32 b = 0; b < j->nb; b++) j->b[b].in = 0;
    for (int again = 1; again;) {
        again = 0;
        for (u32 b = j->nb; b-- > 0;) {
            if (!j->b[b].reach) continue;
            u64 o; OUT(b, o);
            u64 in_ = j->b[b].use | (o & ~j->b[b].def);
            if (in_ != j->b[b].in) { j->b[b].in = in_; again = 1; }
        }
    }
    for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) {
        if (j->b[b].pad && j->b[b].in & FLAGS) return 0;   /* (flags read behind a landing pad: nothing the game's compiler writes) */
        u64 o; OUT(b, o);
        for (u32 i = j->b[b].end; i-- > j->b[b].first;) { j->la[i] = o; o = (o & ~j->ins[i].def) | j->ins[i].use; }
    }
    /* a plugin's: which blocks FPSR holds the flags at, on every way in */
    if (in->xfer) {
        for (u32 b = 0; b < j->nb; b++) j->b[b].fctx = j->b[b].reach && j->b[b].fixed != 2;
        for (int again = 1; again;) {
            again = 0;
#define MEET(x) do { Blk *t_ = &j->b[x]; if (!now && t_->fctx) { t_->fctx = 0; again = 1; } } while (0)
            for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) {
                int now = j->b[b].fctx; Ins *l = &j->ins[j->b[b].end - 1];
                for (u32 i = j->b[b].first; i < j->b[b].end; i++) if (j->ins[i].def & FLAGS) now = j->ins[i].op == I_BL || j->ins[i].op == I_BLR;
                if (is_branch(l->op) && where(j, l->imm) == 0) MEET(BLOCK((u32)l->imm));
                if (l->op == I_BR && l->mode) { const Tab *t = tab_at(in, j->start + 4 * (j->b[b].end - 1)); for (u32 k = 0; k < t->n; k++) MEET(BLOCK(in->targets[t->first + k])); }
                if (l->op != I_B && l->op != I_BR && l->op != I_RET && l->op != I_TRAP && b + 1 < j->nb) MEET(b + 1);
            }
#undef MEET
        }
    }
    /* registers and frame */
    u64 used = 0;
    for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) for (u32 i = j->b[b].first; i < j->b[b].end; i++) {
        Ins *l = &j->ins[i];
        if (l->op == I_BL || l->op == I_BLR || l->op == I_SVC) used |= l->op == I_BLR ? bit(l->rn) : 0;
        else if (l->op == I_RET || l->op == I_TRAP || l->op == I_BR || is_branch(l->op)) used |= bit(l->rn) & (l->op == I_CBZ || l->op == I_TBZ || l->op == I_BR ? ~0ull : 0);
        else used |= l->use | l->def;
    }
    used &= GALL;
    int last = j->ins[n - 1].op; if (!(last == I_B || last == I_BR || last == I_RET || last == I_TRAP) && !(j->start + j->size < in->img_len && in->entry[(j->start + j->size) >> 2] & E_ENTRY)) need_frame = 1;
frame:
    j->framed = calls || need_frame;
    j->creg = j->framed || (shifts && A0 == RCX) ? RBX : A0;   /* (a shift's count is in cl) */
    const u8 *order = CSO[SYSV];
    int np = __builtin_popcountll(used & PERSIST), nn = __builtin_popcountll(used & ~PERSIST), kept = calls && !in->xfer, want = kept ? np : 0, scr = (j->creg == A0 ? 6 : 7) + (SYSV ? 2 : 0);
    if ((loops || n > 100) && nn + (kept ? 0 : np) > scr - 2) want += nn + (kept ? 0 : np) - (scr - 2);
    if (want > NCS) want = NCS;
    j->cs = 0; for (int k = 0; k < want; k++) j->cs |= 1u << order[k];
    j->nsave = (u8)(want + (j->creg == RBX));
    if (nans && !j->framed && j->nsave) { need_frame = 1; goto frame; }   /* (its helper calls: of a leaf's own, only if it saves nothing) */
    j->avail = (SCRATCH | j->cs) & ~(1u << j->creg);
    j->fb = SYSV ? 0 : 0x20;
    if (j->framed) { j->frame = j->fb + (j->nsave & 1 ? 0x30 : 0x38); j->slots = j->fb; }
    else { j->frame = 0; j->slots = SYSV ? (u32)-16 : 8 + 8 * j->nsave; }   /* (a leaf: the flags' slots in the caller's home space, or in the red zone) */
    return 1;
}

/* ------------------------------------------------------------------ write marks (In.marks: SSBU_STORE_MARKS) */
/* Rollback saves only what was written since the last save, and the game's code says itself where that is: a byte is set
   for each 256-byte block of guest memory, at ((address >> 8) + MARK_AT), after the stores (runtime/recomp.h rt_mark: the
   same in the C path). A mark at an address stands for the bytes from there to 128 further on, over the end of its block
   too, so one at the lowest address does for all stores of a basic block within that reach of each other: from the same
   base register, with no call between them. None for a store to the stack pointer plus a constant: rollback compares the
   stacks' pages in use whole. (After Dragoon's marks, github.com/AlephZeroChill/Dragoon docs/x64.md, copyright 2026 AlephZeroChill, MIT license: the idea,
   not its code.) */
#define MARK_AT (-0x50000000)
#define MARK_LOW 0x6000000000ull                              /* what the table covers: from here to 0x8000000000 */
#define MARK_REACH 128
/* A store the plan handles by its base and a constant: its base, first byte and size */
static int plain_store(const Ins *n, i64 *d, int *size) {
    if (n->op == I_ST || n->op == I_VST) { if (n->reg_off || n->mode == 9) return 0; *size = 1 << n->sz; }
    else if (n->op == I_STP || n->op == I_VSTP) *size = 2 << n->sz;
    else if (n->op == I_STLR || n->op == I_SXR) { *d = 0; *size = 1 << n->sz; return 1; }
    else return 0;
    *d = n->mode == 1 ? 0 : n->imm;
    return 1;
}
/* The registers that hold the stack pointer plus a constant after n, of those that did before it (bit 31: always). A call's
   def: what its callee may change (analyse), in a plugin all of them. */
static u32 on_stack(const Ins *n, u32 m) {
    if (n->op == I_ADDI && n->sf && n->rn < 32 && m >> n->rn & 1) return m | (n->rd < 31 ? 1u << n->rd : 0);
    if (n->mode && n->mode != 9 && (n->op == I_ST || n->op == I_VST || n->op == I_STP || n->op == I_VSTP || n->op == I_LD || n->op == I_VLD || n->op == I_LDP || n->op == I_VLDP)) {
        u32 d = (u32)n->def & ~(1u << n->rn);                  /* (the base written back is still base + constant) */
        if ((n->op == I_LD && n->rd == n->rn) || (n->op == I_LDP && (n->rd == n->rn || n->ra == n->rn))) d |= 1u << n->rn;
        return (m & ~d) | 1u << 31;
    }
    return (m & ~(u32)n->def) | 1u << 31;
}
static int by_place(const void *a, const void *b) { const Mark *p = a, *q = b; return p->at < q->at ? -1 : p->at > q->at; }
static int plan_marks(J *j) {
    typedef struct { u32 rn, age, last; i64 lo, hi, cum; } Group;
    u32 *in_ = malloc(j->nb * 4); if (!in_) abort();
    j->nmk = j->mk_next = 0;
    for (u32 b = 0; b < j->nb; b++) in_[b] = j->b[b].fixed == 2 || !b ? 1u << 31 : ~0u;
    for (int again = 1; again;) {
        again = 0;
#define MEET(x) do { u32 t_ = (x), v_ = in_[t_] & m; if (v_ != in_[t_]) { in_[t_] = v_; again = 1; } } while (0)
        for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) {
            u32 m = in_[b]; Ins *l = &j->ins[j->b[b].end - 1];
            for (u32 i = j->b[b].first; i < j->b[b].end; i++) m = on_stack(&j->ins[i], m);
            if (is_branch(l->op) && where(j, l->imm) == 0) MEET(BLOCK((u32)l->imm));
            if (l->op == I_BR && l->mode) { const Tab *t = tab_at(j->in, j->start + 4 * (j->b[b].end - 1)); for (u32 k = 0; k < t->n; k++) MEET(BLOCK(j->in->targets[t->first + k])); }
            if (l->op != I_B && l->op != I_BR && l->op != I_RET && l->op != I_TRAP && b + 1 < j->nb) MEET(b + 1);
        }
#undef MEET
    }
    int ok = 1;
    for (u32 b = 0; b < j->nb; b++) if (j->b[b].reach) {
        Group g[16]; int ng = 0; u32 m = in_[b], age[32] = {0}, from = j->nmk; i64 cum[32] = {0};   /* cum: what was added to the register since age[] last went up */
        for (u32 i = j->b[b].first; i < j->b[b].end; i++) {
            Ins *n = &j->ins[i]; i64 d; int size, k = -1;
            if (plain_store(n, &d, &size) && n->rn < 32 && !(m >> n->rn & 1)) {
                i64 lo = cum[n->rn] + d, hi = lo + size;
                for (int q = 0; q < ng && k < 0; q++) if (g[q].rn == n->rn && g[q].age == age[n->rn]) {
                    i64 a = g[q].lo < lo ? g[q].lo : lo, z = g[q].hi > hi ? g[q].hi : hi;
                    if (z - a <= MARK_REACH) k = q, g[q].lo = a, g[q].hi = z;
                }
                if (k < 0) {
                    if (ng == 16) {                            /* (the oldest is done) */
                        GROW(j->mk, j->nmk, j->cmk, 1); Mark w = {g[0].last, (u8)g[0].rn, (i32)(g[0].lo - g[0].cum)}; j->mk[j->nmk++] = w;
                        memmove(g, g + 1, sizeof g - sizeof *g); ng = 15;
                    }
                    k = ng++; g[k].rn = n->rn; g[k].age = age[n->rn]; g[k].lo = lo; g[k].hi = hi;
                }
                if (n->op == I_SXR && n->rm == n->rn) ok = 0;  /* (the address is gone after it) */
            }
            m = on_stack(n, m);
            int back = n->mode && n->mode != 9 && (n->op == I_ST || n->op == I_VST || n->op == I_STP || n->op == I_VSTP || ((n->op == I_LD || n->op == I_VLD || n->op == I_LDP || n->op == I_VLDP) && !(n->op == I_LD && n->rd == n->rn) && !(n->op == I_LDP && (n->rd == n->rn || n->ra == n->rn))));
            if (is_call(n->op)) { for (int r = 0; r < 32; r++) age[r]++, cum[r] = 0; }
            else for (u32 w = (u32)n->def; w; w &= w - 1) {
                int r = __builtin_ctz(w);
                if (r == n->rn && back) cum[r] += n->imm;
                else if (n->op == I_ADDI && n->sf && n->rn == r) cum[r] += n->sub ? -n->imm : n->imm;
                else age[r]++, cum[r] = 0;
            }
            if (k >= 0) g[k].last = i, g[k].cum = cum[g[k].rn];
        }
        for (int q = 0; q < ng; q++) { GROW(j->mk, j->nmk, j->cmk, 1); Mark w = {g[q].last, (u8)g[q].rn, (i32)(g[q].lo - g[q].cum)}; j->mk[j->nmk++] = w; }
        qsort(j->mk + from, j->nmk - from, sizeof(Mark), by_place);
    }
    free(in_);
    return ok;
}
static void mark(J *j, Mem m) {
    j->in->stats[7]++;
    if (!EFLAGS_FREE(j) && !(j->lnow & FLAGS)) j->s.fl = FL_SLOT;
    int t = alloc(j, 0);
    lea(j, t, m, 1);
    if (!EFLAGS_FREE(j) && j->in->isa >= 2) {                  /* the flags are needed: a shift that leaves them, shrx t, t, c */
        int c = alloc(j, 0); mov_ri(j, c, 8);
        b1(j, 0xC4); b1(j, (t >> 3 ? 0 : 0x80) | 0x40 | (t >> 3 ? 0 : 0x20) | 2); b1(j, 0x80 | (~c & 15) << 3 | 3); b1(j, 0xF7); b1(j, 0xC0 | (t & 7) << 3 | (t & 7)); loses(j, t);
    } else { clob(j); sh_ri(j, SHR, t, 8, 1); }
    store_imm(j, M(t, MARK_AT), 1, 0);
}
static void mark_known(J *j, u64 a) {                          /* an address known now: mov byte [disp32], 1 */
    if (a - MARK_LOW >= 0x2000000000ull) return;              /* (nothing the guest can write to) */
    j->in->stats[7]++;
    b1(j, 0xC6); b1(j, 4); b1(j, 0x25); b4(j, (u32)((a >> 8) + (u64)(i64)MARK_AT)); b1(j, 1);
}
static u32 marks_in(const J *j, const Blk *b) {               /* (measuring: how many the block's code sets) */
    u32 n = 0;
    for (u32 k = 0; k < j->nmk; k++) n += j->mk[k].at >= b->first && j->mk[k].at < b->end;
    for (u32 i = b->first; i < b->end; i++) { const Ins *q = &j->ins[i]; n += (q->op == I_ST || q->op == I_VST) && (q->reg_off || q->mode == 9); }
    return n;
}
/* After the instruction i: the marks of the groups that end with it, or of a store the plan leaves alone. */
static void marks_after(J *j, u32 i) {
    const Ins *n = &j->ins[i]; u64 k;
    if ((n->op == I_ST || n->op == I_VST) && (n->reg_off || n->mode == 9)) {
        if (n->mode == 9) { mark_known(j, (u64)n->imm); return; }
        j->lock = 1u << j->at_.b | (j->at_.x >= 0 ? 1u << j->at_.x : 0); mark(j, j->at_); return;
    }
    while (j->mk_next < j->nmk && j->mk[j->mk_next].at < i) j->mk_next++;
    for (; j->mk_next < j->nmk && j->mk[j->mk_next].at == i; j->mk_next++) {
        const Mark *q = &j->mk[j->mk_next]; j->lock = 0;
        if (isk(j, q->rn, &k)) mark_known(j, k + (u64)(i64)q->d);
        else mark(j, M(use(j, q->rn), q->d));
    }
}

static u32 unwind_info(J *j) {
    const u8 *order = CSO[SYSV];
    int fr = j->frame ? j->frame & 8 ? 2 : 1 : 0;
    if (!j->nsc && j->creg == RBX && j->plain_unwind[__builtin_popcount(j->cs)][fr]) return j->plain_unwind[__builtin_popcount(j->cs)][fr] - 1;
    u8 c[64]; int nc = 0, at = 0; u8 off[12]; int regs[12], nr = 0;
    if (j->creg == RBX) { at += 1; off[nr] = (u8)at; regs[nr++] = RBX; }
    for (int k = 0; k < NCS; k++) if (j->cs >> order[k] & 1) { at += order[k] >> 3 ? 2 : 1; off[nr] = (u8)at; regs[nr++] = order[k]; }
    if (j->frame) { at += 4; c[nc++] = (u8)at; c[nc++] = (u8)(2 | (j->frame / 8 - 1) << 4); }   /* UWOP_ALLOC_SMALL */
    for (int k = nr - 1; k >= 0; k--) { c[nc++] = off[k]; c[nc++] = (u8)(regs[k] << 4); }        /* UWOP_PUSH_NONVOL */
    int codes = nc / 2; if (codes & 1) { c[nc++] = 0; c[nc++] = 0; }
    GROW(j->u, j->un, j->ucap, (u32)(4 + nc + 8 + 16 * j->nsc));
    u32 start = j->un; u8 *p = j->u + j->un;
    p[0] = (u8)(1 | (j->nsc ? 3 << 3 : 0)); p[1] = (u8)at; p[2] = (u8)codes; p[3] = 0; memcpy(p + 4, c, (size_t)nc); j->un += 4 + (u32)nc;
    if (!j->nsc && j->creg == RBX) j->plain_unwind[__builtin_popcount(j->cs)][fr] = start + 1;
    return start;
}
static void urel(J *j, u32 at, u32 sym) { GROW(j->urel, j->nurel, j->curel, 1); j->urel[j->nurel].at = at; j->urel[j->nurel].sym = sym; j->urel[j->nurel++].type = 3; }

/* (ELF) .eh_frame, in j->u: a CIE for the functions with a pad table and one for the rest, an FDE for every function (one
   without, and a backtrace ends there), right at every instruction, the ways out too. */
static const u8 DW[16] = {0, 2, 1, 3, 7, 6, 4, 5, 8, 9, 10, 11, 12, 13, 14, 15};   /* DWARF's numbers of the host registers */
static void u1(J *j, u32 v) { GROW(j->u, j->un, j->ucap, 1); j->u[j->un++] = (u8)v; }
static void u4(J *j, u32 v) { GROW(j->u, j->un, j->ucap, 4); memcpy(j->u + j->un, &v, 4); j->un += 4; }
static void uref(J *j, u32 sym, u32 add) { GROW(j->urel, j->nurel, j->curel, 1); j->urel[j->nurel].at = j->un; j->urel[j->nurel].sym = sym; j->urel[j->nurel++].type = 2; u4(j, add); }
static u32 fde_len(J *j) { u32 at = j->un; u4(j, 0); return at; }
static void fde_end(J *j, u32 at) { while ((j->un - at) & 7) u1(j, 0); u32 v = j->un - at - 4; memcpy(j->u + at, &v, 4); }
static u32 fde_pc;                                            /* (the function's offset the program written so far has come to) */
static void fde_to(J *j, u32 pc) {
    u32 d = pc - fde_pc; fde_pc = pc;
    if (!d) return;
    if (d < 64) u1(j, 0x40 | d); else if (d < 256) { u1(j, 2); u1(j, d); } else if (d < 65536) { u1(j, 3); u1(j, d & 0xFF); u1(j, d >> 8); } else { u1(j, 4); u4(j, d); }
}
static void fde_at(J *j, u32 pc, u32 cfa) { fde_to(j, pc); u1(j, 0x0E); u1(j, cfa); }   /* from there CFA = rsp + cfa (< 128) */
static u32 fde_begin(J *j, u32 begin, u32 end, int pads, u32 lsda) {
    u32 text = symbol(j, "$text"); j->sym[text].sect = 1;
    if (!j->cie[pads]) {
        char name[64]; u32 at = fde_len(j); u4(j, 0); u1(j, 1);
        u1(j, 'z'); if (pads) u1(j, 'P'), u1(j, 'L'); u1(j, 'R'); u1(j, 0);
        u1(j, 1); u1(j, 0x78); u1(j, 16);                     /* code by 1, data by -8, the return address' column */
        if (pads) { u1(j, 7); u1(j, 0x1B); snprintf(name, sizeof name, "occ_%s_personality", j->in->tag); uref(j, symbol(j, name), 0); u1(j, 0x1B); } else u1(j, 1);
        u1(j, 0x1B);                                          /* (pointers: 32 bits from where they stand) */
        u1(j, 0x0C); u1(j, 7); u1(j, 8); u1(j, 0x90); u1(j, 1);   /* CFA = rsp + 8, the return address at CFA - 8 */
        fde_end(j, at); j->cie[pads] = at + 1;
    }
    u32 at = fde_len(j); u4(j, j->un - (j->cie[pads] - 1));
    uref(j, text, begin); u4(j, end - begin);
    if (pads) { u32 s = symbol(j, "$pads"); j->sym[s].sect = 5; u1(j, 4); uref(j, s, lsda); } else u1(j, 0);
    fde_pc = 0;
    return at;
}
static void frame_info(J *j, u32 begin, u32 end, u32 lsda) {
    const u8 *order = CSO[SYSV]; u32 at = 0, cfa = 8, r = fde_begin(j, begin, end, j->nsc != 0, lsda);
    if (j->creg == RBX) { at += 1; cfa += 8; fde_at(j, at, cfa); u1(j, 0x80 | DW[RBX]); u1(j, cfa / 8); }
    for (int k = 0; k < NCS; k++) if (j->cs >> order[k] & 1) { at += order[k] >> 3 ? 2 : 1; cfa += 8; fde_at(j, at, cfa); u1(j, 0x80 | DW[order[k]]); u1(j, cfa / 8); }
    if (j->frame) { at += 4; cfa += j->frame; fde_at(j, at, cfa); }
    for (u32 k = 0; k < j->nex; k++) {
        u32 p = j->ex[k].at - begin, c = cfa, more = j->ex[k].end < end;
        if (more) { fde_to(j, p); u1(j, 0x0A); }              /* remember_state */
        if (j->frame) { p += 4; c -= j->frame; fde_at(j, p, c); }
        for (int q = NCS - 1; q >= 0; q--) if (j->cs >> order[q] & 1) { p += order[q] >> 3 ? 2 : 1; c -= 8; fde_at(j, p, c); }
        if (j->creg == RBX) { p += 1; c -= 8; fde_at(j, p, c); }
        if (more) { fde_to(j, j->ex[k].end - begin); u1(j, 0x0B); }   /* restore_state */
    }
    fde_end(j, r);
}

static int function(J *j, Fn f) {
    In *in = j->in; j->start = f.start; j->size = f.size;
    j->nfix = j->nstub = j->nsc = j->nto = j->ntl = j->nex = 0; j->arena_used = 0; j->fcmp = -1; j->vlock = 0; j->bad = 0;
    if (!analyse(j) || (in->marks && !plan_marks(j))) return 0;
    reserve(j, 256);
    while (j->n & 15) b1(j, 0xCC);
    u32 begin = j->n; const u8 *order = CSO[SYSV];
    if (j->creg == RBX) b1(j, 0x53);
    for (int k = 0; k < NCS; k++) if (j->cs >> order[k] & 1) { if (order[k] >> 3) b1(j, 0x41); b1(j, 0x50 | (order[k] & 7)); }
    if (j->frame) alu_ri(j, SUB, RSP, (i32)j->frame, 1);
    if (j->creg == RBX) mov_rr(j, RBX, A0, 1);
    empty(&j->s); memset(j->hm, 0, sizeof j->hm);
    if (j->framed) {
        int flags = (j->b[0].in & FLAGS) != 0 && !in->xfer;                 /* the statement helpers read the flags' slots as 32-bit words */
        for (u32 i = 0; i < j->nins && !flags; i++) if (j->ins[i].op == I_HELP && j->ins[i].use & FLAGS) flags = 1;
        if (flags) j->s.fs = 15;
        if (flags) { store_imm(j, M(RSP, j->fb), 0, 3); store_imm(j, M(RSP, j->fb + 8), 0, 3); }
        if (j->has_ex) for (int k = 0; k < 3; k++) store_imm(j, M(RSP, j->fb + 0x10 + 8 * k), 0, 3);
    } else if (j->b[0].in & FLAGS && !in->xfer) { j->s.fs = 15; for (int k = 0; k < 4; k++) store_imm(j, slot(j, k), 0, 2); }
    if (in->nenter) {                                         /* a test's: start where the context's `thread` says, its flags from there too */
        u32 e0 = enter_from(in, j->start), k0 = e0;
        if (e0 < in->nenter && in->enter[e0] < j->start + j->size) {
            rm_m(j, 0, 0, 0x83, CMP, M(j->creg, THREAD), 0); b1(j, 0); b1(j, 0x74); u32 skip = j->n; b1(j, 0);
            for (int k = 0; k < 4; k++) store_imm(j, slot(j, k), 0, 2);
            for (int k = 0; k < 4; k++) { rm_m(j, 0, 0, 0x0FBA, 4, M(j->creg, THREAD + 4), 0); b1(j, 31 - k); setcc_m(j, B_, slot(j, k)); }
            b1(j, 0xEB); u32 over_ = j->n; b1(j, 0); j->t[skip] = (u8)(j->n - skip - 1);
            b1(j, 0xE9); u32 on = j->n; b4(j, 0); j->t[over_] = (u8)(j->n - over_ - 1);
            for (; e0 < in->nenter && in->enter[e0] < j->start + j->size; e0++) {
                reserve(j, 64); rm_m(j, 0, 0, 0x81, CMP, M(j->creg, THREAD), 0); b4(j, e0 - k0 + 1); jump(j, E_, BLOCK(in->enter[e0]));
            }
            i32 v = (i32)(j->n - on - 4); memcpy(j->t + on, &v, 4);
        }
    }
    if (in->xfer) j->s.fl = FL_CTX, j->s.fctx = 1;
    j->lb = j->lnow = GALL; j->i = 0;
    /* the first block, when a jump leads back to it: a state of its own */
    if (j->b[0].loop || j->b[0].npred > 1) { j->b[0].fixed = 1; settle(j, 0); conform(j, 0); flags_ok(j, j->b[0].in); arrive(j, 0); contract(j->b[0].st, (u32)j->b[0].in); setstate(j, j->b[0].st); j->s.fs = (u8)(j->b[0].in >> 32 & 15); }
    else { j->b[0].st = newst(j); *j->b[0].st = j->s; }
    if (in->count) { GROW(j->cnt, j->ncnt, j->ccnt, 4); memset(j->cnt + j->ncnt, 0, 32); j->cnt[j->ncnt] = in->base + f.start; j->ncnt += 4; }
    int falls = 1;                                             /* whether the code just emitted runs on into the next block */
    for (u32 b = 0; b < j->nb; b++) {
        Blk *q = &j->b[b];
        if (!q->reach) { falls = 0; continue; }
        reserve(j, 4096);
        j->cur = b; j->i = q->first; j->lock = 0;
        if (b) {
            FOR(j, FOR_NEXT, q->first - 1);
            if (q->fixed == 2) { if (!q->st) { q->st = newst(j); empty(q->st); } }   /* a landing pad: everything in the context */
            if (falls && !(q->npred == 1 && !q->fixed)) {
                j->lb = j->lnow = q->in;
                pend(j, q->in & FLAGS); if (j->s.fl != FL_CTX) j->s.fl = FL_SLOT;
                flags_ok(j, q->in);
                if (!q->st) { q->st = newst(j); join_state(j, b, q->st); }
                conform(j, b); arrive(j, b);
            }
            if (falls && q->npred == 1 && !q->fixed) {}
            else { if (!q->st) { q->st = newst(j); empty(q->st); if (q->loop) { St z; empty(&z); setstate(j, &z); join_state(j, b, q->st); } } if (!q->whole) contract(q->st, (u32)q->in); setstate(j, q->st); if (!q->whole) j->s.fs = (u8)(q->in >> 32 & 15); }
        }
        q->at = (i32)j->n; falls = 1;
        if (in->xfer) { j->s.fctx = q->fctx; if (q->fctx) j->s.fl = FL_CTX; }
        if (in->count) {
            u32 sym = symbol(j, "$cnt"), at = 8 * (j->ncnt - 4); j->sym[sym].sect = 6;
            pend(j, q->in & FLAGS); if (j->s.fl != FL_CTX) j->s.fl = FL_SLOT;
            for (int k = !b ? 1 : 2; k < 3; k++) {             /* add qword [rip + counter], n */
                u32 more = at + 8 * (u32)k; b1(j, 0x48); b1(j, 0x81); b1(j, 5); sym_ref(j, sym, 8); memcpy(j->t + j->n - 4, &more, 4); b4(j, k == 1 ? 1 : q->end - q->first);
            }
            u32 marks = in->marks ? marks_in(j, q) : 0;
            if (marks) { u32 more = at + 24; b1(j, 0x48); b1(j, 0x81); b1(j, 5); sym_ref(j, sym, 8); memcpy(j->t + j->n - 4, &more, 4); b4(j, marks); }
        }
        for (u32 i = q->first; i < q->end; i++) {
            Ins *n = &j->ins[i]; u32 pc = j->start + 4 * i;
            FOR(j, FOR_CODE, i);
            reserve(j, 4096);
            j->i = i; j->lock = j->vlock = 0; j->lnow = j->la[i]; j->lb = (j->la[i] & ~n->def) | n->use;
            in->stats[0]++;
            if (n->op == I_BCOND || n->op == I_CSEL || n->op == I_FCSEL || n->op == I_CCMP || n->op == I_ADC) flags_load(j, (j->lb | n->use) & FLAGS);
            if (n->op != I_BL && n->op != I_BLR && n->op != I_BR && n->op != I_RET && (n->op == I_BCOND || !is_branch(n->op))) flags_ok(j, n->op == I_BCOND ? cond_use(n->cond) : n->use);
            if (is_branch(n->op) || n->op == I_BR) {
                int cc = -1, parity = 0; j->lb |= j->la[i] & FLAGS;
                if (n->op == I_BCOND) cc = j->fcmp >= 0 ? fcc(j, n->cond, &parity) : cc_of(j, n->cond);
                else if (n->op == I_CBZ) {
                    u64 k;
                    clob(j);
                    if (isk(j, n->rn, &k)) { if ((n->sf ? k : (u32)k) != 0 ? !n->sub : n->sub) { cc = -2; } }
                    else if (j->s.h[n->rn] >= 0 || j->lnow >> n->rn & 1) { int h = use(j, n->rn); test_rr(j, h, h, n->sf); cc = n->sub ? NE_ : E_; }
                    else { rm_m(j, 0, n->sf, 0x83, 7, G(j, n->rn), 0); b1(j, 0); cc = n->sub ? NE_ : E_; }
                } else if (n->op == I_TBZ) {
                    u64 k; clob(j);
                    if (isk(j, n->rn, &k)) { if ((k >> n->sa & 1) != n->sub) cc = -2; }
                    else {
                        int h = use(j, n->rn);
                        if (n->sa < 7 || (n->sa == 7)) { if (h == RAX) { b1(j, 0xA8); } else rm_r(j, 0, 0, 0xF6, 0, h, 1); b1(j, 1 << n->sa); cc = n->sub ? NE_ : E_; }
                        else if (n->sa < 31) { rm_r(j, 0, 0, 0xF7, 0, h, 0); b4(j, 1u << n->sa); cc = n->sub ? NE_ : E_; }
                        else { rm_r(j, 0, 1, 0x0FBA, 4, h, 0); b1(j, n->sa); cc = n->sub ? B_ : AE_; }
                    }
                }
                /* registers nobody reads on either way are let go */
                for (int g = 0; g < 32; g++) if (!(j->lnow >> g & 1) && !(n->use >> g & 1)) { unmap(j, g); j->s.dirty &= ~(1u << g); j->s.konst &= ~(1u << g); }
                if (n->op == I_BR) {
                    if (!n->mode) { int h = use(j, n->rn); do_tail(j, 0, h); falls = 0; break; }
                    const Tab *t = tab_at(in, pc); u32 lo = in->targets[t->first], hi = in->targets[t->first + t->n - 1];
                    int h = use(j, n->rn), x = alloc(j, 0), y = alloc(j, 0);
                    clob(j);
                    /* one state for all the targets */
                    St *o = newst(j); u64 live = 0; vflush(j);
                    for (u32 k = 0; k < t->n; k++) { Blk *q_ = &j->b[BLOCK(in->targets[t->first + k])]; live |= q_->in; if (!q_->fctx && q_->in & FLAGS) { flags_load(j, FLAGS); flags_ok(j, q_->in); } }
                    /* (first the constants not in the context yet: writing one may take a register from another value) */
                    for (int again_ = 1; again_;) {
                        again_ = 0;
                        for (u32 m = (u32)live & j->s.dirty; m; m &= m - 1) { int g = __builtin_ctz(m); if (j->s.h[g] < 0 && j->s.dirty >> g & 1) { put(j, g); again_ = 1; } }
                    }
                    empty(o); u32 taken = 0;
                    for (u32 m = (u32)live; m; m &= m - 1) {
                        int g = __builtin_ctz(m), r = j->s.h[g];
                        if (r >= 0 && !(taken >> r & 1)) { o->h[g] = (i8)r; taken |= 1u << r; if (j->s.dirty >> g & 1) o->dirty |= 1u << g; }
                        else if (j->s.dirty >> g & 1) put(j, g);
                    }
                    contract(o, 0); memcpy(o->th, j->s.th, sizeof o->th); o->tc = j->s.tc; o->vc = j->s.vc;
                    mov_ri(j, x, in->base + lo); mov_rr(j, y, h, 1); alu_rr(j, SUB, y, x, 1);
                    alu_ri(j, CMP, y, (i32)(hi - lo), 1);
                    u32 mx = j->nstub; GROW(j->stub, j->nstub, j->cstub, 1); j->stub[j->nstub].target = ~0u; j->stub[j->nstub].at = h; { St *c = newst(j); *c = j->s; j->stub[j->nstub++].s = c; }
                    jump(j, A_, 1u << 31 | mx);
                    rm_r(j, 0, 0, 0xF6, 0, y, 1); b1(j, 3); jump(j, NE_, 1u << 31 | mx);
                    b1(j, 0x48 | (x >> 3 & 1) << 2); b1(j, 0x8D); b1(j, 5 | (x & 7) << 3); u32 rip = j->n; b4(j, 0);   /* lea x, [rip + table] */
                    { Mem m = {(i8)x, (i8)y, 0, 0}; rm_m(j, 0, 1, 0x63, y, m, 0); }
                    alu_rr(j, ADD, y, x, 1); rm_r(j, 0, 0, 0xFF, 4, y, 0);
                    while (j->n & 3 && !j->bad) b1(j, 0xCC);
                    { u32 v = j->n - rip - 4; memcpy(j->t + rip, &v, 4); }
                    u32 cnt = (hi - lo) / 4 + 1, base = j->n; reserve(j, 4 * cnt + 4096);
                    GROW(j->to, j->nto, j->cto, 1); GROW(j->tl, j->ntl, j->ctl, cnt);
                    j->to[j->nto].at = base; j->to[j->nto].first = j->ntl; j->to[j->nto++].n = cnt;
                    for (u32 k = 0; k < cnt; k++) j->tl[j->ntl + k] = 1u << 31 | mx;
                    St keep = j->s; setstate(j, o);
                    for (u32 k = 0; k < t->n; k++) {
                        u32 tb = BLOCK(in->targets[t->first + k]), go = tb; Blk *tq = &j->b[tb];
                        if (tq->fixed == 2 && !tq->st) { tq->st = newst(j); empty(tq->st); }
                        if (!tq->st) { if (tq->loop) { tq->st = newst(j); join_state(j, tb, tq->st); } else tq->st = o; }
                        if (tq->st != o && !same(j, o, tb)) { GROW(j->stub, j->nstub, j->cstub, 1); St *c = newst(j); *c = *o; j->stub[j->nstub].s = c; j->stub[j->nstub].target = tb; go = 1u << 31 | j->nstub++; }
                        else arrive(j, tb);
                        j->tl[j->ntl + (in->targets[t->first + k] - lo) / 4] = go;
                    }
                    j->ntl += cnt; j->n += 4 * cnt; setstate(j, &keep);
                    falls = 0; break;
                }
                int out = where(j, n->imm);
                if (cc == -2) break;                           /* (a constant: never taken) */
                if (n->op == I_B || cc == -1) {
                    if (out) do_tail(j, n->imm, -1);
                    else {
                        u32 t = BLOCK((u32)n->imm);
                        if (t == b + 1) break;                 /* (to the block that follows: run into it) */
                        edge(j, t, -1);
                    }
                    falls = 0; break;
                }
                u32 skip = 0;                                  /* (an fcmp's eq: not when unordered; its ne: also then) */
                if (parity && cc == E_) { b1(j, 0x7A); skip = j->n; b1(j, 0); }
                for (int k = parity && cc == NE_ ? 0 : 1; k < 2; k++) {
                    int c1 = k ? cc : P_;
                    if (out) {                                 /* a conditional tail call: out of line */
                        GROW(j->stub, j->nstub, j->cstub, 1); St *c = newst(j); *c = j->s;
                        j->stub[j->nstub].s = c; j->stub[j->nstub].target = ~1u; j->stub[j->nstub].at = (i32)i; jump(j, c1, 1u << 31 | j->nstub++);
                    } else edge(j, BLOCK((u32)n->imm), c1);
                }
                if (skip) j->t[skip] = (u8)(j->n - skip - 1);
                break;
            }
            if (n->op == I_TRAP && n->sk == 5) { flush(j, ~0u); vflush(j); static const char why[] = "jump table could not be resolved statically";
                if (!j->str_at[5]) { GROW(j->r, j->rn, j->rcap, sizeof why); memcpy(j->r + j->rn, why, sizeof why); u32 s = symbol(j, "$why5"); j->sym[s].sect = 2; j->sym[s].value = j->rn; j->str_at[5] = s + 1; j->rn += sizeof why; }
                mov_ri(j, A1, in->base + pc); mov_rr(j, A0, j->creg, 1); rip_sym(j, 0x8D, A2, j->str_at[5] - 1, 0); call_sym(j, symbol(j, "rt_trap")); b1(j, 0xCC); falls = 0; break; }
            falls = insn(j, n, pc);
            if (!falls) break;
            if (in->marks) marks_after(j, i);
            if (n->def & FLAGS && n->op != I_BL && n->op != I_BLR) j->s.fs = n->op == I_HELP ? (u8)(j->s.fs | n->def >> 32 & 15) : j->s.fl == FL_SLOT && j->fcmp < 0 ? (u8)(j->la[i] >> 32 & 15) : 0;
            if (in->xfer && (n->op == I_BL || n->op == I_BLR)) j->s.fs = 0;
            if (in->xfer && n->def & FLAGS) j->s.fctx = n->op == I_BL || n->op == I_BLR;
            for (u32 m = (u32)~j->lnow; m; m &= m - 1) { int g = __builtin_ctz(m); if (j->s.h[g] >= 0) unmap(j, g); }
            j->s.dirty &= (u32)j->lnow; j->s.konst &= (u32)j->lnow;
            if (!(j->lnow & FLAGS)) j->s.fl = FL_SLOT;
        }
    }
    FOR(j, FOR_NEXT, j->nins - 1);
    if (falls) {                                               /* the last instruction runs on: into the next function, or nowhere */
        u32 end = j->start + j->size; j->lock = 0; j->lb = j->lnow = GALL; j->i = j->nins - 1;
        reserve(j, 4096);
        if (end < in->img_len && in->entry[end >> 2] & E_ENTRY) do_tail(j, end, -1);
        else { flush(j, ~0u); vflush(j); trap_code(j, in->base + end, -1, 4); }
    }
    if (in->elf) for (u32 k = 0; k < j->nsc; k++) {            /* an exception comes here with itself in rax: it ends, and on at the pad */
        if (k && j->sc[k - 1].lp == j->sc[k].lp) { j->sc[k].land = j->sc[k - 1].land; continue; }
        GROW(j->stub, j->nstub, j->cstub, 1); memset(&j->stub[j->nstub], 0, sizeof(Stub));
        j->stub[j->nstub].target = ~3u; j->stub[j->nstub].at = (i32)BLOCK(j->sc[k].lp); j->sc[k].land = j->nstub++;
    }
    for (u32 k = 0; k < j->nstub; k++) if (j->stub[k].target != ~2u && j->stub[k].target != ~3u) {
        FOR(j, FOR_STUB, k);
        Stub st = j->stub[k]; reserve(j, 4096); j->vlock = 0;
        j->stub[k].at = (i32)j->n; setstate(j, st.s); j->lock = 0; j->lb = j->lnow = GALL; j->i = j->nins - 1; j->cur = j->nb - 1;
        if (j->s.fl != FL_CTX && !(in->xfer && st.target == ~1u)) j->s.fl = FL_SLOT;   /* (a plugin's tail call writes them out from where they are) */
        if (st.target == ~0u) { j->lock = 1u << st.at; flush(j, ~0u); vflush(j); trap_code(j, 0, st.at, 3); }
        else if (st.target == ~1u) { j->i = (u32)st.at; do_tail(j, j->ins[st.at].imm, -1); }
        else { conform(j, st.target); arrive(j, st.target); jump(j, -1, st.target); }
    }
    /* the calls for NaN results (again()). In a leaf they are functions of their own to the unwinder: jumped into with
       the leaf's stack as it was at its entry, they make a frame, call, take it down and jump back */
    u32 leaf_end = j->framed ? 0 : j->n;
    for (u32 k = 0; k < j->nstub; k++) if (j->stub[k].target == ~2u) {
        FOR(j, FOR_STUB, k);
        Stub st = j->stub[k]; char name[64]; reserve(j, 4096);
        j->stub[k].at = (i32)j->n; setstate(j, st.s);
        if (!j->framed) alu_ri(j, SUB, RSP, 0x28, 1);
        for (int x = 0; x < 6; x++) if (j->s.xv[x] >= 0) vput(j, x);
        for (int h = 0; h < 16; h++) if (SCRATCH >> h & 1) for (u32 m = j->hm[h]; m; m &= m - 1) { int g = __builtin_ctz(m); if (j->s.dirty >> g & 1) store(j, G(j, g), h, 3); }
        u32 own = SYSV ? 0 : 0x20;                             /* (a leaf's context pointer: below its flags' slots, which are above the 0x28 bytes or in their last 16) */
        if (j->creg == A0) store(j, M(RSP, own), A0, 3); else mov_rr(j, A0, j->creg, 1);
        mov_ri(j, A1, j->ins[st.at].w);
        if (j->s.vc != ~0u) WRONG(W_HELP);                       /* (it reads its operands in the context) */
        snprintf(name, sizeof name, "occ_%s_fp", in->tag); call_sym(j, symbol(j, name));
        if (j->creg == A0) load(j, A0, M(RSP, own), 3, 0, 0);
        for (int h = 0; h < 16; h++) if (SCRATCH >> h & 1 && j->hm[h]) {
            int g = __builtin_ctz(j->hm[h]);
            if (!(j->la[st.at] >> g & 1)) j->s.tc |= 1u << g;  /* (for the check: nobody needs it any more) */
            load(j, h, G(j, g), 3, 0, 0);
        }
        for (int x = 0; x < 6; x++) if (st.s->xv[x] >= 0 && x != st.x) rm_m(j, 0, 0, 0x0F28, x, M(j->creg, VOFF(st.s->xv[x])), 0);
        rm_m(j, 0, 0, 0x0F28, st.x, M(j->creg, VOFF(j->ins[st.at].rd)), 0);
        if (!j->framed) alu_ri(j, ADD, RSP, 0x28, 1);
        b1(j, 0xE9); { i32 v = (i32)st.back - (i32)j->n - 4; b4(j, (u32)v); }
        if (!j->framed && in->elf) {
            u32 r = fde_begin(j, (u32)j->stub[k].at, j->n, 0, 0);
            fde_at(j, 4, 8 + 0x28); fde_at(j, j->n - 5 - (u32)j->stub[k].at, 8); fde_end(j, r);
        } else if (!j->framed) {
            if (!j->stub_unwind) { static const u8 ui[8] = {1, 4, 1, 0, 4, 0x42, 0, 0}; GROW(j->u, j->un, j->ucap, 8); memcpy(j->u + j->un, ui, 8); j->stub_unwind = j->un + 1; j->un += 8; }
            GROW(j->pd, j->npd, j->cpd, 1); j->pd[j->npd].begin = (u32)j->stub[k].at; j->pd[j->npd].end = j->n; j->pd[j->npd++].unwind = j->stub_unwind - 1;
        }
    }
    for (u32 k = 0; k < j->nstub; k++) if (j->stub[k].target == ~3u) {                /* (last: what is before them is what the convention makes in a Windows object too) */
        char name[64]; u32 t = (u32)j->stub[k].at; reserve(j, 64);
        j->stub[k].at = (i32)j->n; mov_rr(j, RDI, RAX, 1);
        snprintf(name, sizeof name, "occ_%s_caught", in->tag); call_sym(j, symbol(j, name)); jump(j, -1, t);
    }
    FOR(j, FOR_FUNCTION, 0);
    for (u32 k = 0; k < j->nfix; k++) {
        u32 t = j->fix[k].target; i32 to = t >> 31 ? j->stub[t & 0x7FFFFFFF].at : j->b[t].at;
        if (to < 0) die(j, "a jump to a block that was not written");
        i32 v = to - (i32)j->fix[k].at - 4; memcpy(j->t + j->fix[k].at, &v, 4);
    }
    for (u32 k = 0; k < j->nto; k++) for (u32 e = 0; e < j->to[k].n; e++) {
        u32 t = j->tl[j->to[k].first + e]; i32 v = (t >> 31 ? j->stub[t & 0x7FFFFFFF].at : j->b[t].at) - (i32)j->to[k].at; memcpy(j->t + j->to[k].at + 4 * e, &v, 4);
    }
    u32 end = leaf_end ? leaf_end : j->n;
    /* unwind data; the landing pads' scope table and filters: LONG filter(EXCEPTION_POINTERS *, frame) { return rt_eh_filter(ep, sp, lp); } */
    if (in->elf) {
        u32 at = 0;
        if (j->nsc) {
            while (j->nlp & 7) { GROW(j->lp, j->nlp, j->clp, 1); j->lp[j->nlp++] = 0; }
            at = j->nlp; GROW(j->lp, j->nlp, j->clp, 8 + 24 * j->nsc);
            u32 head[2] = {j->nsc, j->fb + 0x28}; memcpy(j->lp + j->nlp, head, 8); j->nlp += 8;
            for (u32 k = 0; k < j->nsc; k++) {
                Scope *s = &j->sc[k]; u64 lp = in->base + s->lp;
                u32 rec[4] = {s->begin - begin, s->end - begin, (u32)j->stub[s->land].at - begin, s->any};
                memcpy(j->lp + j->nlp, rec, 16); memcpy(j->lp + j->nlp + 16, &lp, 8); j->nlp += 24;
            }
        }
        frame_info(j, begin, end, at);
    } else if (j->nsave || j->frame) {
        u32 ui = unwind_info(j);
        if (j->nsc) {
            u32 text = symbol(j, "$text"); j->sym[text].sect = 1;
            GROW(j->u, j->un, j->ucap, 8 + 16 * j->nsc);
            urel(j, j->un, symbol(j, "__C_specific_handler")); memset(j->u + j->un, 0, 4); memcpy(j->u + j->un + 4, &j->nsc, 4); j->un += 8;
            u32 last_lp = ~0u, last_any = 0, at = 0;
            for (u32 k = 0; k < j->nsc; k++) {
                Scope *s = &j->sc[k]; reserve(j, 64);
                if (s->lp != last_lp || s->any != last_any) {
                    /* (one filter for neighbouring calls with the same pad) */
                    at = j->n; last_lp = s->lp; last_any = s->any;
                    if (s->any) mov_ri(j, RDX, ~0ull); else load(j, RDX, M(RDX, j->fb + 0x28), 3, 0, 0);   /* (Windows' own call: its convention) */
                    mov_ri(j, R8, in->base + s->lp); jmp_sym(j, symbol(j, "rt_eh_filter"));
                }
                u32 rec[4] = {s->begin, s->end, at, (u32)j->b[BLOCK(s->lp)].at};
                memcpy(j->u + j->un, rec, 16); for (int q = 0; q < 4; q++) urel(j, j->un + 4 * (u32)q, text); j->un += 16;
            }
        }
        GROW(j->pd, j->npd, j->cpd, 1); j->pd[j->npd].begin = begin; j->pd[j->npd].end = end; j->pd[j->npd++].unwind = ui;
    }
    u32 s = fsym(j, in->open ? "g_" : "f_", in->base + f.start); j->sym[s].sect = 1; j->sym[s].value = begin; j->sym[s].size = end - begin;
    in->stats[1] += j->n - begin;
    return 1;
}

/* ------------------------------------------------------------------ the object file */
static void put_relocs(FILE *f, const Rel *r, u32 n) {
    u8 e[10]; u16 t;
    if (n > 0xFFFE) { u32 c = n + 1, z = 0; t = 0; memcpy(e, &c, 4); memcpy(e + 4, &z, 4); memcpy(e + 8, &t, 2); fwrite(e, 1, 10, f); }
    for (u32 k = 0; k < n; k++) { memcpy(e, &r[k].at, 4); memcpy(e + 4, &r[k].sym, 4); memcpy(e + 8, &r[k].type, 2); fwrite(e, 1, 10, f); }
}
static int write_elf(J *j, FILE *f) {
    enum { TEXT = 1, RODATA, BSS, EH, PADS, CNT, RTEXT, REH, STACK, SYMS, STRS, NAMES, NSEC };
    static const char names[] = "\0.text\0.rodata\0.bss\0.eh_frame\0.rodata.occ_pads\0.occcnt\0.rela.text\0.rela.eh_frame\0.note.GNU-stack\0.symtab\0.strtab\0.shstrtab";
    typedef struct { u32 name, type; u64 flags, addr, off, size; u32 link, info; u64 align, ent; } Shdr;
    typedef struct { u32 name; u8 info, other; u16 sect; u64 value, size; } Sym;
    typedef struct { u64 at, info; i64 add; } Rela;
    /* symbols: this object's own ($...) first, as ELF wants them; the others hidden (they are all the game's or its library's) */
    u32 *of = malloc((j->nsym + 1) * 4), n = 1, own, str = 1; Sym *sy = calloc(j->nsym + 1, sizeof *sy); char *st = malloc(j->nnames + 1);
    st[0] = 0; own = 1;
    for (int pass = 0; pass < 2; pass++) {
        if (pass) own = n;
        for (u32 k = 0; k < j->nsym; k++) {
            const char *nm = j->names + j->sym[k].name; size_t len = strlen(nm) + 1; int is = j->sym[k].sect;
            if ((nm[0] != '$') != pass) continue;
            Sym *q = &sy[n]; of[k] = n++; memcpy(st + str, nm, len); q->name = str; str += (u32)len;
            q->info = (u8)(pass << 4 | (is == TEXT && pass ? 2 : 0)); q->other = (u8)(pass ? 2 : 0); q->sect = (u16)is; q->value = j->sym[k].value; q->size = j->sym[k].size;
        }
    }
    /* a reference counts from the end of its 4 bytes (or 4 further on, type 8: an immediate behind it) with what is in them; ELF's from where it stands */
    Rela *rt = malloc((j->nrel + 1) * sizeof *rt), *ru = malloc((j->nurel + 1) * sizeof *ru);
    for (u32 k = 0; k < j->nrel; k++) {
        const Rel *r = &j->rel[k]; i32 add; u8 op = j->t[r->at - 1]; memcpy(&add, j->t + r->at, 4); memset(j->t + r->at, 0, 4);
        rt[k].at = r->at; rt[k].info = (u64)of[r->sym] << 32 | (op == 0xE8 || op == 0xE9 ? 4 : 2); rt[k].add = (i64)add - r->type;
    }
    for (u32 k = 0; k < j->nurel; k++) {
        const Rel *r = &j->urel[k]; i32 add; memcpy(&add, j->u + r->at, 4); memset(j->u + r->at, 0, 4);
        ru[k].at = r->at; ru[k].info = (u64)of[r->sym] << 32 | 2; ru[k].add = add;
    }
    struct { u32 type; u64 flags; const void *data; u64 size; u32 link, info; u64 align, ent; } s[NSEC] = {
        [TEXT] = {1, 6, j->t, j->n, 0, 0, 16, 0}, [RODATA] = {1, 2, j->r, j->rn, 0, 0, 8, 0}, [BSS] = {8, 3, 0, j->dn, 0, 0, 16, 0},
        [EH] = {0x70000001, 2, j->u, j->un, 0, 0, 8, 0}, [PADS] = {1, 2, j->lp, j->nlp, 0, 0, 8, 0}, [CNT] = {1, 3, j->cnt, 8ull * j->ncnt, 0, 0, 16, 0},
        [RTEXT] = {4, 0x40, rt, j->nrel * sizeof *rt, SYMS, TEXT, 8, sizeof *rt}, [REH] = {4, 0x40, ru, j->nurel * sizeof *ru, SYMS, EH, 8, sizeof *ru},
        [STACK] = {1, 0, 0, 0, 0, 0, 1, 0}, [SYMS] = {2, 0, sy, n * sizeof *sy, STRS, own, 8, sizeof *sy}, [STRS] = {3, 0, st, str, 0, 0, 1, 0},
        [NAMES] = {3, 0, names, sizeof names, 0, 0, 1, 0}};
    Shdr h[NSEC]; memset(h, 0, sizeof h);
    u64 at = 64; const char *nm = names;
    for (int k = 1; k < NSEC; k++) {
        nm += strlen(nm) + 1; at = (at + 15) & ~15ull;
        h[k].name = (u32)(nm - names); h[k].type = s[k].type; h[k].flags = s[k].flags; h[k].off = at; h[k].size = s[k].size;
        h[k].link = s[k].link; h[k].info = s[k].info; h[k].align = s[k].align; h[k].ent = s[k].ent;
        if (s[k].type != 8) at += s[k].size;
    }
    at = (at + 15) & ~15ull;
    u8 e[64] = {0x7F, 'E', 'L', 'F', 2, 1, 1}; u16 v2; u32 v4 = 1;
    v2 = 1; memcpy(e + 16, &v2, 2); v2 = 62; memcpy(e + 18, &v2, 2); memcpy(e + 20, &v4, 4); memcpy(e + 40, &at, 8);
    v2 = 64; memcpy(e + 52, &v2, 2); memcpy(e + 58, &v2, 2); v2 = NSEC; memcpy(e + 60, &v2, 2); v2 = NAMES; memcpy(e + 62, &v2, 2);
    fwrite(e, 1, 64, f);
    u64 done = 64; static const u8 zero[16];
    for (int k = 1; k <= NSEC; k++) {
        u64 to = k < NSEC ? h[k].off : at;
        fwrite(zero, 1, (size_t)(to - done), f); done = to;
        if (k < NSEC && s[k].type != 8 && s[k].size) { fwrite(s[k].data, 1, (size_t)s[k].size, f); done += s[k].size; }
    }
    fwrite(h, sizeof *h, NSEC, f);
    free(of); free(sy); free(st); free(rt); free(ru);
    int ok = !ferror(f); return !fclose(f) && ok;
}
static int write_object(J *j) {
    FILE *f = fopen(j->in->path, "wb");
    if (!f) return 0;
    setvbuf(f, 0, _IOFBF, 1 << 20);
    /* calls between functions of this object need no relocation */
    u32 kept = 0, text = 0;
    for (u32 k = 0; k < j->nrel; k++) {
        Rel r = j->rel[k];
        if (r.type == 4 && j->sym[r.sym].sect == 1) { i32 add; memcpy(&add, j->t + r.at, 4); i32 v = (i32)j->sym[r.sym].value + add - (i32)r.at - 4; memcpy(j->t + r.at, &v, 4); }
        else j->rel[kept++] = r;
    }
    j->nrel = kept;
    if (j->in->elf) return write_elf(j, f);
    if (j->npd) { text = symbol(j, "$text"); j->sym[text].sect = 1; }
    u32 xd = 0; if (j->npd) { xd = symbol(j, "$xdata"); j->sym[xd].sect = 4; }
    Rel *pr = malloc((j->npd * 3 + 1) * sizeof(Rel)); u32 npr = 0;
    for (u32 k = 0; k < j->npd; k++) for (int q = 0; q < 3; q++) { pr[npr].at = 12 * k + 4 * (u32)q; pr[npr].sym = q == 2 ? xd : text; pr[npr++].type = 3; }
    while (j->rn & 7) { GROW(j->r, j->rn, j->rcap, 8); j->r[j->rn++] = 0; }
    struct { const char *name; const void *data; u32 size, flags; const Rel *rel; u32 nrel; } s[6] = {
        {".text", j->t, j->n, 0x60500020, j->rel, j->nrel}, {".rdata", j->r, j->rn, 0x40400040, 0, 0}, {".bss", 0, j->dn, 0xC0500080, 0, 0},
        {".xdata", j->u, j->un, 0x40300040, j->urel, j->nurel}, {".pdata", j->pd, 12 * j->npd, 0x40300040, pr, npr},
        {".occcnt", j->cnt, 8 * j->ncnt, 0xC0600040, 0, 0}};
    int ns = j->ncnt ? 6 : 5;
    u8 h[20] = {0}; u32 at = 20 + (u32)ns * 40; u16 v2 = 0x8664; memcpy(h, &v2, 2); v2 = (u16)ns; memcpy(h + 2, &v2, 2);
    u32 symoff = at;
    for (int k = 0; k < ns; k++) symoff += (s[k].data ? s[k].size : 0) + 10 * (s[k].nrel + (s[k].nrel > 0xFFFE));
    memcpy(h + 8, &symoff, 4); memcpy(h + 12, &j->nsym, 4); fwrite(h, 1, 20, f);
    for (int k = 0; k < ns; k++) {
        u8 e[40] = {0}; u32 big = s[k].nrel > 0xFFFE, nr = s[k].nrel + big, fl = s[k].flags | (big ? 0x01000000 : 0);
        memcpy(e, s[k].name, strlen(s[k].name)); memcpy(e + 16, &s[k].size, 4);
        if (s[k].data && s[k].size) memcpy(e + 20, &at, 4);
        at += s[k].data ? s[k].size : 0;
        if (nr) memcpy(e + 24, &at, 4);
        at += 10 * nr; v2 = (u16)(big ? 0xFFFF : nr); memcpy(e + 32, &v2, 2); memcpy(e + 36, &fl, 4); fwrite(e, 1, 40, f);
    }
    for (int k = 0; k < ns; k++) { if (s[k].data && s[k].size) fwrite(s[k].data, 1, s[k].size, f); put_relocs(f, s[k].rel, s[k].nrel); }
    /* symbols: names of up to 8 bytes in place, others in the string table; $... are this object's own */
    u32 str = 4; char *st = malloc(j->nnames + 16);
    for (u32 k = 0; k < j->nsym; k++) {
        const char *nm = j->names + j->sym[k].name; size_t len = strlen(nm); u8 e[18] = {0}; i32 sc = j->sym[k].sect;
        if (len <= 8) memcpy(e, nm, len); else { memcpy(e + 4, &str, 4); memcpy(st + str, nm, len + 1); str += (u32)len + 1; }
        memcpy(e + 8, &j->sym[k].value, 4); v2 = (u16)sc; memcpy(e + 12, &v2, 2);
        v2 = nm[0] != '$' ? 0x20 : 0; memcpy(e + 14, &v2, 2); e[16] = nm[0] == '$' ? 3 : 2;
        fwrite(e, 1, 18, f);
    }
    memcpy(st, &str, 4); fwrite(st, 1, str, f); free(st); free(pr);
    int ok = !ferror(f); return !fclose(f) && ok;
}

/* ------------------------------------------------------------------ entry points */
/* The distinct words of the functions that are not compiled here (occ_opt.py asks the lifter what they are). Returns their number. */
EXPORT u64 occ_scan(const In *in, u32 *out, u64 cap) {
    u32 size = 1 << 16, n = 0, *h = calloc(size, 4); u8 zero = 0;
    for (u64 k = 0; k < in->nfn; k++) for (u32 pc = in->fn[k].start; pc + 4 <= in->fn[k].start + in->fn[k].size; pc += 4) {
        u32 w; Ins q; memcpy(&w, in->img + pc, 4); decode(in, pc, w, &q);
        if (q.op != I_HELP) continue;
        if (!w) { zero = 1; continue; }
        u32 x = w * 2654435761u;
        while (h[x >> 7 & (size - 1)] && h[x >> 7 & (size - 1)] != w) x += 128;
        if (h[x >> 7 & (size - 1)]) continue;
        h[x >> 7 & (size - 1)] = w; if (n < cap) out[n] = w; n++;
        if (n * 2 > size) {
            u32 *o = h, os = size; size *= 4; h = calloc(size, 4);
            for (u32 q2 = 0; q2 < os; q2++) if (o[q2]) { u32 y = o[q2] * 2654435761u; while (h[y >> 7 & (size - 1)]) y += 128; h[y >> 7 & (size - 1)] = o[q2]; }
            free(o);
        }
    }
    free(h); (void)zero;
    return n;
}
/* Compile the functions into one object. Returns how many (in->result says which), or ~0 when it could not be written. */
EXPORT u64 occ_compile(In *in) {
    J *j = calloc(1, sizeof *j); u64 done = 0; j->in = in;
    for (u64 k = 0; k < in->nfn; k++) {
        u32 n = j->n, nrel = j->nrel, un = j->un, nurel = j->nurel, npd = j->npd, ncnt = j->ncnt, nlp = j->nlp; u64 nmissing = in->nmissing;
        in->result[k] = !function(j, in->fn[k]) || j->bad;
        if (j->bad) {                                          /* (as if it had not been written) */
            j->n = n; j->nrel = nrel; j->un = un; j->nurel = nurel; j->npd = npd; j->ncnt = ncnt; j->nlp = nlp; in->nmissing = nmissing;
            for (int a = 0; a < 8; a++) for (int b = 0; b < 3; b++) if (j->plain_unwind[a][b] > un) j->plain_unwind[a][b] = 0;
            if (j->stub_unwind > un) j->stub_unwind = 0;
            for (int a = 0; a < 2; a++) if (j->cie[a] > un) j->cie[a] = 0;
            u32 s = fsym(j, in->open ? "g_" : "f_", in->base + in->fn[k].start); j->sym[s].sect = 0; j->sym[s].value = j->sym[s].size = 0;
            in->stats[4]++;
        }
        done += !in->result[k];
    }
    if (done && !write_object(j)) done = ~0ull;
    for (u32 k = 0; k < j->narena; k++) free(j->arena[k]);
    free(j->arena); free(j->t); free(j->r); free(j->u); free(j->rel); free(j->urel); free(j->pd); free(j->cnt); free(j->names); free(j->sym); free(j->hash);
    free(j->ins); free(j->la); free(j->blk_of); free(j->b); free(j->fix); free(j->stub); free(j->sc); free(j->to); free(j->tl); free(j->lp); free(j->ex); free(j);
    return done;
}
