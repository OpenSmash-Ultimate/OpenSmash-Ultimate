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
 * then - it stays where the guest fiber last stopped, and is never switched to again (with a
 * savestate alive it is deleted later: THE STACKS KEPT FOR THE SAVESTATES, below). A fiber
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
#ifndef _WIN32
#include <sys/mman.h>
#endif

#define TOKEN_TAG 0xF1BE000000000000ull
#define TOKEN_USE 0x0000FFFF00000000ull   /* how often the slot was used: an old fiber's token is not the new one's */
#define FRAME 0xF0
#define CONTEXT 0x50                      /* (nn::os::FiberType: where the context is kept) */
#define MAX_FIBERS 16384

typedef struct Host Host;
typedef struct Fib {
    LPVOID host; Cpu *cpu; u64 token; u64 guest;
    Host *made;         /* host's own record below; NULL: a thread's own fiber */
    int finalized;
    int running;        /* threads it runs on, or is being switched to or away from on (lock) */
    int spare_on_leave; /* finalized while running: spare once switched away from */
} Fib;

#ifdef SSBU_STORE_MARKS
void rb_fiber_stack(u64 lo, u64 hi);   /* (hle_rb_marks.h) */
long rt_fiber_no_stack;                 /* (fibers whose stack was not found in their FiberType: none, or marks can't be used) */
#endif
static Fib *fibs[MAX_FIBERS];
static u32 fib_count;
static Fib *spare[MAX_FIBERS];   /* finalized, not running: their slots go to new fibers */
static u32 nspare;
static u64 started, reclaim_at, reclaimed;
static u32 reclaim_from;   /* slots before reclaim looks: 1024 (SSBU_FIBER_RECLAIM_FROM for tests) */
static SRWLOCK lock = SRWLOCK_INIT;
static __declspec(thread) Fib *left;   /* what this thread last switched away from: not running once the switch is done */
volatile int rb_keep_fibers;   /* (rollback netplay, SSBU_RB: hle_rb_state.c sets it once a savestate exists) */

/* ---- THE STACKS KEPT FOR THE SAVESTATES, GIVEN BACK ---- (SSBU_RB_FIBER_FREE, on unless 0: never deleted once a state was made)
 * A savestate names the host fiber of every slot, so while one is alive none may go: a new guest fiber in a spare slot leaves
 * the slot's old one where it is, and a load leaves those made since its state behind. They were never deleted again, in no
 * later match or menu either: some 1,800 to 2,300 a one-minute match with rollbacks, 142 to 174 MB committed and 20 to 24 MB
 * of memory in use, match after match (Windows, six matches in one start), each with 64 MB of address space - on Linux two
 * mappings of the 65,530 a process has.
 * Now every host fiber made here has a record (Host), and with no state alive (fsnaps: the snapshots themselves are counted,
 * whoever holds them) a spare slot's old one is deleted as in a game that never made a state, and those left behind meanwhile
 * go a few at each safe point outside a fight, from the match's end on (fiber_rb_sweep). One goes only when
 *  - no snapshot is alive,
 *  - its slot has another host fiber by now, or the slot is gone (a load to before it was made): no switch can find it,
 *  - and no thread is on it. `on` counts the threads on it or being switched to or away from it, as Fib.running does, but a load
 *    does not put it back to the state's: it says what the threads really stand on.
 * In a fight a state is always alive, and some 2,000 a minute piled up there until its end: 1.2 GB committed in 7 minutes, and on
 * Linux the end of the game ("cannot create a host fiber") after some 16. (SSBU_RB_FIBER_FIGHT, on unless 0: they wait for the
 * fight's end) So a record also says how many snapshots had been taken when its fiber was made and when its slot let it go:
 * those in between name it, no other does. With none of them alive it goes, a few a frame (fiber_rb_sweep_states). Not "let go
 * before the oldest state alive": a player with a good line hardly saves, and the oldest state stays for minutes. */
struct Host { LPVOID fiber; Fib *f; int on; u64 made_no, left_no; };
static Host **hosts;          /* (lock) every one made and not deleted yet */
static u32 nhosts, hosts_cap;
static int fsnaps;            /* (lock) snapshots alive (fiber_rb_save .. fiber_rb_free) */
static int sweep_due;         /* (lock) one was left behind since the last sweep went through */
static u32 sweep_at;          /* (lock) where that sweep is */
static void sweep_wanted(void) { sweep_due = 1; sweep_at = 0; }   /* (lock held) */
static u64 swept, swept_bytes;   /* deleted by the sweeps so far */
#define SNAPS_MAX 80             /* (the ring has 64 at most) */
static u64 snap_no;              /* (lock) snapshots taken so far; the newest one's number. Never set back */
static u64 snaps_no[SNAPS_MAX];  /* (lock) those alive */
static u32 nsnaps_no, snaps_more;   /* (lock) snaps_more: alive with no room above: then every one is taken for named */
static u32 fight_at;             /* (lock) where fiber_rb_sweep_states goes on */
static struct { u32 n, points, most, top, busy; u64 bytes; double ms, worst; } fight_now;   /* (busy: in frames with a rollback) */
static struct { u32 n, steps; u64 bytes; double ms, worst; } sweep_now;
static double sweep_ms_most = 2.0;   /* (ms) a step of the sweep outside a fight begins no more deletions past this */
static __declspec(thread) Host *left_host;   /* what this thread last switched away from, with `left` */
static int fiber_free_want = -1;
static int fiber_free_on(void) {
    if (fiber_free_want < 0) { const char *e = getenv("SSBU_RB_FIBER_FREE"); fiber_free_want = !(e && *e == '0'); }
    return fiber_free_want;
}
static int hosts_kept(void) { return fiber_free_on() ? fsnaps != 0 : rb_keep_fibers; }   /* (lock held) */
static int fight_free_want = -1;
static int fight_free_on(void) {
    if (fight_free_want < 0) { const char *e = getenv("SSBU_RB_FIBER_FIGHT"); fight_free_want = !(e && *e == '0'); }
    return fight_free_want && fiber_free_on();
}
static u64 snap_in(void) {   /* (lock held, and kept until the slots are copied: a fiber made in between would be named and not count so) a snapshot's number */
    fsnaps++;
    u64 no = ++snap_no;
    if (nsnaps_no < SNAPS_MAX) snaps_no[nsnaps_no++] = no; else snaps_more++;
    return no;
}
static void snap_out(u64 no) {   /* (lock held) */
    fsnaps--;
    u32 i = 0;
    while (i < nsnaps_no && snaps_no[i] != no) i++;
    if (i < nsnaps_no) snaps_no[i] = snaps_no[--nsnaps_no]; else snaps_more--;
}
/* (lock held) A snapshot alive has h, which no slot has any more, as a slot's own. */
static int host_in_state(const Host *h) {
    if (snaps_more) return 1;
    for (u32 i = 0; i < nsnaps_no; i++) if (snaps_no[i] > h->made_no && snaps_no[i] <= h->left_no) return 1;
    return 0;
}
/* (lock held) Record i out of the list. */
static void host_out(u32 i) {
    free(hosts[i]);
    if (i < sweep_at) { hosts[i] = hosts[--sweep_at]; i = sweep_at; }   /* (between two steps of a sweep: the last one, not looked at yet, must not go where it has been) */
    hosts[i] = hosts[--nhosts];
}
/* The record of a host fiber just made for f, which this thread switches to next: on it already. */
static void host_made(Fib *f, LPVOID fiber) {
    Host *h = calloc(1, sizeof *h);
    if (!h) rt_fatal("no memory for a host fiber's record");
    h->fiber = fiber; h->f = f; h->on = 1; h->left_no = ~0ull;
    AcquireSRWLockExclusive(&lock);
    h->made_no = snap_no;
    if (nhosts == hosts_cap) {
        u32 cap = hosts_cap ? hosts_cap * 2 : 1024;
        Host **v = realloc(hosts, sizeof *v * cap);
        if (!v) rt_fatal("no memory for the host fibers' records");
        hosts = v; hosts_cap = cap;
    }
    hosts[nhosts++] = h;
    if (nhosts > fight_now.top) fight_now.top = nhosts;
    if (f->made) { f->made->left_no = snap_no; sweep_wanted(); }   /* (the slot's old one, kept for a state or with a thread still on it) */
    f->made = h; f->host = fiber;
    ReleaseSRWLockExclusive(&lock);
}
/* (lock held) f's host fiber, out of the records to be deleted: NULL when it has none of its own or a thread is on it. */
static LPVOID host_take(Fib *f) {
    Host *h = f->made;
    if (!h || h->on) return NULL;
    for (u32 i = nhosts; i--;) if (hosts[i] == h) {
        LPVOID fiber = h->fiber;
        host_out(i);
        f->made = NULL; f->host = NULL;
        return fiber;
    }
    return NULL;
}
static int host_named(const Host *h) {   /* (lock held) a slot's own one still: a switch may find it */
    u64 i = h->f->token & 0xFFFFFFFF;
    return i < fib_count && fibs[i] == h->f && h->f->made == h;
}
/* What a host fiber's stack holds of memory: on Windows what it committed (the block's StackBase - StackLimit), elsewhere what
 * is in memory of its last 256 KB. For the log alone. */
static u64 host_bytes(LPVOID fiber) {
    u64 base = *(const u64 *)((const u8 *)fiber + 0x10);
#ifdef _WIN32
    return base - *(const u64 *)((const u8 *)fiber + 0x18);
#else
    unsigned char in[64] = {0};
    u64 n = 0;
#ifdef __APPLE__
    const u64 page = 0x4000;
    if (mincore((void *)(uintptr_t)(base - 0x40000), 0x40000, (char *)in)) return 0;
#else
    const u64 page = 0x1000;
    if (mincore((void *)(uintptr_t)(base - 0x40000), 0x40000, in)) return 0;
#endif
    for (u32 i = 0; i < 0x40000 / page; i++) n += in[i] & 1;
    return n * page;
#endif
}
/* (hle_rb_core.c, each safe point outside a fight) Up to `most` of those left behind deleted, eight at a time and for some 2 ms
 * (64 at once took 28 ms on a Mac, in the picture of the match's end); how many. */
u32 fiber_rb_sweep(u32 most) {
    LPVOID gone[8];
    u32 n = 0, k, on = 0, over = 0;
    if (fsnaps || !fiber_free_on()) return 0;   /* (looked at again under the lock) */
    if (fight_now.n) {
        fprintf(stderr, "[rb] fiber stacks given back while states were alive: %u (%.1f MB) at %u safe points, %u at most at one, %.1f ms, the longest %.2f ms; at most %u stacks at once; %u of them in frames with a rollback\n",
                fight_now.n, (double)fight_now.bytes / 1e6, fight_now.points, fight_now.most, fight_now.ms, fight_now.worst, fight_now.top, fight_now.busy);
        memset(&fight_now, 0, sizeof fight_now);
    }
    if (!sweep_due) return 0;
    LARGE_INTEGER q, a, b;
    QueryPerformanceFrequency(&q); QueryPerformanceCounter(&a);
    u64 bytes = 0;
    double ms;
    do {
        k = 0;
        AcquireSRWLockExclusive(&lock);
        if (sweep_due && !fsnaps) {
            while (k < 8 && n + k < most && sweep_at < nhosts) {
                Host *h = hosts[sweep_at];
                if (host_named(h)) { sweep_at++; continue; }
                if (h->on) { on++; sweep_at++; continue; }
                gone[k++] = h->fiber;
                host_out(sweep_at);   /* (the last one here: looked at next) */
            }
            if (sweep_at >= nhosts) { sweep_at = 0; sweep_due = 0; over = 1; }
        }
        ReleaseSRWLockExclusive(&lock);
        for (u32 i = 0; i < k; i++) { bytes += host_bytes(gone[i]); DeleteFiber(gone[i]); }   /* (no slot, state or thread has them) */
        n += k;
        QueryPerformanceCounter(&b);
        ms = (double)(b.QuadPart - a.QuadPart) * 1e3 / (double)q.QuadPart;
    } while (k == 8 && !over && n < most && ms < sweep_ms_most);
    swept += n; swept_bytes += bytes;
    sweep_now.n += n; sweep_now.bytes += bytes; sweep_now.steps++; sweep_now.ms += ms;
    if (ms > sweep_now.worst) sweep_now.worst = ms;
    if (over) {
        if (sweep_now.n || on)
            fprintf(stderr, "[rb] fiber stacks kept for the savestates given back: %u (%.1f MB) in %u steps, %.1f ms, the longest %.1f ms; %u left (%u with a thread on them); %llu (%.1f MB) in all so far\n",
                    sweep_now.n, (double)sweep_now.bytes / 1e6, sweep_now.steps, sweep_now.ms, sweep_now.worst, nhosts, on, (unsigned long long)swept, (double)swept_bytes / 1e6);
        memset(&sweep_now, 0, sizeof sweep_now);
    }
    return n;
}

/* (hle_rb_core.c) With states alive: up to `most` (8 at most) of those no state alive has deleted; how many. A few records looked at
 * a call, on from where the last one stopped. In a fight: fiber_rb_sweep_fight, below. */
u32 fiber_rb_sweep_states(u32 most) {
    LPVOID gone[8];
    u32 n = 0;
    if (!fsnaps || !fight_free_on()) return 0;
    if (most > 8) most = 8;
    LARGE_INTEGER q, a, b;
    QueryPerformanceFrequency(&q); QueryPerformanceCounter(&a);
    AcquireSRWLockExclusive(&lock);
    for (u32 looks = nhosts < 256 ? nhosts : 256; looks && n < most; looks--) {
        if (fight_at >= nhosts) fight_at = 0;
        Host *h = hosts[fight_at];
        if (host_named(h) || h->on || host_in_state(h)) { fight_at++; continue; }
        gone[n++] = h->fiber;
        host_out(fight_at);
    }
    ReleaseSRWLockExclusive(&lock);
    if (!n) return 0;
    u64 bytes = 0;
    for (u32 i = 0; i < n; i++) { bytes += host_bytes(gone[i]); DeleteFiber(gone[i]); }   /* (no slot, state or thread has them) */
    QueryPerformanceCounter(&b);
    double ms = (double)(b.QuadPart - a.QuadPart) * 1e3 / (double)q.QuadPart;
    swept += n; swept_bytes += bytes;
    fight_now.n += n; fight_now.bytes += bytes; fight_now.points++; fight_now.ms += ms;
    if (n > fight_now.most) fight_now.most = n;
    if (ms > fight_now.worst) fight_now.worst = ms;
    return n;
}
/* (hle_rb_core.c, an online fight's frame, once its pads are sent) How many go in it. Two a frame keep up with rollbacks of some
 * 8 frames; not with 15 frames run again every third one: some 1.9 stacks a frame then, and 1.3 given back. So the more wait, the
 * more go, in frames without a rollback only: some 0.04 ms each. In a frame with one (busy) none, but past FIGHT_FULL, where eight
 * go in every frame: with a rollback in each there is no other, and Linux ends at some 32,000 (two mappings each). By how many wait
 * and not by the rollbacks' depth: deep ones with quiet frames between leave none behind. SSBU_RB_FIBER_SCALE=0: two, never busy. */
#ifndef FIGHT_FULL
#define FIGHT_FULL 8000
#endif
static int fight_scale_want = -1;
static u32 fight_share(u32 waiting, int busy) {
    if (fight_scale_want < 0) { const char *e = getenv("SSBU_RB_FIBER_SCALE"); fight_scale_want = !(e && *e == '0'); }
    if (!fight_scale_want) return busy ? 0 : 2;
    if (waiting > FIGHT_FULL) return 8;
    return busy ? 0 : waiting > 512 ? 8 : waiting > 128 ? 4 : 2;
}
u32 fiber_rb_sweep_fight(int busy) {
    AcquireSRWLockShared(&lock);
    u32 waiting = nhosts > fib_count ? nhosts - fib_count : 0;   /* (about: a slot has one of its own at most) */
    ReleaseSRWLockShared(&lock);
    u32 n = fight_share(waiting, busy);
    if (n) n = fiber_rb_sweep_states(n);
    if (busy) fight_now.busy += n;
    return n;
}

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

void fiber_host_counts(u32 *alive, u64 *back, u64 *bytes) {   /* (the status lines) host fibers made and not deleted; given back by the sweeps */
    AcquireSRWLockShared(&lock);
    *alive = nhosts; *back = swept; *bytes = swept_bytes;
    ReleaseSRWLockShared(&lock);
}

void fiber_counts(u32 *slots, u32 *finalized, u64 *made) {
    AcquireSRWLockShared(&lock);
    *slots = fib_count;
    *finalized = nspare;
    *made = started;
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
typedef struct FSnap { u32 fib_count, nspare; Fib **spare; u64 started, reclaim_at, reclaimed; FSave *v; u64 bytes, no; u32 vcap; } FSnap;   /* vcap: SSBU_RB_KPOOL */
/* SSBU_RB_KPOOL=1 (OpenSmash runtime round 5, default off; kernel.c's too): a freed state's records (FSnap and its array of FSave,
 * some KB a fiber slot) are kept, up to FPOOL_MAX, and the next save fills them again: a calloc of the array at every save, fresh
 * from the system, cost ~0.15-0.2 ms a save in a fight. */
#define FPOOL_MAX 4
static FSnap *fpool[FPOOL_MAX];
static int fpool_n, fpool_want = -1;
static SRWLOCK fpool_lock = SRWLOCK_INIT;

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
    if (fpool_want < 0) { const char *e = getenv("SSBU_RB_KPOOL"); fpool_want = !(e && *e == '0'); }   /* (test/os-opt: on by default) */
    FSnap *s = NULL;
    if (fpool_want) { AcquireSRWLockExclusive(&fpool_lock); if (fpool_n) s = fpool[--fpool_n]; ReleaseSRWLockExclusive(&fpool_lock); }
    FSave *keep_v = s ? s->v : NULL; u32 keep_cap = s ? s->vcap : 0;
    if (s) memset(s, 0, sizeof *s); else s = calloc(1, sizeof *s);
    AcquireSRWLockExclusive(&lock);
    s->no = snap_in();   /* (from here on nothing it names is deleted) */
    s->fib_count = fib_count; s->nspare = nspare; s->started = started; s->reclaim_at = reclaim_at; s->reclaimed = reclaimed;
    s->spare = malloc(sizeof *s->spare * (nspare + 1));
    memcpy(s->spare, spare, sizeof *spare * nspare);
    if (keep_v && keep_cap >= fib_count + 1) { s->v = keep_v; s->vcap = keep_cap; memset(s->v, 0, sizeof *s->v * (fib_count + 1)); }
    else { free(keep_v); s->v = calloc(fib_count + 1, sizeof *s->v); s->vcap = fib_count + 1; }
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
    ReleaseSRWLockExclusive(&lock);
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
        if (f->made && f->made != v->f.made) f->made->left_no = snap_no;   /* (the one back is named by its slot again: its own number counts once that lets it go) */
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
    for (u32 i = s->fib_count; i < fib_count; i++) if (fibs[i]->made) fibs[i]->made->left_no = snap_no;
    fib_count = s->fib_count; nspare = s->nspare; started = s->started; reclaim_at = s->reclaim_at; reclaimed = s->reclaimed;
    memcpy(spare, s->spare, sizeof *spare * nspare);
    sweep_wanted();   /* (the host fibers made since that state: no slot has them any more) */
    ReleaseSRWLockExclusive(&lock);
}

void fiber_rb_free(void *p) {
    FSnap *s = p;
    if (!s) return;
    AcquireSRWLockExclusive(&lock); snap_out(s->no); ReleaseSRWLockExclusive(&lock);
    for (u32 i = 0; i < s->fib_count; i++) free(s->v[i].stack);
    free(s->spare); s->spare = NULL;
    if (fpool_want > 0) {
        AcquireSRWLockExclusive(&fpool_lock);
        if (fpool_n < FPOOL_MAX) { fpool[fpool_n++] = s; s = NULL; }
        ReleaseSRWLockExclusive(&fpool_lock);
        if (!s) return;
    }
    free(s->v); free(s);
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
void fp_look(void *kthread, const char *where, u32 n);   /* (kernel.c) */
static __declspec(noinline) void arrived(void) {
    Fib *l = left;
    Host *lh = left_host;
    left = NULL; left_host = NULL;
    if (!l) return;
    AcquireSRWLockExclusive(&lock);
    if (lh && !--lh->on && !host_named(lh)) sweep_wanted();   /* (a sweep left it for this thread) */
    if (--l->running == 0 && l->spare_on_leave) {
        l->spare_on_leave = 0;
        make_spare(l);
    }
    ReleaseSRWLockExclusive(&lock);
}

#ifndef __APPLE__
/* (a crash report, host.c) the guest registers of the fiber this thread is on; NULL: on none */
Cpu *rt_fiber_cpu(void) {
    Fib *f = IsThreadAFiber() ? GetFiberData() : NULL;
    return f ? f->cpu : NULL;
}
#endif
static void WINAPI fiber_main(void *param) {
    Fib *f = param;
    arrived();
    fp_look(f->cpu->thread, "a fiber's start", 0);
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

    LPVOID old = NULL;
    AcquireSRWLockExclusive(&lock);
    Fib *next = by_token(target);
    int fresh = !next;
    if (fresh) {   /* a fresh fiber: the frame InitializeFiber prepared at `target` - in a spare slot if there is one */
        if (!nspare) reclaim();
        next = nspare ? spare[--nspare] : NULL;   /* (never `me`: spares are not running) */
        if (next) {
            next->token = TOKEN_TAG | ((next->token + (1ull << 32)) & TOKEN_USE) | (next->token & 0xFFFFFFFF);
            next->finalized = 0;
            if (!hosts_kept()) old = host_take(next);   /* (else a savestate may need it again: fiber_rb_sweep) */
        }
        started++;
    } else if (next->made) next->made->on++;
    if (next) next->running++;
    ReleaseSRWLockExclusive(&lock);
    if (fresh) {
        Cpu *n;
        if (next) {
            if (old) DeleteFiber(old);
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
#ifdef SSBU_STORE_MARKS
        /* (its stores to its stack set no marks: the savestates take those pages whole. FiberType holds the stack's start and size.
         * Not found: nothing tells which pages, so no save goes by the marks from here on) */
        for (u32 o = 0; o + 16 <= CONTEXT; o += 8) {
            u64 at = ld64(next->guest + o), size = ld64(next->guest + o + 8);
            if (size >= 0x400 && size <= 16u << 20 && at < target && at + size >= n->sp && at + size - n->sp < 0x100) { rb_fiber_stack(at, at + size); break; }
            if (o + 24 > CONTEXT) { rt_fiber_no_stack++; rt_marks_refuse("a fiber whose stack is not where the others' are", "hle_fiber.c"); }
        }
#endif
        LPVOID fiber = CreateFiberEx(64 << 10, 64 << 20, FIBER_FLAG_FLOAT_SWITCH, fiber_main, next);
        if (!fiber) rt_fatal("cannot create a host fiber (error %lu)", (unsigned long)GetLastError());
        host_made(next, fiber);
    } else {
        next->cpu->x[0] = 0;   /* what the frame of a suspended context holds in x0 */
    }
    Cpu *n = next->cpu;
    n->thread = c->thread; n->tpidrro = c->tpidrro; n->tpidr = c->tpidr; n->fpcr = c->fpcr; n->fpsr = c->fpsr;
    left = me;
    left_host = me->made && me->made->fiber == GetCurrentFiber() ? me->made : NULL;   /* (not the one it is on: that one is never taken for left) */
    SwitchToFiber(next->host);
    /* Resumed - possibly on another thread, whose identity the switcher handed us. */
    arrived();
    fp_look(c->thread, "a fiber going on", 0);
}
