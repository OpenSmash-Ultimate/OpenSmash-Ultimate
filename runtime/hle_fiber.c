/* nn::os fibers, natively.
 *
 * On the console a fiber switch is a hand-written routine, DispatchFiberContext(save, load):
 * it pushes x0, x19-x30 and q8-q15 as a 0xF0-byte frame, stores the stack pointer in *save,
 * loads the stack pointer from *load, pops that frame and returns into it. Recompiled code
 * cannot do that - a guest call is a host call, so the host stack holds the real frames -
 * so each guest fiber runs on a Windows fiber with its own host stack and its own guest
 * register context, and this routine is the only part of the SDK's fiber code replaced.
 *
 * *save receives a token naming the suspended context. A load of anything else is a frame
 * prepared by nn::os::InitializeFiber on the new fiber's stack: a host fiber is created that
 * loads that frame exactly as the original would and jumps to the saved x30.
 *
 * A fiber nn::os::FinalizeFiber is done with gives its slot to the next new one: the game's
 * script coroutines come and go by the thousand in a match. Its host fiber is deleted only
 * then - it stays where the guest fiber last stopped, and is never switched to again. A fiber
 * finalized while it runs (the game's phx::Fiber can be destroyed from inside itself) gives its
 * slot up once it has been switched away from, never before: another thread could otherwise
 * delete its host fiber under it.
 *
 * A fiber the game drops without finalizing it goes the same way once nothing can reach it any
 * more (reclaim): a suspended fiber is reached only through the token in its own FiberType's
 * context, so one that is not running and whose context no longer holds its token - its
 * FiberType freed and the memory used again, or initialized again - is gone for good. Slots
 * that piled up stopped long sessions with "too many fibers".
 *
 * Fibers may resume on a different thread from the one they were suspended on, so the
 * thread's identity (kernel thread, thread-local region, TPIDR_EL0) moves with every switch. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>

#include "host.h"

#define TOKEN_TAG 0xF1BE000000000000ull
#define TOKEN_USE 0x0000FFFF00000000ull   /* how often the slot was used: an old fiber's token is not the new one's */
#define FRAME 0xF0
#define CONTEXT 0x50                      /* (nn::os::FiberType: where the context is kept) */
#define MAX_FIBERS 16384

typedef struct Fib {
    LPVOID host; Cpu *cpu; u64 token; u64 guest;
    int finalized;
    int running;        /* threads it runs on, or is being switched to or away from on (lock) */
    int spare_on_leave; /* finalized while running: spare once switched away from */
} Fib;

static Fib *fibs[MAX_FIBERS];
static u32 fib_count;
static Fib *spare[MAX_FIBERS];   /* finalized, not running: their slots go to new fibers */
static u32 nspare;
static u64 started, reclaim_at, reclaimed;
static u32 reclaim_from;   /* slots before reclaim looks: 1024 (SSBU_FIBER_RECLAIM_FROM for tests) */
static SRWLOCK lock = SRWLOCK_INIT;
static __declspec(thread) Fib *left;   /* what this thread last switched away from: not running once the switch is done */
volatile int rb_keep_fibers;   /* (rollback netplay, SSBU_RB: hle_rb_state.c sets it once a savestate exists) host fibers are never deleted */
/* HOST FIBERS WITH SAVESTATES ON, USED AGAIN (Linux). A savestate holds each fiber's record with its host fiber, and a
 * load writes a switched-away fiber's block and host stack back where they were: so once a state exists
 * (rb_keep_fibers) a host fiber was never deleted. But a slot used again got a NEW host fiber each time and left the
 * old one behind, and so did every slot made after a save that a load then forgot: the game starts a fiber every few
 * frames (script coroutines: ~0.36 a frame in a Mario mirror match), each with a 64 MB stack mapping, some 6 KB of it
 * resident, a page of page tables and two memory areas in the kernel. Nothing clears rb_keep_fibers, so they pile up
 * for the life of the process: through a long fight, and fight after fight.
 * Now a slot keeps ITS host fiber for good while savestates are on: used again, the fiber is started over in place
 * (rt_fiber_reuse: same block, same stack), which is all a state needs - its block and stack bytes go back to the
 * same addresses at a load, whatever ran there since. And the fibers of slots made since the save a load goes back to
 * (never running at a load: fiber_rb_check) wait in `pool` for the next new slots, record, registers and host fiber
 * alike; no state kept after that load knows them (the states newer than the loaded one are dropped, the older ones
 * have no more slots than it). Elsewhere (Windows: no way to start a fiber over) as before. */
#ifdef __linux__
int rt_fiber_reuse(LPVOID fiber, LPFIBER_START_ROUTINE fn, LPVOID param);   /* (linux/win32.c) */
#define FIBER_REUSE 1
#else
static int rt_fiber_reuse(LPVOID fiber, LPFIBER_START_ROUTINE fn, LPVOID param) { (void)fiber; (void)fn; (void)param; return 0; }
#define FIBER_REUSE 0
#endif
static struct Fib *pool[MAX_FIBERS];   /* (lock) made since a save that was loaded: for the next new slots */
static u32 npool;
static u64 reused_hosts, pooled, pool_taken;   /* (lock; the status line) */

static Fib *by_token(u64 token) {
    if ((token & 0xFFFF000000000000ull) != TOKEN_TAG) return NULL;
    u64 i = token & 0xFFFFFFFF;
    Fib *f = i < fib_count ? fibs[i] : NULL;
    return f && f->token == token ? f : NULL;
}

static Fib *new_fib(Cpu *cpu) {
    Fib *f = calloc(1, sizeof *f);
    f->cpu = cpu;
    f->running = 1;   /* (made to run now) */
    AcquireSRWLockExclusive(&lock);
    if (fib_count == MAX_FIBERS) rt_fatal("too many fibers");
    f->token = TOKEN_TAG | fib_count;
    fibs[fib_count++] = f;
    ReleaseSRWLockExclusive(&lock);
    return f;
}

static void make_spare(Fib *f) {   /* (lock held; f not running) */
    f->finalized = 1;
    spare[nspare++] = f;
}

void fiber_counts(u32 *slots, u32 *finalized, u64 *made) {
    AcquireSRWLockShared(&lock);
    *slots = fib_count;
    *finalized = nspare;
    *made = started;
    ReleaseSRWLockShared(&lock);
}

/* (savestates on) host fibers started over in place, fibers a load set aside, and those of them taken for new slots */
void fiber_rb_reuse_counts(u64 *reused, u64 *aside, u64 *taken, u32 *waiting) {
    AcquireSRWLockShared(&lock);
    *reused = reused_hosts; *aside = pooled; *taken = pool_taken; *waiting = npool;
    ReleaseSRWLockShared(&lock);
}

/* (rollback build, M1) Live fibers (not finalized) and how many of them run now. */
void fiber_rb_census(u32 *live, u32 *running) {
    *live = *running = 0;
    AcquireSRWLockShared(&lock);
    for (u32 i = 0; i < fib_count; i++)
        if (fibs[i] && !fibs[i]->finalized) { ++*live; if (fibs[i]->running) ++*running; }
    ReleaseSRWLockShared(&lock);
}

/* (rollback build, M2) The fibers for a savestate. Every slot's record and guest registers; for
 * a fiber that is switched away (not running on a thread), its Windows fiber block (saved
 * registers: CONTEXT at +0x30, its Rsp at +0x30+0x98, StackBase at +0x10 - the layout
 * ssbu-recomp's rollback relies on too) and its host stack from that Rsp to StackBase. A running
 * fiber is a thread's: its stack is saved with that thread (hle_rb_state.c). */
#define RB_FIBER_BLOCK 0x500
typedef struct FSave { Fib f; Cpu cpu; u8 blk[RB_FIBER_BLOCK]; u8 *stack; u64 rsp, n; int lost; } FSave;   /* lost: switched away, its stack not saved */
typedef struct FSnap { u32 fib_count, nspare; Fib **spare; u64 started, reclaim_at, reclaimed; FSave *v; u64 bytes; } FSnap;

/* A fiber block whose host stack (DeallocationStack +0x20 .. StackBase +0x10) holds one of the stack
 * pointers in live[]: some thread runs on that stack now, whatever the fiber's record says (seen:
 * a thread's own fiber, marked switched away, whose stack was the thread's running one). Its
 * state is that thread's, saved with the thread; copying the block's stale view back would write
 * over frames in use. ssbu-recomp's rollback keeps the same rule (threads.c live_on_stack). */
static int stack_in_use(const u8 *blk, const u64 *live, u32 nlive) {
    u64 lo = *(const u64 *)(blk + 0x20), hi = *(const u64 *)(blk + 0x10);
    for (u32 i = 0; i < nlive; i++) if (live[i] >= lo && live[i] < hi) return 1;
    return 0;
}

void *fiber_rb_save(u64 *bytes, u32 *suspended, const u64 *live, u32 nlive, u32 *in_use) {
    FSnap *s = calloc(1, sizeof *s);
    AcquireSRWLockShared(&lock);
    s->fib_count = fib_count; s->nspare = nspare; s->started = started; s->reclaim_at = reclaim_at; s->reclaimed = reclaimed;
    s->spare = malloc(sizeof *s->spare * (nspare + 1));
    memcpy(s->spare, spare, sizeof *spare * nspare);
    s->v = calloc(fib_count + 1, sizeof *s->v);
    *suspended = *in_use = 0;
    for (u32 i = 0; i < fib_count; i++) {
        FSave *v = &s->v[i];
        Fib *f = fibs[i];
        v->f = *f; v->cpu = *f->cpu;
        if (!f->host || f->running) continue;
        memcpy(v->blk, f->host, RB_FIBER_BLOCK);
        if (stack_in_use(v->blk, live, nlive)) {
            ++*in_use;
            fprintf(stderr, "[rb] save: fiber %u is marked switched away, but its host stack %#llx..%#llx is in use: saved with its thread\n",
                    i, *(u64 *)(v->blk + 0x20), *(u64 *)(v->blk + 0x10));
            continue;
        }
        u64 base = *(u64 *)(v->blk + 0x10), rsp = *(u64 *)(v->blk + 0x30 + 0x98);
        if (rsp >= base || base - rsp > (64ull << 20)) { fprintf(stderr, "[rb] fiber %u: odd host stack (rsp %#llx, base %#llx): not saved\n", i, rsp, base); v->lost = 1; continue; }
        v->rsp = rsp; v->n = base - rsp;
        v->stack = malloc(v->n);
        memcpy(v->stack, (void *)(uintptr_t)rsp, v->n);
        s->bytes += v->n + RB_FIBER_BLOCK;
        ++*suspended;
    }
    ReleaseSRWLockShared(&lock);
    *bytes = s->bytes;
    return s;
}

/* Before a load changes anything: refused when a fiber the state needs cannot be put back whole. The guest memory
 * (its guest stack among it) always goes back to the save, so a fiber whose host stack stayed as it is now would
 * resume on frames from after the save (FrankyFromEarthBound's OpenSmash-Ultimate PR #53, 0c9f96e: the task-worker
 * crashes after "fibers not restored"; Rsoto95's ssbu-recomp PR #116 writes a fiber's guest stack back only for a
 * fiber put back whole). Such a load used to go on and log it; refused, the caller tries an older state. A fiber
 * finalized at the save is left out: its slot gets a new host fiber when it is used again. */
const char *fiber_rb_check(const void *p, const u64 *live, u32 nlive) {
    const FSnap *s = p;
    if (fib_count < s->fib_count) return "fewer fiber slots than at the save";
    for (u32 i = 0; i < fib_count; i++) {
        if (i < s->fib_count && fibs[i]->running && !s->v[i].f.running) return "a fiber runs now that was switched away at the save";
        if (i >= s->fib_count && fibs[i]->running) return "a fiber made since the save runs now";
    }
    for (u32 i = 0; i < s->fib_count; i++) {
        const FSave *v = &s->v[i];
        if (v->f.finalized) continue;
        if (v->lost) return "a fiber's host stack could not be saved (odd stack pointer)";
        if (v->stack && stack_in_use(v->blk, live, nlive)) return "a fiber's saved host stack is in use now";
    }
    return NULL;
}

void fiber_rb_load(const void *p, const u64 *live, u32 nlive, u32 *skipped) {
    const FSnap *s = p;
    *skipped = 0;
    AcquireSRWLockExclusive(&lock);
    for (u32 i = 0; i < s->fib_count; i++) {
        const FSave *v = &s->v[i];
        Fib *f = fibs[i];
        *f = v->f;
        *f->cpu = v->cpu;
        if (v->stack && stack_in_use(v->blk, live, nlive)) {
            ++*skipped;
            fprintf(stderr, "[rb] load: fiber %u's saved host stack %#llx..%#llx is in use now: not copied back\n",
                    i, *(u64 *)(v->blk + 0x20), *(u64 *)(v->blk + 0x10));
        } else if (v->stack) {
            /* (r23_1: the block's StackLimit (+0x18) is the lowest page the stack has committed, and it only goes down.
             * The saved one put back was higher than what the fiber had committed since; the fiber went below it again
             * with no guard page left to move it, and the next stack probe (__chkstk writes a 0 byte at every page
             * from the limit down) wrote into its own return address: a return into the middle of an instruction.
             * The limit of now is kept when it is the lower one.) */
            u64 limit_now = *(const u64 *)((const u8 *)f->host + 0x18);
            memcpy(f->host, v->blk, RB_FIBER_BLOCK);
            if (limit_now && limit_now < *(u64 *)((u8 *)f->host + 0x18)) *(u64 *)((u8 *)f->host + 0x18) = limit_now;
            memcpy((void *)(uintptr_t)v->rsp, v->stack, v->n);
        }
    }
    /* (the slots made since the save: the state has none of them, and the next new slot would overwrite their
     * entries - record, registers and host fiber left behind at every load. None runs (fiber_rb_check); one a thread
     * was made of (guest 0) is that thread's own and stays as it is) */
    for (u32 i = s->fib_count; FIBER_REUSE && i < fib_count; i++) {
        Fib *f = fibs[i];
        if (!f || !f->guest || !f->host || f->running || npool == MAX_FIBERS) continue;
        fibs[i] = NULL;
        pool[npool++] = f;
        pooled++;
    }
    fib_count = s->fib_count; nspare = s->nspare; started = s->started; reclaim_at = s->reclaim_at; reclaimed = s->reclaimed;
    memcpy(spare, s->spare, sizeof *spare * nspare);
    ReleaseSRWLockExclusive(&lock);
}

void fiber_rb_free(void *p) {
    FSnap *s = p;
    if (!s) return;
    for (u32 i = 0; i < s->fib_count; i++) free(s->v[i].stack);
    free(s->v); free(s->spare); free(s);
}

/* Fibers the game dropped without FinalizeFiber, made spare. Called with the lock held, when no
 * spare is left: only once there are over a thousand slots (a few dozen in normal play), and at
 * most once per 256 fibers started. A FiberType whose memory is gone counts as dropped too - the
 * console would fault on it. */
static void reclaim(void) {
    if (!reclaim_from) reclaim_from = getenv("SSBU_FIBER_RECLAIM_FROM") ? (u32)atoi(getenv("SSBU_FIBER_RECLAIM_FROM")) : 1024;
    if (fib_count < reclaim_from || started < reclaim_at) return;
    reclaim_at = started + (reclaim_from < 256 ? reclaim_from : 256);
    u32 n = 0;
    for (u32 i = 0; i < fib_count; i++) {
        Fib *f = fibs[i];
        u64 context;
        if (!f->guest || f->finalized || f->running || f->spare_on_leave) continue;   /* (guest 0: a thread made a fiber of) */
        if (kernel_read64(f->guest + CONTEXT, &context) && context == f->token) continue;
        make_spare(f);
        n++;
    }
    u64 before = reclaimed;
    reclaimed += n;
    if (n && (before == 0 || (before ^ reclaimed) > before))   /* (the first time, then at each power of two) */
        fprintf(stderr, "[fiber] %llu fibers the game left unfinished taken back so far (%u slots)\n", (unsigned long long)reclaimed, fib_count);
}

/* On the fiber just switched to: the one switched away from has stopped now. (Not inlined: the
 * thread-local must be found again after a switch, which may have moved the fiber to another
 * thread.) */
static __declspec(noinline) void arrived(void) {
    Fib *l = left;
    left = NULL;
    if (!l) return;
    AcquireSRWLockExclusive(&lock);
    if (--l->running == 0 && l->spare_on_leave) {
        l->spare_on_leave = 0;
        make_spare(l);
    }
    ReleaseSRWLockExclusive(&lock);
}

static void WINAPI fiber_main(void *param) {
    Fib *f = param;
    arrived();
    rt_lookup(f->cpu->x[30])(f->cpu);
    rt_fatal("a fiber's entry function returned");
}

/* nn::os::FinalizeFiber(fiber). */
/* signature: 16 words, sha256 8717d5980efb96a8 */
HLE_WRAP(710932f130) {
    u64 guest = c->x[0];
    f_710932f130_orig(c);
    Fib *f = by_token(ld64(guest + CONTEXT));   /* (none if it never stopped) */
    if (!f || f->guest != guest) {   /* finalized from inside itself before it ever stopped: its context still holds InitializeFiber's frame */
        Fib *cur = IsThreadAFiber() ? GetFiberData() : NULL;
        if (!cur || cur->guest != guest) return;   /* (never ran) */
        f = cur;
    }
    AcquireSRWLockExclusive(&lock);
    if (!f->finalized && !f->spare_on_leave) {
        if (f->running) f->spare_on_leave = 1;
        else make_spare(f);
    }
    ReleaseSRWLockExclusive(&lock);
}

HLE(_ZN2nn2os6detail20DispatchFiberContextEPPNS1_22FiberContextForHorizonES4_) {
    u64 save = c->x[0], load = c->x[1], target = ld64(load);

    /* The context being left: this host fiber (converting the thread on first use). */
    Fib *me;
    if (IsThreadAFiber() && GetFiberData()) me = GetFiberData();
    else {
        me = new_fib(c);
        me->host = ConvertThreadToFiberEx(me, FIBER_FLAG_FLOAT_SWITCH);
        if (!me->host) rt_fatal("cannot make a fiber of a guest thread (error %lu)", (unsigned long)GetLastError());
    }
    me->cpu = c;
    st64(save, me->token);

    AcquireSRWLockExclusive(&lock);
    Fib *next = by_token(target);
    int fresh = !next;
    if (fresh) {   /* a fresh fiber: the frame InitializeFiber prepared at `target` - in a spare slot if there is one */
        if (!nspare) reclaim();
        next = nspare ? spare[--nspare] : NULL;   /* (never `me`: spares are not running) */
        if (next) {
            next->token = TOKEN_TAG | ((next->token + (1ull << 32)) & TOKEN_USE) | (next->token & 0xFFFFFFFF);
            next->finalized = 0;
        }
        started++;
    }
    LPVOID again = NULL;   /* (savestates on) the slot's own host fiber, to start over in place */
    if (fresh && !next && npool) {   /* a new slot: one a load set aside, with its registers and its host fiber */
        if (fib_count == MAX_FIBERS) rt_fatal("too many fibers");
        next = pool[--npool];
        pool_taken++;
        next->token = TOKEN_TAG | fib_count;   /* (as new_fib names a new slot) */
        next->finalized = 0; next->spare_on_leave = 0; next->running = 0;
        fibs[fib_count++] = next;
        again = next->host;
    } else if (fresh && next && rb_keep_fibers && FIBER_REUSE) again = next->host;
    if (again) reused_hosts++;
    if (next) next->running++;
    ReleaseSRWLockExclusive(&lock);
    if (fresh) {
        Cpu *n;
        if (next) {
            /* (SSBU_RB: a savestate may need the host fiber again - its block and its stack, where they are: never
             * deleted. Started over in place where that can be done, above; else kept and left behind, as before) */
            if (!rb_keep_fibers && !again) DeleteFiber(next->host);
            n = next->cpu;
        } else {
            n = _aligned_malloc(sizeof *n, 64);
            next = new_fib(n);
        }
        memset(n, 0, sizeof *n);
        n->x[0] = ld64(target);
        for (int r = 19; r <= 30; r++) n->x[r] = ld64(target + 8ull * (r - 18));
        for (int q = 8; q <= 15; q++) memcpy(&n->v[q], P(void, target + 0x70 + 16ull * (q - 8)), 16);
        n->sp = target + FRAME;
        next->guest = load - CONTEXT;
        if (again && rt_fiber_reuse(again, fiber_main, next)) next->host = again;
        else next->host = CreateFiberEx(64 << 10, 64 << 20, FIBER_FLAG_FLOAT_SWITCH, fiber_main, next);
        if (!next->host) rt_fatal("cannot create a host fiber (error %lu)", (unsigned long)GetLastError());
    } else {
        next->cpu->x[0] = 0;   /* what the frame of a suspended context holds in x0 */
    }
    Cpu *n = next->cpu;
    n->thread = c->thread; n->tpidrro = c->tpidrro; n->tpidr = c->tpidr; n->fpcr = c->fpcr; n->fpsr = c->fpsr;
    left = me;
    SwitchToFiber(next->host);
    /* Resumed - possibly on another thread, whose identity the switcher handed us. */
    arrived();
}
