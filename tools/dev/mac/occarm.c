/* Runs each function twice from the same made-up state: g_ (the lifter's C statements, one after the other, clang -O0) and h_
 * (tools/mac/occ_arm.c's code), and compares everything the game could see. tools/dev/mac/occarm.py builds and reads it.
 *
 * Both are entered at the function's start and at each of its blocks. Every call goes to a stub that digests the context and
 * changes what a callee may change; pages of guest memory appear on demand with contents made from their address and the seed.
 * A run counts as compared only when the function came to its end (return, trap, or an exception that leaves it): then every
 * instruction the C ran is marked. Runs cut short (a wild address, too long, too many calls) are counted apart.
 *
 * In the second program (stops) both stop at the start of the same block, after as many blocks as the run is given: everything
 * still in use there is compared, and the instructions up to it are marked as compared to a stop. */
#include "recomp.h"
#include <setjmp.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/time.h>
#include <sys/ucontext.h>
#include <time.h>

typedef struct { u32 k, at, x, v, fl, ptr, small; } Way;   /* a block: its first instruction (its place among all), the way in (bytes), what is live there,
                                                            * which registers it takes addresses from, and which it adds to them */
typedef struct { u64 addr; GuestFn *g, *h; int careful, exact; u32 bases, first, n, way, nway, site, nsite, nlp; u64 lp[8]; } Row;
extern const Row rows[]; extern const Way ways[]; extern const u32 nrows, ninsns; extern const u64 IMG_BASE; extern const char *IMG_PATH;
extern const u64 exacts[]; extern const u32 nexacts, today; typedef struct { u64 ret, lp; } Site; extern const Site sites[];   /* (each call with a landing pad) */
void throw_signal(u64 lp, u64 sp); int try_call(GuestFn *f, Cpu *c, u64 at);

u32 enter_ = ~0u, steps_, ran_n, budget_; extern const u32 stops; u32 *ran_list; unsigned char *ran_, *agreed;     /* (the instrumented C's: occarm.py) */
enum { PG = 16384, MAXP = 128 };
static unsigned char *image; static u64 image_len;
static struct { u64 at; } pages[MAXP]; static int npages; static unsigned char orig[MAXP][PG];
static u64 maxcalls = 300, seed; static int kind; static const Row *row; static sigjmp_buf out; static volatile int why;
static u64 digest, ncalls, trap_pc, trap_why, looked, last_fault; static Cpu atend; static long threw;
enum { RET = 1, TRAP, THROWN, STOP, CALLS, FAULT, TIME, PAGES, ILL, LONG, KINDS };
static const char *WHY[] = {"?", "return", "trap", "thrown", "stop", "calls", "fault", "time", "pages", "ill", "long"};
static u64 mix(u64 x) { x ^= x >> 30; x *= 0xBF58476D1CE4E5B9ull; x ^= x >> 27; x *= 0x94D049BB133111EBull; return x ^ x >> 31; }
static u64 stop_flags, stop_at;
void occ_stopped(Cpu *c, u64 flags, u64 k) { atend = *c; stop_flags = flags >> 28 & 15; stop_at = k; why = STOP; siglongjmp(out, 1); }
void too_long(void) { why = LONG; siglongjmp(out, 1); }

/* ---- values */
#define ARENA 0x2000000000ull
static u64 pointer(u64 v) { u64 o = v >> 8 & 0x3FFFF; return ARENA + ((v & 63) == 0 ? o : (v & 7) == 0 ? o & ~7ull : o & ~15ull); }
static const u64 INTS[] = {0, 1, 2, ~0ull, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0x100000000, 0x7FFFFFFFFFFFFFFF, 0x8000000000000000, 0xFFFFFFFF80000000, 31, 32, 63, 64, 0xFF, 0x8000, 0xFFFF};
static u64 word(u64 r) {
    u64 v = mix(r);
    switch (kind) {
    case 0: return v & 7 ? pointer(v >> 3) : v >> 8 & 63;                                   /* pointers */
    case 1: { u64 p = mix(seed + (v & 3)); return p & 1 ? pointer(p) : (p & 6) ? p >> 9 & 7 : INTS[(p >> 9) % 18]; }   /* four values: equal operands */
    case 2: return v & 3 ? v >> 8 & 15 : pointer(v >> 2);                                   /* small numbers */
    case 3: return v & 3 ? INTS[(v >> 8) % 18] : pointer(v >> 2);                           /* the edges */
    default: break;
    }
    switch (v & 7) {
    case 0: case 1: case 2: return pointer(v >> 3); case 3: return v >> 8 & 63; case 4: return (u64)-(i64)(v >> 8 & 63);
    case 5: { float f = (float)((int)(v >> 8 & 0xFFFF) - 32768) / 256.f; u32 b; memcpy(&b, &f, 4); return b | (u64)b << 32; }
    case 6: return v >> 8 & 0xFFFF; default: return v;
    }
}
static const u32 SS[] = {0, 0x80000000, 0x7F800000, 0xFF800000, 0x7FC00000, 0xFFC00000, 0x7FC12345, 0xFFC54321, 0x7F800001, 0xFF800001, 0x7FA00000, 0xFFBFFFFF,
    1, 0x80000001, 0x007FFFFF, 0x807FFFFF, 0x00800000, 0x80800000, 0x7F7FFFFF, 0xFF7FFFFF, 0x3F800000, 0xBF800000, 0x3F000000, 0xBF000000, 0x3EFFFFFF, 0x3FC00000, 0x40200000,
    0xC0200000, 0x4F000000, 0xCF000000, 0x4EFFFFFF, 0x4F800000, 0x5F000000, 0xDF000000, 0x5F800000, 0x5EFFFFFF, 0x47000000, 0x33800000, 0x34000000, 0x38000000, 0x477FF000, 0x42FE0000, 0x3F7FFFFF};
static const u64 DS[] = {0, 1ull << 63, 0x7FF0ull << 48, 0xFFF0ull << 48, 0x7FF8ull << 48, 0xFFF8ull << 48, 0x7FF8000012345678, 0xFFF8765400000001, 0x7FF0000000000001, 0xFFF0000000000001, 0x7FF4ull << 48,
    0xFFF7FFFFFFFFFFFF, 1, 0x8000000000000001, 0x000FFFFFFFFFFFFF, 0x0010ull << 48, 0x8010ull << 48, 0x7FEFFFFFFFFFFFFF, 0xFFEFFFFFFFFFFFFF, 0x3FF0ull << 48, 0xBFF0ull << 48, 0x3FE0ull << 48,
    0xBFE0ull << 48, 0x3FDFFFFFFFFFFFFF, 0x3FF8ull << 48, 0x4004ull << 48, 0xC004ull << 48, 0x41DFFFFFFFC00000, 0x41E0ull << 48, 0xC1E0ull << 48, 0xC1E0000000100000, 0x41EFFFFFFFE00000, 0x41F0ull << 48,
    0x43E0ull << 48, 0xC3E0ull << 48, 0x43DFFFFFFFFFFFFF, 0x43F0ull << 48, 0x47EFFFFFE0000000, 0x47EFFFFFF0000000, 0x3810ull << 48, 0x3690ull << 48, 0x36A0ull << 48, 0x380FFFFFE0000000, 0x3E70ull << 48,
    0x40EFFC0000000000, 0x3F00ull << 48, 0x3CA0ull << 48, 0x3FF0000000000001, 0x3FEFFFFFFFFFFFFF};
static const u16 HS[] = {0, 0x8000, 0x7C00, 0xFC00, 0x7E00, 0xFE00, 0x7C01, 0xFC01, 0x7D55, 1, 0x8001, 0x3FF, 0x400, 0x7BFF, 0xFBFF, 0x3C00, 0xBC00, 0x3800, 0x7FFF, 0xFFFF, 0x0100, 0x00FF};
#define N(a) (sizeof(a) / sizeof *(a))
static u64 half(u64 r, int form) {                             /* 8 bytes of a vector */
    u64 v = mix(r), b; double d = (double)(i64)v / 1e15;
    switch (form) {
    case 0: return v; case 1: return SS[(v >> 8) % N(SS)] | (u64)SS[(v >> 24) % N(SS)] << 32; case 2: return DS[(v >> 8) % N(DS)];
    case 3: { u64 h = 0; for (int i = 0; i < 4; i++) h |= (u64)HS[(v >> (8 + 12 * i)) % N(HS)] << 16 * i; return h; }
    case 4: memcpy(&b, &d, 8); return b; case 5: { float f = (float)d, g = f * 3; u32 x, y; memcpy(&x, &f, 4); memcpy(&y, &g, 4); return x | (u64)y << 32; }
    default: return word(r);
    }
}
static void vectors(Cpu *c, u64 r) {
    for (int i = 0; i < 32; i++) {
        u64 v = mix(r + 40 * i); int form = (int)(v % 7), s = kind == 4 || kind == 1 ? (int)(mix(seed * 31) % 3 + (kind == 1 ? 1 : 3)) : form; if (v >> 8 & 3) form = s;
        if (i && !(v >> 12 & 7)) { c->v[i] = c->v[(v >> 16) % i]; continue; }                /* (the same as another) */
        c->v[i].d[0] = half(r + 40 * i + 1, form); c->v[i].d[1] = half(r + 40 * i + 2, form);
    }
}

/* ---- memory, and what stops a run */
static void on_fault(int s, siginfo_t *si, void *uc) {
    u64 a = (u64)si->si_addr; (void)uc;
    if (s == SIGVTALRM) { why = TIME; siglongjmp(out, 1); }
    if (s == SIGILL || s == SIGTRAP) { why = ILL; siglongjmp(out, 1); }
    u64 p0 = a & ~(u64)(PG - 1); last_fault = a;
    for (int i = 0; i < npages; i++) if (pages[i].at == p0) { why = FAULT; siglongjmp(out, 1); }   /* (there already: an address the instruction refuses) */
    if (a < RT_MEMBASE || a >= RT_MEMBASE + (1ull << 39)) { why = FAULT; siglongjmp(out, 1); }
    if (npages == MAXP) { why = PAGES; siglongjmp(out, 1); }
    unsigned char *p = mmap((void *)p0, PG, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON | MAP_FIXED, -1, 0);
    if (p == MAP_FAILED) { why = FAULT; siglongjmp(out, 1); }
    u64 g = p0 - RT_MEMBASE;
    if (g >= IMG_BASE && g < IMG_BASE + image_len) { u64 o = g - IMG_BASE; memset(p, 0, PG); memcpy(p, image + o, o + PG > image_len ? image_len - o : PG); }
    else for (int i = 0; i < PG / 8; i++) { u64 r = g + 8 * i + seed * 0x9E3779B9ull; ((u64 *)p)[i] = kind == 4 && mix(r) & 1 ? half(r, mix(r) >> 1 & 3) : word(r); }
    pages[npages].at = p0; memcpy(orig[npages++], p, PG);
}
static void add(u64 v) { digest = mix(digest * 31 + v + 0x1234567); }

/* ---- the calls */
static int is_exact(u64 a) { for (u32 i = 0; i < nexacts; i++) if (exacts[i] == a) return 1; return 0; }
static int timing;
static void stub(Cpu *c, u64 what, int exact) {
    if (timing) { if (++ncalls > 100000) { why = CALLS; siglongjmp(out, 1); } return; }
    u64 from = c->x[30]; add(what); add(ncalls); exact |= row->exact;
    for (int i = 0; i < 31; i++) if (row->careful || exact || i < 19 || i > 28) add(c->x[i]);
    add(c->sp); for (int i = 0; i < 32; i++) add(c->v[i].d[0]), add(c->v[i].d[1]);
    add(c->fpcr); add(c->fpsr); add(c->tpidr);
    if (++ncalls > maxcalls) { why = CALLS; siglongjmp(out, 1); }
    u64 r = seed * 1000003 + ncalls * 64;
    for (int i = 0; i < 31; i++) if (i < 19 || i == 30 || exact) c->x[i] = word(r + i);
    vectors(c, r * 77); c->fpsr ^= mix(r) & 0x1F;
    static const u32 RARE[] = {~0u, 3, 40, 10};                /* (some runs throw at none of their calls, some at many) */
    if (row->nlp && RARE[seed / 1000003 & 3] != ~0u && mix(r + 555) % RARE[seed / 1000003 & 3] == 0) {
        /* a guest exception: the unwinder put the frame's registers back. Mostly for this call's landing pad; else it leaves the function */
        u64 lp = row->lp[mix(r + 556) % row->nlp];
        if (mix(r + 558) % 8) for (u32 i = 0; i < row->nsite; i++) if (sites[row->site + i].ret == from) lp = sites[row->site + i].lp;
        for (int i = 19; i < 30; i++) c->x[i] = word(r + i);
        threw++; throw_signal(lp, c->sp + (mix(r + 557) % 8 == 0 ? 16 : 0));
    }
    c->fpsr ^= (u32)(mix(r + 9) & 0xF0000000);                  /* (a plugin's flags, back from the call; nothing's elsewhere) */
    __asm__ volatile("msr nzcv, %0" ::"r"(mix(r) << 28 & 0xF0000000) : "cc");
}
void stub_named(Cpu *c, u64 a) { stub(c, a, is_exact(a)); }
static void stub_looked(Cpu *c) { stub(c, looked ^ 0x5555, 0); }
GuestFn *rt_lookup(u64 a) { looked = a; return stub_looked; }
GuestFn *rt_lookup_cached(u64 a, RtCache *k) { (void)k; return rt_lookup(a); }
void rt_svc(Cpu *c, u32 n) { stub(c, n ^ 0xAAAA0000u, 0); }
u64 ticks_value(void) { return mix(seed + ++ncalls); }
/* (every register a callee may change, changed) */
#define TRASH "mov x0, #0x5a5a\nmov x1, x0\nmov x2, x0\nmov x3, x0\nmov x4, x0\nmov x5, x0\nmov x6, x0\nmov x7, x0\nmov x8, x0\nmov x9, x0\nmov x10, x0\nmov x11, x0\nmov x12, x0\nmov x13, x0\nmov x14, x0\nmov x15, x0\nmov x16, x0\nmov x17, x0\n" \
    "fmov d0, x0\nfmov d1, x0\nfmov d2, x0\nfmov d3, x0\nfmov d4, x0\nfmov d5, x0\nfmov d6, x0\nfmov d7, x0\nfmov d16, x0\nfmov d17, x0\nfmov d18, x0\nfmov d19, x0\nfmov d20, x0\nfmov d21, x0\nfmov d22, x0\nfmov d23, x0\nfmov d24, x0\nfmov d25, x0\nfmov d26, x0\nfmov d27, x0\nfmov d28, x0\nfmov d29, x0\nfmov d30, x0\nfmov d31, x0\n"
__asm__(".text\n.p2align 2\n.globl _rt_ticks\n_rt_ticks:\nstp x29, x30, [sp, #-32]!\nmov x29, sp\nbl _ticks_value\nstr x0, [sp, #16]\n" TRASH "ldr x0, [sp, #16]\nldp x29, x30, [sp], #32\nret\n");
void rt_trap(Cpu *c, u64 pc, const char *w) { atend = *c; trap_pc = pc; trap_why = 0; while (*w) trap_why = trap_why * 131 + (unsigned char)*w++; why = TRAP; siglongjmp(out, 1); }
int rt_eh_filter(const RtEhSignal *e, u64 sp, u64 lp) { return e->lp == lp && (sp == ~0ull || e->sp == sp); }
jmp_buf *rt_setjmp(Cpu *c) { (void)c; abort(); }
int rt_code_patches_on(void) { return 0; }
int rt_plugin_patches_on(void) { return 0; }

/* f(c), entered at `at`: not 0 when a register it must keep, or the stack, is not what it was */
int call_checked(GuestFn *f, Cpu *c, u64 at);
#define PAIRS(op) op " x19, x20, [sp, #16]\n" op " x21, x22, [sp, #32]\n" op " x23, x24, [sp, #48]\n" op " x25, x26, [sp, #64]\n" op " x27, x28, [sp, #80]\n" \
    op " d8, d9, [sp, #96]\n" op " d10, d11, [sp, #112]\n" op " d12, d13, [sp, #128]\n" op " d14, d15, [sp, #144]\n"
#define EACH(X) X("19") X("20") X("21") X("22") X("23") X("24") X("25") X("26") X("27") X("28")
#define EACHD(X) X("8", "19") X("9", "20") X("10", "21") X("11", "22") X("12", "23") X("13", "24") X("14", "25") X("15", "26")
#define SETX(n) "mov x" n ", #" n "\n"
#define SETD(n, m) "fmov d" n ", x" m "\n"
#define CHKX(n) "sub x1, x" n ", #" n "\norr x0, x0, x1\n"
#define CHKD(n, m) "fmov x1, d" n "\nsub x1, x1, #" m "\norr x0, x0, x1\n"
__asm__(".text\n.p2align 2\n.globl _call_checked\n_call_checked:\n.cfi_startproc\nstp x29, x30, [sp, #-176]!\nmov x29, sp\n.cfi_def_cfa w29, 176\n.cfi_offset w30, -168\n.cfi_offset w29, -176\n"
        ".cfi_offset w19, -160\n.cfi_offset w20, -152\n.cfi_offset w21, -144\n.cfi_offset w22, -136\n.cfi_offset w23, -128\n.cfi_offset w24, -120\n.cfi_offset w25, -112\n.cfi_offset w26, -104\n.cfi_offset w27, -96\n.cfi_offset w28, -88\n.cfi_offset b8, -80\n.cfi_offset b9, -72\n.cfi_offset b10, -64\n.cfi_offset b11, -56\n.cfi_offset b12, -48\n.cfi_offset b13, -40\n.cfi_offset b14, -32\n.cfi_offset b15, -24\n"   /* (what an exception that leaves the function has to put back) */
        PAIRS("stp") "add x8, x0, x2\nmov x0, x1\n" EACH(SETX) EACHD(SETD) "mov x9, #0xf0000000\nmsr nzcv, x9\nblr x8\nmov x0, #0\n" EACH(CHKX) EACHD(CHKD)
        "mov x1, sp\nsub x1, x1, x29\norr x0, x0, x1\nmrs x1, fpcr\norr x0, x0, x1\ncmp x0, #0\ncset w0, ne\nmov sp, x29\n" PAIRS("ldp") "ldp x29, x30, [sp], #176\nret\n.cfi_endproc\n");

typedef struct { int why, bad; u64 stop, flags, digest, ncalls, mem, touched, trap, twhy; Cpu c; } Res;
static void begin(Cpu *c, u32 bases, const Way *y) {
    memset(c, 0, sizeof *c); u64 r = seed * 7919;
    for (int i = 0; i < 31; i++) c->x[i] = word(r + i);
    if (kind != 5) for (int i = 0; i < 31; i++) if (bases >> i & 1 && (kind == 0 || mix(r + 300 + i) & 15)) c->x[i] = pointer(mix(kind == 1 ? seed + 9 + (i & 1) : r + 100 + i));
    if (y) for (int i = 0; i < 31; i++) {                      /* (the block's own: what it takes an address from is one, mostly) */
        if (y->ptr >> i & 1 && mix(r + 400 + i) & 15) c->x[i] = pointer(mix(kind == 1 ? seed + 9 + (i & 1) : r + 200 + i)); else if (y->small >> i & 1 && mix(r + 400 + i) & 7) c->x[i] = mix(r + 500 + i) & 255; }
    c->x[29] = ARENA + 0x800000 + 0x100; c->sp = ARENA + 0x800000 - (mix(r) & 0xF0);
    vectors(c, r + 1000);
    c->fpcr = (u32)(mix(r + 7) & 0x07C09F00); c->fpsr = (u32)(mix(r + 8) & 0xF800009F);   /* (rounding, flush to zero, default NaN: the guest's own, which only the context holds) */
    c->tpidr = ARENA + 0x900000; c->tpidrro = ARENA + 0xA00000;
}
static void run(GuestFn *f, u64 at, u32 bases, const Way *y, u32 budget, int ms, Res *o) {
    /* (the context at the least alignment its type promises, not more) */
    static union { Cpu c; unsigned char b[sizeof(Cpu) + 256]; } room __attribute__((aligned(256))); Cpu *c = (Cpu *)(room.b + 128 + _Alignof(Cpu));
    begin(c, bases, y); budget_ = *(u32 *)((char *)c - 16) = budget; stop_flags = stop_at = 0; npages = 0; digest = ncalls = trap_pc = trap_why = 0; why = 0; volatile int bad = 0;
    struct itimerval t = {{0, 0}, {ms / 1000, ms % 1000 * 1000}}, z = {{0}};
    if (!sigsetjmp(out, 0)) { if (ms) setitimer(ITIMER_VIRTUAL, &t, 0); bad = try_call(f, c, at); why = bad == 2 ? THROWN : RET; if (bad == 2) bad = 0; atend = *c; }
    if (ms) setitimer(ITIMER_VIRTUAL, &z, 0);
    sigset_t none; sigemptyset(&none); sigprocmask(SIG_SETMASK, &none, 0);
    o->why = why; o->bad = bad; o->digest = digest; o->ncalls = ncalls; o->trap = trap_pc; o->twhy = trap_why; o->mem = o->touched = 0; o->stop = stop_at; o->flags = stop_flags;
    if (why <= STOP) o->c = atend; else memset(&o->c, 0, sizeof o->c);
    for (int i = 0; i < npages; i++) {
        u64 *a = (u64 *)pages[i].at, *b = (u64 *)orig[i]; o->touched += mix(pages[i].at);
        if (memcmp(a, b, PG)) for (int q = 0; q < PG / 8; q++) if (a[q] != b[q]) o->mem += mix((u64)&a[q] ^ mix(a[q]));
    }
    for (int i = 0; i < npages; i++) munmap((void *)pages[i].at, PG);
}
/* TIME=<file>: how long each function takes from each state it returns from, its calls returning at once: {address, state,
 * ns a call} lines (the least of 7 rounds of about 40 us). OURS=1: our compiler's code, not the C's */
static double now(void) { return (double)clock_gettime_nsec_np(CLOCK_UPTIME_RAW); }
static void time_one(FILE *f, int s) {
    static int ours = -1; if (ours < 0) ours = getenv("OURS") != 0;
    static union { Cpu c; unsigned char b[sizeof(Cpu) + 256]; } room __attribute__((aligned(256))); Cpu *c = (Cpu *)(room.b + 128 + _Alignof(Cpu)); static Cpu was;
    struct itimerval t = {{0, 0}, {0, 200000}}, z = {{0}}; volatile double best = 1e18; volatile long n = 1; volatile int round = -14;
    timing = 1; npages = 0; why = 0; begin(&was, row->bases, 0); setitimer(ITIMER_VIRTUAL, &t, 0);
    if (!sigsetjmp(out, 0)) {
        for (; round < 7; round++) {
            double a = now(); for (long i = 0; i < n; i++) { *c = was; ncalls = 0; if (call_checked(ours ? row->h : row->g, c, 0)) { why = ILL; break; } } a = now() - a;
            if (round == -14) continue;                           /* (the pages it touches come) */
            if (round < 0 && a < 40000) n = a < 2000 ? n * 4 : (long)(n * 44000 / a) + 1; else if (round < 0) round = -1; else if (a / n < best) best = a / n;
        }
        if (!why) why = RET;
    }
    setitimer(ITIMER_VIRTUAL, &z, 0); sigset_t none; sigemptyset(&none); sigprocmask(SIG_SETMASK, &none, 0);
    if (why == RET) fprintf(f, "%llx %d %.2f\n", row->addr, s, best);
    for (int i = 0; i < npages; i++) munmap((void *)pages[i].at, PG);
    timing = 0;
}
static void differ(const Row *w, u32 from, int s, const Res *a, const Res *b) {
    printf("DIFF %llx from +%x state %d: %s/%s calls %llu/%llu digest %s memory %s pages %s trap %llx/%llx%s%s", w->addr, from, s, WHY[a->why], WHY[b->why], a->ncalls, b->ncalls,
           a->digest == b->digest ? "=" : "DIFFERS", a->mem == b->mem ? "=" : "DIFFERS", a->touched == b->touched ? "=" : "DIFFERS", a->trap, b->trap, a->twhy == b->twhy ? "" : " (another reason)", b->bad ? " HOST REGISTERS LOST" : "");
    if (a->why == STOP) printf(" stopped at +%llx/+%llx flags %llx/%llx", 4 * a->stop, 4 * b->stop, a->flags, b->flags);
    if (a->why <= STOP && a->why == b->why) {
        for (int r = 0; r < 32; r++) if (a->c.x[r] != b->c.x[r]) printf(" x%d %llx/%llx", r, a->c.x[r], b->c.x[r]);
        for (int r = 0; r < 32; r++) if (memcmp(&a->c.v[r], &b->c.v[r], 16)) printf(" v%d %llx:%llx/%llx:%llx", r, a->c.v[r].d[1], a->c.v[r].d[0], b->c.v[r].d[1], b->c.v[r].d[0]);
        if (a->c.fpcr != b->c.fpcr || a->c.fpsr != b->c.fpsr) printf(" fpcr %x/%x fpsr %x/%x", a->c.fpcr, b->c.fpcr, a->c.fpsr, b->c.fpsr);
    }
    putchar('\n');
}
/* occarm <states at the start> <states at each block> <part> <of parts> <marks file> [function] [state] */
/* at a stop: only what is live in that block (the rest is not kept up); both states are made alike elsewhere */
static void live(const Row *w, Res *a, Res *b) {
    const Way *y = 0; for (u32 i = 0; i < w->nway; i++) if (ways[w->way + i].k == w->first + a->stop) y = &ways[w->way + i];
    if (!y || a->stop != b->stop) return;
    for (int i = 0; i < 31; i++) if (!(y->x >> i & 1)) b->c.x[i] = a->c.x[i];
    if (!(y->x >> 31)) b->c.sp = a->c.sp;
    for (int i = 0; i < 32; i++) if (!(y->v >> i & 1)) b->c.v[i] = a->c.v[i];
    if (!y->fl) b->flags = a->flags;
}
int main(int n, char **v) {
    int whole = atoi(v[1]), each = atoi(v[2]), part = atoi(v[3]), parts = atoi(v[4]); u64 only = n > 6 ? strtoull(v[6], 0, 16) : 0; int one = n > 7 ? atoi(v[7]) : -1, show = getenv("SHOW") ? atoi(getenv("SHOW")) : n > 6 ? 40 : 3;
    FILE *f = fopen(IMG_PATH, "rb"); fseek(f, 0, SEEK_END); image_len = (u64)ftell(f); rewind(f); image = malloc(image_len); if (fread(image, 1, image_len, f) != image_len) return 9; fclose(f);
    ran_ = calloc(ninsns, 1); agreed = calloc(ninsns, 1); ran_list = malloc(4ull * ninsns);
    static char stack[1 << 17]; stack_t ss = {.ss_sp = stack, .ss_size = sizeof stack}; sigaltstack(&ss, 0);
    struct sigaction sa = {0}; sa.sa_sigaction = on_fault; sa.sa_flags = SA_SIGINFO | SA_NODEFER | SA_ONSTACK;
    int sigs[] = {SIGSEGV, SIGBUS, SIGVTALRM, SIGILL, SIGTRAP}; for (int i = 0; i < 5; i++) sigaction(sigs[i], &sa, 0);
    /* (MORE=<marks>: only the blocks with something no run compared to the function's end yet, until one does) */
    const char *more = getenv("MORE"); int first = more ? 1000 : 0; if (more) { maxcalls = 6000; f = fopen(more, "rb"); if (!f || fread(agreed, 1, ninsns, f) != ninsns) return 9; fclose(f); }
    if (getenv("TIME")) {
        f = fopen(getenv("TIME"), "w");
        for (u32 i = 0; i < nrows; i++) for (int s = 0; s < whole; s++) { row = &rows[i]; seed = (u64)s * 1000003 + i * 7ull + 1; kind = s & 1 ? 0 : 5; time_one(f, s); }
        fclose(f); puts("SUM same 0 wrong 0 functions 0 cut 0 threw 0"); return 0;
    }
    static long count[KINDS][KINDS]; long same = 0, wrong = 0, cut = 0, fwrong = 0; static Res a, b;
    for (u32 i = 0; i < nrows; i++) {
        const Row *w = row = &rows[i]; if ((int)(i % (u32)parts) != part || (only && w->addr != only)) continue;
        int any = 0;
        for (u32 y = 0; y <= w->nway; y++) for (int s = first; s < first + (y ? each : whole); s++) {
            if (one >= 0 && s != one) continue;
            if (more) {
                u32 q = y ? ways[w->way + y - 1].k : w->first, e = y < w->nway ? ways[w->way + y].k : w->first + w->n; while (q < e && agreed[q] & 1) q++;
                if (q >= e) break;
            }
            u32 k = y ? ways[w->way + y - 1].k : ~0u; u64 at = y ? ways[w->way + y - 1].at : 0;
            seed = (u64)s * 1000003 + i * 7ull + (u64)y * 100019 + 1; kind = (int)((s + y + i) % 6);
            static const u32 BUDGET[] = {2, 3, 2, 6, 2, 20, 3, 60}; u32 budget = stops ? BUDGET[s & 7] : 0; const Way *in = y ? &ways[w->way + y - 1] : 0; u32 bases = in && s & 1 ? 0 : w->bases;
            enter_ = k; steps_ = 0; ran_n = 0; run(w->g, 0, bases, in, budget, today ? 20 : 0, &a);
            /* (the C stops itself, too_long; ours by the clock, and one that is only slow gets four seconds) */
            run(w->h, at, bases, in, budget, 20, &b); if (b.why == TIME && a.why <= STOP) run(w->h, at, bases, in, budget, 4000, &b);
            if (a.why == STOP && b.why == STOP) live(w, &a, &b);
            count[a.why][b.why]++;
            if (a.why > STOP && a.why != ILL && (a.why == b.why || a.why == LONG || (today && a.why == TIME) || (a.why == PAGES && b.why != ILL))) cut++;
            else if (a.why == b.why && a.digest == b.digest && a.ncalls == b.ncalls && a.mem == b.mem && (today || a.touched == b.touched) && a.trap == b.trap && a.twhy == b.twhy && a.stop == b.stop && a.flags == b.flags && !b.bad && !memcmp(&a.c, &b.c, sizeof a.c)) {
                same++; for (u32 q = 0; q < ran_n; q++) agreed[ran_list[q]] |= a.why == STOP ? 2 : 1;
            } else { wrong++; any = 1; if (show-- > 0) differ(w, y ? 4 * (k - w->first) : 0, s, &a, &b); }
            for (u32 q = 0; q < ran_n; q++) ran_[ran_list[q]] = 0;
        }
        fwrong += any;
    }
    f = fopen(v[5], "wb"); fwrite(agreed, 1, ninsns, f); fclose(f);
    printf("SUM same %ld wrong %ld functions %ld cut %ld threw %ld", same, wrong, fwrong, cut, threw);
    for (int p = 0; p < KINDS; p++) for (int q = 0; q < KINDS; q++) if (count[p][q]) printf(" %s/%s %ld", WHY[p], WHY[q], count[p][q]);
    putchar('\n'); return 0;
}
