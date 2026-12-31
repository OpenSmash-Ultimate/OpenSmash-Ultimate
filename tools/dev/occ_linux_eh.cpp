/* The native side of tools/dev/occ_linux_eh.py: guest exceptions through chains of frames that occ (g_<address>), clang (f_<address>)
 * and C++ with cleanups made. Each chain runs with clang's functions alone, then mixed: the same end, the same way there. */
#include <stdio.h>
#include <stdlib.h>
#include <unwind.h>
#include "recomp.h"
#include "guest.h"   /* BASE, FUNCS, LEVELS(X), PAD_OF[] (0: none), ANY[] */
extern "C" int main(int, char **);
#define DECL(k, a) extern "C" GuestFn f_##a, g_##a;
LEVELS(DECL)
extern "C" GuestFn f_7100000000, g_7100000000;                /* go: br x8 */
#define F(k, a) f_##a,
#define G(k, a) g_##a,
static GuestFn *const by_clang[] = {LEVELS(F)}, *const by_occ[] = {LEVELS(G)};
enum { MAXD = 40 };
static u64 stack_[1 << 15], trace, regs[128];
static int depth, seq[MAXD], len, plan[MAXD], nplan, at_plan, kind[MAXD], tail_occ, made, gone, walks, lost_walks; static Cpu snap[MAXD];
static u64 mix(u64 h, u64 v) { h = (h ^ v) * 0x9E3779B97F4A7C15ull; return h ^ h >> 29; }
static Cpu *now_;
static u64 rnd_ = 1; static u32 rnd(u32 n) { rnd_ ^= rnd_ << 13; rnd_ ^= rnd_ >> 7; rnd_ ^= rnd_ << 17; return (u32)((rnd_ >> 11) % n); }

/* A frame with something to clean up on the way out. It keeps values in every register a call keeps, wants them back in its clean-up (they come
 * from the unwind tables of the frames inside), and then changes those registers. */
static int lost_regs;
struct Guard {
    u64 v[5];
    __attribute__((always_inline)) Guard(u64 s) { made++; for (int i = 0; i < 5; i++) { v[i] = s + i; __asm__ volatile("" : "+r"(v[i])); } }
    __attribute__((always_inline)) ~Guard() {
        gone++; for (int i = 1; i < 5; i++) lost_regs += v[i] - v[0] != (u64)i; lost_regs += v[0] >> 32 != 0xABCDEF;
        __asm__ volatile("mov $-1, %%rbx; mov $-2, %%r12; mov $-3, %%r13; mov $-4, %%r14; mov $-5, %%r15" ::: "rbx", "r12", "r13", "r14", "r15"); } };
template <int K, int OCC> __attribute__((noinline)) static void mid(Cpu *c) { Guard g(0xABCDEF00000000ull + depth); (OCC ? by_occ : by_clang)[K](c); trace = mix(trace, 0); }
#define MID(k, a) mid<k, 0>,
#define MIDO(k, a) mid<k, 1>,
static GuestFn *const by_mid[2][FUNCS] = {{LEVELS(MID)}, {LEVELS(MIDO)}};

static _Unwind_Reason_Code walk(struct _Unwind_Context *x, void *p) { if (_Unwind_GetRegionStart(x) == (u64)main) *(int *)p = 1; return _URC_NO_REASON; }
extern "C" __attribute__((noreturn)) void rt_eh_raise(u64 lp, u64 sp);
extern "C" int rt_eh_filter(const RtEhSignal *e, u64 sp, u64 lp) { return e->lp == lp && (e->sp == sp || sp == ~0ull); }
extern "C" __attribute__((noreturn)) void rt_fatal(const char *f, ...) { printf("rt_fatal: %s\n", f); exit(4); }
extern "C" const char *rt_describe(u64, char *b, size_t) { return b; }
extern "C" _Noreturn void rt_trap(Cpu *, u64 pc, const char *why) { printf("trap at %llx: %s\n", (unsigned long long)pc, why); exit(5); }
extern "C" void rt_svc(Cpu *, u32) {}
static void raise_to(Cpu *c, int t, u64 what) {              /* as hle_unwind.c's rt_unwind_jumpto: the frame's registers, then the host's exception */
    int got = 0; _Unwind_Backtrace(walk, &got); walks++; lost_walks += !got;
    u64 lp = BASE + PAD_OF[seq[t]], sp = snap[t].sp;
    for (int i = 0; i < 31; i++) c->x[i] = i >= 19 && i < 30 ? snap[t].x[i] : 0xDEAD0000u + i;
    c->x[0] = what; c->sp = sp; depth = t + 1; trace = mix(trace, lp ^ what);
    rt_eh_raise(lp, sp);
}
static void note(Cpu *c) {                                   /* a frame is about to call the next: x0 its function; x8 = where to */
    int d = depth++; snap[d].sp = c->sp; trace = mix(trace, c->x[0] ^ c->sp);   /* (x19-x28 may still be in host registers here) */
    if (seq[d] != (int)c->x[0]) { printf("not the function expected\n"); exit(6); }
    c->x[8] = BASE + (d + 1 < len ? ADDR[seq[d + 1]] : 0x900000);
}
static void last(Cpu *c) { if (at_plan < nplan) { int t = plan[at_plan++]; raise_to(c, t, 1000 + t); } c->x[0] = 77; }
static void caught(Cpu *c) {                                 /* x0 what came, in a landing pad's code: perhaps on to a frame further out */
    trace = mix(trace, c->x[0]);
    if (at_plan < nplan) { int t = plan[at_plan++]; raise_to(c, t, 2000 + t); }
}
extern "C" GuestFn *rt_lookup(u64 a) {
    a -= BASE;
    /* The call of the frame's next function. If it has a landing pad, the context is whole now: what the guest's unwinder would find */
    if (depth && (a < 0x900000 || a == 0x900000)) for (int i = 19; i < 30; i++) snap[depth - 1].x[i] = now_->x[i];
    if (a == 0x900000) return last;
    if (a == 0x900010) return note;
    if (a == 0x900020) return caught;
    if (!a) return tail_occ ? g_7100000000 : f_7100000000;
    for (int k = 0; k < FUNCS; k++) if (ADDR[k] == a) { int q = kind[depth]; return q == 0 ? by_occ[k] : q == 1 ? by_clang[k] : by_mid[q - 2][k]; }
    printf("lookup of %llx\n", (unsigned long long)a); exit(7);
}
extern "C" GuestFn *rt_lookup_cached(u64 a, RtCache *) { return rt_lookup(a); }

/* fn(c) with known values in the registers a call keeps; how many came back changed */
extern "C" int call_kept(GuestFn *fn, Cpu *c);
__asm__(".text\n.globl call_kept\n.type call_kept,@function\ncall_kept:\n.cfi_startproc\n"
        "push %rbx\n.cfi_def_cfa_offset 16\n.cfi_offset 3,-16\npush %rbp\n.cfi_def_cfa_offset 24\n.cfi_offset 6,-24\npush %r12\n.cfi_def_cfa_offset 32\n.cfi_offset 12,-32\n"
        "push %r13\n.cfi_def_cfa_offset 40\n.cfi_offset 13,-40\npush %r14\n.cfi_def_cfa_offset 48\n.cfi_offset 14,-48\npush %r15\n.cfi_def_cfa_offset 56\n.cfi_offset 15,-56\nsub $8,%rsp\n.cfi_def_cfa_offset 64\n"
        "mov %rdi,%rax\nmov %rsi,%rdi\nmov $0x1111,%ebx\nmov $0x2222,%ebp\nmov $0x3333,%r12d\nmov $0x4444,%r13d\nmov $0x5555,%r14d\nmov $0x6666,%r15d\ncall *%rax\nxor %eax,%eax\n"
        "cmp $0x1111,%rbx\nsetne %cl\nadd %cl,%al\ncmp $0x2222,%rbp\nsetne %cl\nadd %cl,%al\ncmp $0x3333,%r12\nsetne %cl\nadd %cl,%al\ncmp $0x4444,%r13\nsetne %cl\nadd %cl,%al\n"
        "cmp $0x5555,%r14\nsetne %cl\nadd %cl,%al\ncmp $0x6666,%r15\nsetne %cl\nadd %cl,%al\nadd $8,%rsp\npop %r15\npop %r14\npop %r13\npop %r12\npop %rbp\npop %rbx\nret\n.cfi_endproc\n");

/* Whether an exception from frame `from` can go to frame t: it has a pad, and one that takes any stack pointer is the first such on the way */
static int fits(int t, int from) { if (!PAD_OF[seq[t]]) return 0; if (ANY[seq[t]]) for (int i = t + 1; i < from; i++) if (seq[i] == seq[t]) return 0; return 1; }
static u64 go(u64 seed, Cpu *c, int *kept) {
    memset(c, 0, sizeof *c); memset(stack_, 0, sizeof stack_);
    for (int i = 0; i < 31; i++) c->x[i] = mix(seed, i);
    for (int i = 0; i < 32; i++) c->v[i].d[0] = mix(seed, 100 + i), c->v[i].d[1] = mix(seed, 200 + i);
    now_ = c; c->x[0] = seed & 0xFFFF; c->sp = (u64)(stack_ + (1 << 15)); depth = at_plan = made = gone = 0; trace = seed;
    *kept = call_kept(rt_lookup(BASE + ADDR[seq[0]]), c);
    u64 h = 0; for (int i = 19; i < 30; i++) h += c->x[i] != mix(seed, i);
    return h;                                                 /* (guest registers a call keeps that came back changed) */
}
int main(int argc, char **argv) {
    int chains = argc > 1 ? atoi(argv[1]) : 100, mixes = argc > 2 ? atoi(argv[2]) : 6, bad = 0, runs = 0, throws = 0, frames[4] = {0}, landed[4] = {0}, own[2] = {0};   /* own: in occ's functions, at a pad for its own stack pointer, at one for any */
    for (int n = 0; n < chains; n++) {
        rnd_ = 0x1234567 + 7919ull * n; len = 2 + rnd(24);
        for (int i = 0; i < len; i++) seq[i] = rnd(FUNCS);
        nplan = 0; for (int t = len; n % 8 && t > 0;) { int from = t; t = rnd(t); while (t >= 0 && !fits(t, from)) t--; if (t < 0) break; plan[nplan++] = t; if (rnd(3) == 0) break; }
        Cpu a, b; int k0, k1; for (int i = 0; i < MAXD; i++) kind[i] = 1;
        tail_occ = 0; u64 ha = go(n + 1, &a, &k0), ta = trace;
        for (int m = 0; m < mixes; m++) {
            for (int i = 0; i < MAXD; i++) kind[i] = m == 0 ? 0 : m == 1 ? i & 1 : m == 2 ? 3 * (i & 1) : (int)rnd(4);
            tail_occ = m & 1; for (int i = 0; i < len; i++) frames[kind[i]]++;
            for (int i = 0; i < nplan; i++) { landed[kind[plan[i]]]++; if (kind[plan[i]] % 3 == 0) own[ANY[seq[plan[i]]] != 0]++; }
            u64 hb = go(n + 1, &b, &k1); u64 plain = 0; (void)plain; runs++; throws += nplan;
            int wrong = (memcmp(&a, &b, sizeof a) != 0) | (ha != 0 || hb != 0) << 1 | (k1 != 0) << 2 | (made != gone || lost_regs) << 3; lost_regs = 0;
            if (m != 2 && m < 3 && ta != trace) wrong |= 16;     /* (a C++ frame passed whole adds to the trace) */
            if (wrong && bad++ < 8) printf("DIFFERENT %d: chain %d (%d deep, %d throws) mix %d, kept registers changed %d\n", wrong, n, len, nplan, m, k1);
        }
        if (k0) { printf("clang's own functions lost %d kept registers\n", k0); bad++; }
    }
    bad += lost_walks != 0;
    printf("%d runs of %d chains, %d exceptions; frames: occ %d, clang %d, C++ with cleanup %d around clang's, %d around occ's; landed in: %d, %d, %d, %d (occ's: %d at pads for one stack pointer, %d at pads for any); backtraces %d, that did not reach main %d; WRONG %d\n",
           runs, chains, throws, frames[0], frames[1], frames[2], frames[3], landed[0], landed[1], landed[2], landed[3], own[0], own[1], walks, lost_walks, bad);
    return bad != 0;
}
