/* Rollback netplay (SSBU_RB), M2: a whole savestate, saved and loaded at the frame safe point
 * (hle_rb_core.c; docs/TECHNICAL.md, "Rollback netplay (SSBU_RB)"). From Piaka11's WindowSmash PR #103.
 *
 * The game's state is its guest memory plus host state that holds guest values:
 *  - every guest thread's host stack and registers. The recompiled code keeps guest registers in
 *    C locals, so a host stack is game state;
 *  - every switched-away fiber's host stack and Windows fiber block (hle_fiber.c);
 *  - the kernel's tables and every thread's guest registers (kernel.c);
 *  - the setjmp records (hle_setjmp.c).
 *
 * THE HOLD. rb_hold is set and every guest thread is woken from kwait; each one, at its next wait,
 * parks in rb_park_thread. There it records its registers (RtlCaptureContext) and its stack base,
 * then waits. Its stack above the recorded Rsp stays as it is while it waits, so a save copies it.
 *
 * A LOAD puts each parked thread back where it was at the save, even if it parked from another
 * wait now. Its stack may be in use (its waiting frames lie where the saved bytes go), so each
 * thread first moves onto a scratch stack of its own (a context restored with Rsp there). Then the
 * main thread restores memory, the kernel, the fibers and the setjmp records, and lets the threads
 * copy their saved stacks and restore their saved registers. They resume inside rb_park_thread,
 * as at the save, and wait again. The main thread does the same with its own stack and lands in
 * rb_save after its RtlCaptureContext; rb_resumed tells it a load brought it there.
 *
 * Refused (nothing changed) when: the guest threads differ from the save, a thread is on another
 * fiber than at the save, the safe point's stack pointer differs, or not every thread parks
 * within SSBU_RB_PARK_MS (default 500).
 *
 * Host state left out (M2 watches what that costs): GPU objects (caches follow the guest memory
 * through write-watch), audio queues, open files, nvmap handles, IPC sessions, the clock. */
/* macOS (arm64, 16 KB pages): the registers are macos/fiber_arm64.S's, guest addresses are RT_MEMBASE below the host's
 * (G2H, H2G), and memory is protected a host page - four guest pages - at a time (SM_HP, below). */
#if defined(_WIN32) || defined(__linux__) || defined(__APPLE__)
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#include <emmintrin.h>

#include "host.h"
#include "cpu_count.h"
#include "gpu.h"
#include "hle_rb_movie.h"

extern int rb_log;   /* (hle_rb_core.c) */

void kernel_rb_census(const void *self, u32 *alive, u32 *waiting, u32 *sleeping, u64 *busy, u32 max, u32 *nbusy);
void kernel_rb_wake_all(void);
u32 kernel_rb_list(const void *self, void **kthread, u64 *id, u64 *entry, unsigned long *tid, u32 max);
int profile_dump_some(const unsigned long *tids, unsigned n, void (*line)(const char *text));   /* (debug_profile.c) */
const char *rt_describe(u64 addr, char *buf, size_t n);   /* (host.c) */
void *kernel_rb_save(void);
const char *kernel_rb_check(const void *p);
u32 kernel_rb_left(const void *state), kernel_rb_leaving(void);   /* (kernel.c, "late ends") */
void kernel_rb_let_go(void *const *states, int n);
void nv_rb_closed_drop(void);   /* (hle_nv.c: the device files closed in the fight) */
void nv_rb_closed_save(u64 at[8]);
void nv_rb_closed_load(const u64 at[8]);
void kernel_rb_load(const void *p);
void kernel_rb_free(void *p);   /* (kernel.c: a state's snapshot let go, SSBU_RB_KPOOL) */
void kernel_rb_load_done(void);   /* (kernel.c: SSBU_RB_LOAD_SIGNALS, signals during a load wake their waiters at its end) */
u32 kernel_rb_regions(u64 (*out)[2], u32 max);
void *fiber_rb_save(u64 *bytes, u32 *suspended, const u64 *live, u32 nlive, u32 *in_use);
const char *fiber_rb_check(const void *p, const u64 *live, u32 nlive);
void *ipc_rb_save(void);
void ipc_rb_load(const void *p);
void ipc_rb_free(void *p);
u64 fs_rb_mark(void);
int fs_rb_closed_since(u64 mark, const void *fs);
void *fs_rb_save(void);
int fs_rb_load(const void *fs, u64 mark);
int kernel_rb_strict(void);
void kernel_mem_event(char kind, u64 addr, u64 size);   /* (kernel.c: the memory map's changes, for a crash report) */
/* (a load's decommits and recommits: one entry each a load, the range they fell in, so they don't push the game's own
 * changes out of kernel.c's ring) */
static u64 ld_ev[3][2];   /* [L, R, M][lo, hi], guest (M: kept committed instead, SSBU_RB_DCDEFER) */
static void ld_ev_note(int k, const void *p) {
    u64 g = H2G(p);
    if (!ld_ev[k][1] || g < ld_ev[k][0]) ld_ev[k][0] = g;
    if (g + 0x1000 > ld_ev[k][1]) ld_ev[k][1] = g + 0x1000;
}
static void ld_ev_flush(void) {
    for (int k = 0; k < 3; k++)
        if (ld_ev[k][1]) { kernel_mem_event("LRM"[k], ld_ev[k][0], ld_ev[k][1] - ld_ev[k][0]); ld_ev[k][0] = ld_ev[k][1] = 0; }
}
/* (kernel.c, SSBU_RB_DCDEFER) 1: page p, which the loaded state did not have, stays committed during the rollback
 * fight (the game sees it as given back: the loaded memory map has no region there; zeros when it maps it again) */
int kernel_rb_keep_page(void *p);
void fiber_rb_load(const void *p, const u64 *live, u32 nlive, u32 *skipped);
void fiber_rb_free(void *p);
void *setjmp_rb_save(u32 *count);
void setjmp_rb_load(const void *p);
void setjmp_rb_free(void *p);
void *vi_rb_save(void);
void vi_rb_load(const void *p);
void *audio_rb_save(void);
void *net_rb_save(void);            /* (hle_net.c: the sockets' datagrams and NEX's streams) */
void net_rb_load(const void *p);
void audio_rb_load(const void *p);
/* (hle_rb_map.c: the state map by owner - the allocations left out, and the census) */
extern volatile long rb_map_gen;
u64 rb_map_skip_pages(u64 *bits);
int rb_map_active(void);
void *rb_map_save(const void *oldest);
void rb_map_load(const void *p);
void rb_map_free(void *p);
int rb_map_census_want(long long fight_save);
void rb_map_census_page(u64 a, int steady, int written, int gpu, int left_out);
void rb_map_census_end(void);
void rb_map_report(void);

extern volatile int rb_hold;          /* (kernel.c: guest threads park in kwait while it is set) */
extern void (*kernel_rb_park)(void *kthread);
extern volatile int rb_keep_fibers;   /* (hle_fiber.c) */

#define SCRATCH (256u << 10)
/* a thread's record in a saved state */
typedef struct ThrSave { CONTEXT saved; u64 saved_base; void *saved_fiber; u8 *stack; u64 n; int in_save, asleep; } ThrSave;   /* asleep: saved where it slept (rb_presleep), not parked */
typedef struct RbThread {
    void *kthread;
    LONG at;                     /* its index in recs[] */
    CONTEXT now;                 /* recorded at each park */
    u64 base;                    /* its stack's base (TEB) at that park */
    void *fiber;                 /* the fiber it is on then (NULL: not a fiber) */
    void *home;                  /* (M7) the fiber it was on at its first park: its own, outside any job */
    u8 *scratch;
    volatile int in_park, abort;  /* in_park: the hold it waits in now, in rb_park_thread (hold_no; 0: none) */
    struct ThrSave *ld;          /* a load: what this thread goes back to (the state's record of it) */
#ifdef __linux__
    CONTEXT pre;                 /* where it is in kwait, noted before each sleep there (rb_presleep) */
    volatile int in_sleep, resumed;   /* in_sleep: the hold that counted it as parked asleep; resumed: a load put it back at `pre` */
#endif
} RbThread;

static RbThread *recs[KERNEL_THREADS];
/* 1 once the thread has ended: its record stays in its place (a state's thread records go by it) and every loop passes by it */
static volatile u8 rec_gone[KERNEL_THREADS];
static volatile LONG nrecs, on_scratch, copied;
/* nrecs, for a loop over recs[]: the records up to it are written (an ARM processor may show the two in another order) */
static LONG rec_count(void) { return __atomic_load_n(&nrecs, __ATOMIC_ACQUIRE); }
static SRWLOCK recs_lock = SRWLOCK_INIT;
#ifndef __APPLE__
static HANDLE release_ev[2], load_ev, copy_ev;
static void park_events(void) {
    for (int i = 0; i < 2; i++) release_ev[i] = CreateEventA(NULL, TRUE, FALSE, NULL);
    load_ev = CreateEventA(NULL, TRUE, FALSE, NULL);
    copy_ev = CreateEventA(NULL, TRUE, FALSE, NULL);
}
static void park_set(HANDLE e) { SetEvent(e); }
static void park_reset(HANDLE e) { ResetEvent(e); }
static void park_wait_copy(void) { WaitForSingleObject(copy_ev, INFINITE); }
static int park_wait(LONG k) {   /* 0: hold k released, 1: a load */
    HANDLE h[2] = {release_ev[k & 1], load_ev};
    return WaitForMultipleObjects(2, h, FALSE, INFINITE) != WAIT_OBJECT_0;
}
#else
/* (macOS: all of them on one word the threads sleep on - WaitForMultipleObjects polls there, a millisecond at a time) */
enum { load_ev = 1, copy_ev = 2 };
static const int release_ev[2] = {4, 8};
static volatile int park_on, park_seq;
static void park_events(void) {}
static void park_set(int e) {
    __atomic_fetch_or(&park_on, e, __ATOMIC_SEQ_CST);
    __atomic_add_fetch(&park_seq, 1, __ATOMIC_SEQ_CST);
    rt_futex_wake(&park_seq, 1);
}
static void park_reset(int e) { __atomic_fetch_and(&park_on, ~e, __ATOMIC_SEQ_CST); }
static int park_wait_for(int want) {
    for (;;) {
        int seq = __atomic_load_n(&park_seq, __ATOMIC_SEQ_CST), on = __atomic_load_n(&park_on, __ATOMIC_SEQ_CST) & want;
        if (on) return on;
        rt_futex_wait(&park_seq, seq, INFINITE);
    }
}
static void park_wait_copy(void) { park_wait_for(copy_ev); }
static int park_wait(LONG k) { return !(park_wait_for(release_ev[k & 1] | load_ev) & release_ev[k & 1]); }
#endif
/* Each hold has a number, and a thread is parked in this hold only if it parked in it: a thread the hold before let go, which has not
 * run since, still has that one's number and is waited for (before, its flag was still up and it counted, then ran during the
 * save). The holds use the two release events in turn: the one before stays set, so such a thread gets through even now. */
static volatile LONG hold_no = 1;
static __declspec(thread) RbThread *mine;
/* Linux: a save's hold leaves the threads asleep in kwait asleep (some 20 of 24): waking each only for it to park, and again
 * at the release, was most of a hold's 0.6 ms, and 40 wakes on four processors after it. Before it sleeps a thread notes where
 * it is (kernel.c kwait, rb_presleep), with the kernel's lock held; the hold counts it as parked there, under the same lock. It
 * runs nothing of the guest's before that lock is its own again, and then finds the hold and parks. A load still wakes them all: they
 * must leave their stacks. SSBU_RB_ASLEEP=0: every thread woken, as on the other systems. */
#ifdef __linux__
static int asleep_here(const RbThread *t) { return t->in_sleep == hold_no; }
static const CONTEXT *ctx_of(const RbThread *t) { return asleep_here(t) ? &t->pre : &t->now; }
#else
#define asleep_here(t) 0
#define ctx_of(t) (&(t)->now)
#endif
/* (the thread's registers are written before in_park says that it is parked, and read after it) */
static int in_park_of(const RbThread *t) { return __atomic_load_n(&t->in_park, __ATOMIC_ACQUIRE); }
static int parked(const RbThread *t) { return in_park_of(t) == hold_no || asleep_here(t); }
static double park_limit_ms = 500;
double rb_park_quick_ms;   /* (the GO! freeze: > 0, a hold that waits only this long and says nothing when it gives up) */

static double now_ms(void) {
    static LARGE_INTEGER f;
    LARGE_INTEGER t;
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t);
    return (double)t.QuadPart * 1000.0 / (double)f.QuadPart;
}

/* Between two looks at a count other threads are about to reach. macOS: sched_yield lowers this thread below every other
 * for up to 10 ms there, so on a busy Mac a load took 10-30 ms more; the processor's own pause for the first looks. */
#ifdef __APPLE__
static void spin_look(u32 *looks) {
    if ((*looks)++ < 200) for (int i = 0; i < 40; i++) YieldProcessor();
    else SwitchToThread();
}
#else
static void spin_look(u32 *looks) { (void)looks; SwitchToThread(); }
#endif

static void *current_fiber(void) { return IsThreadAFiber() ? GetCurrentFiber() : NULL; }
static u64 stack_base(void) { return (u64)((NT_TIB *)NtCurrentTeb())->StackBase; }

/* The thread's stack limits in its TEB, set to the scratch stack while it runs there and back to its own before it leaves.
 * With Control Flow Guard on for the process (this exe is built without it, but Windows' exploit protection can force it on)
 * RtlRestoreContext checks the new stack pointer against these limits and ends the process with a fail-fast (0xC0000409, code
 * 13: no handler runs, nothing is logged): the first load of a fight ended the game. */
#ifdef _WIN32
static __declspec(thread) void *own_stack[2];   /* StackBase, StackLimit */
static void limits_scratch(u8 *scratch) {
    NT_TIB *tib = (NT_TIB *)NtCurrentTeb();
    own_stack[0] = tib->StackBase; own_stack[1] = tib->StackLimit;
    tib->StackBase = scratch + SCRATCH; tib->StackLimit = scratch;
}
static void limits_own(void) {
    NT_TIB *tib = (NT_TIB *)NtCurrentTeb();
    tib->StackBase = own_stack[0]; tib->StackLimit = own_stack[1];
}
#else
static void limits_scratch(u8 *scratch) { (void)scratch; }
static void limits_own(void) { }
#endif

/* A context that runs fn(arg) on the top of a scratch stack (as if just called: Rsp 8 mod 16, with
 * its home space). fn never returns. */
static void run_on_scratch(const CONTEXT *like, u8 *scratch, void (*fn)(void *), void *arg) {
    static __declspec(thread) CONTEXT c;   /* (not on the stack being left) */
    c = *like;
    u64 top = ((u64)(uintptr_t)(scratch + SCRATCH)) & ~15ull;
#ifdef __APPLE__
    c.Rsp = top;   /* (arm64: always 16-aligned; the frame chain ends here) */
    c.X19to30[10] = c.X19to30[11] = 0;
#else
    c.Rsp = top - 0x38;
#endif
    c.Rip = (u64)(uintptr_t)fn;
#ifdef _WIN32
    c.Rcx = (u64)(uintptr_t)arg;
#else
    c.Rdi = (u64)(uintptr_t)arg;   /* (System V: the first argument) */
#endif
    c.ContextFlags = CONTEXT_FULL;
    limits_scratch(scratch);
    RtlRestoreContext(&c, NULL);
}

static void thread_on_scratch(void *p) {
    RbThread *t = p;
    InterlockedIncrement(&on_scratch);
    park_wait_copy();
    if (t->abort) { InterlockedIncrement(&copied); limits_own(); RtlRestoreContext(&t->now, NULL); }
    memcpy((void *)(uintptr_t)t->ld->saved.Rsp, t->ld->stack, t->ld->n);
#ifdef __linux__
    t->resumed = t->ld->asleep;
#endif
    InterlockedIncrement(&copied);   /* (after this, copy_ev may be reset: this thread no longer waits on it) */
    limits_own();
    RtlRestoreContext(&t->ld->saved, NULL);
}

static RbThread *my_record(void *kthread) {
    RbThread *t = mine;
    if (!t) {
        t = calloc(1, sizeof *t);
        t->kthread = kthread;
        t->scratch = VirtualAlloc(NULL, SCRATCH, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (!t->scratch) rt_fatal("rollback: no memory for a guest thread's record");
        AcquireSRWLockExclusive(&recs_lock);
        if (nrecs >= (LONG)(sizeof recs / sizeof *recs)) {   /* (never past the table's end: that would write over what follows it) */
            ReleaseSRWLockExclusive(&recs_lock);
            rt_fatal("rollback: too many guest threads have been held");
        }
        t->at = nrecs;
        recs[nrecs] = t;
        InterlockedIncrement(&nrecs);
        ReleaseSRWLockExclusive(&recs_lock);
        mine = t;
    }
    t->base = stack_base();
    t->fiber = current_fiber();
    if (!t->home) t->home = t->fiber;
    return t;
}
void rb_thread_record(void *kthread) { my_record(kthread); }   /* (kernel.c SSBU_THREAD_TEST, a test) */
/* kernel.c exit_thread, on the thread itself just before it counts as ended: it runs, so no hold is complete now and no save or
 * load at work, and it parks no more. -> its scratch stack, which it gives back to the system once it has ended (256 KB a thread,
 * for a session's hundreds; not here: a hold may be waiting for it). */
void *rb_thread_ended(void) {
    RbThread *t = mine;
    if (!t) return NULL;
    mine = NULL;
    rec_gone[t->at] = 1;
    void *scratch = t->scratch;
    t->scratch = NULL;
    return scratch;
}
/* kernel.c kwait, during a hold (the kernel's lock not held). */
void rb_park_thread(void *kthread) {
    RbThread *t = my_record(kthread);
    RtlCaptureContext(&t->now);
    /* (a load resumes here, with this frame as at the save) */
    t = mine;
    LONG k = hold_no;
    __atomic_store_n(&t->in_park, k, __ATOMIC_RELEASE);
    for (;;) {
        if (!park_wait(k)) break;
        run_on_scratch(&t->now, t->scratch, thread_on_scratch, t);
    }
    __atomic_store_n(&t->in_park, 0, __ATOMIC_RELEASE);
}

#ifdef __linux__
/* (kernel.c kwait, before a sleep, the kernel's lock held) Where to note the thread's place; and after that noted place, whether
 * it came there by a load (then the lock is not held and the hold still on: it parks until the end of it). */
static int asleep_want = -1;
static CONTEXT *rb_presleep(void *kthread) {
    RbThread *t = my_record(kthread);
    t->resumed = 0;
    return &t->pre;
}
static int rb_resumed_asleep(void) {
    RbThread *t = mine;
    if (!t->resumed) return 0;
    t->resumed = 0;
    rb_park_thread(t->kthread);
    return 1;
}
extern CONTEXT *(*kernel_rb_presleep)(void *kthread);
extern int (*kernel_rb_resumed)(void);
void kernel_rb_wake_some(int (*asleep)(void *kthread));
static int hold_asleep;   /* (a save's hold: the threads asleep stay so) */
static int count_asleep(void *kthread) {   /* (the kernel's lock held, the thread in its sleep in kwait) */
    for (LONG i = 0, nr = rec_count(); i < nr; i++)
        if (!rec_gone[i] && recs[i]->kthread == kthread) { if (!recs[i]->pre.Rsp) return 0; recs[i]->in_sleep = hold_no; return 1; }
    return 0;
}
#endif
/* ---------------------------------------------------------------- the hold */
static u32 others(void *self) {
    u32 alive, waiting, sleeping, nbusy; u64 busy[1];
    kernel_rb_census(self, &alive, &waiting, &sleeping, busy, 0, &nbusy);
    return alive;
}

/* Records of threads parked now, other than self's. */
static u32 parked_now(void *self) {
    u32 n = 0;
    for (LONG i = 0, nr = rec_count(); i < nr; i++) if (!rec_gone[i] && recs[i]->kthread != self && parked(recs[i])) n++;
    return n;
}

#ifndef __APPLE__
/* for host.c's crash report (crash_state): a load under way, the last one's save */
static volatile int load_on;
static long long load_seq;
static void crash_state(char *b, size_t n, const void *kthread);
extern void (*rt_crash_state_hook)(char *b, size_t n, const void *kthread);
#define CRASH_NOTE(x) (x)
#else
#define CRASH_NOTE(x) ((void)0)
#endif
static void release(void) {
    CRASH_NOTE(load_on = 0);
    rb_hold = 0;
    park_set(release_ev[hold_no & 1]);
}

/* A hold that failed (the first few of a run): which guest threads did not park, and where each one is. The hold is
 * still on: a thread that parks meanwhile shows rb_park_thread in its stack. (r16_3: one thread of 22 did not park in
 * 500 ms at the set-up and through a fight's first 70 frames, each of those a 500 ms wait: which one was not known.) */
static void hold_line(const char *text) { fprintf(stderr, "[rb]   %s", text); }
static LONG hold_reports_max = 3;   /* (SSBU_RB_HOLD_REPORT=<n>: n reports, and of the short holds before a fight too) */
static int hold_report_short;
static double hold_slow_ms;             /* (SSBU_RB_HOLD_SLOW=<ms>, a test: who is not parked yet after that long, though the hold goes on) */
static void hold_report(void *self) {
    static void *kt[64]; static u64 id[64], entry[64]; static unsigned long tid[64];
    static volatile LONG reports;
    if (InterlockedIncrement(&reports) > hold_reports_max) return;
    u32 n = kernel_rb_list(self, kt, id, entry, tid, 64), nbusy = 0;
    unsigned long busy[64];
    char name[160];
    for (u32 i = 0; i < n; i++) {
        int parked = 0;
        for (LONG r = 0, nr = rec_count(); r < nr; r++) if (!rec_gone[r] && recs[r]->kthread == kt[i] && in_park_of(recs[r]) == hold_no) { parked = 1; break; }
        if (parked) continue;
        fprintf(stderr, "[rb] hold: guest thread %llu (host thread %lu, entry %s) not parked\n", id[i], tid[i], rt_describe(entry[i], name, sizeof name));
        busy[nbusy++] = tid[i];
    }
    profile_dump_some(busy, nbusy, hold_line);
}

/* Every other guest thread parked, or 0 (released again) when not within the limit. */
static void gdef_settle(void);
static int gdef_hold_keeps;   /* (a load's hold: it decides about the newest save's GPU part itself, once it goes ahead) */
static int hold(void *self, u32 *n) {
    if (!gdef_hold_keeps) gdef_settle();
    static int made;
    if (!made) {
        made = 1;
        park_events();
        const char *e = getenv("SSBU_RB_PARK_MS");
        if (e && *e) park_limit_ms = atof(e);
        e = getenv("SSBU_RB_HOLD_REPORT");
        if (e && atoi(e) > 0) { hold_reports_max = atoi(e); hold_report_short = 1; }
        e = getenv("SSBU_RB_HOLD_SLOW");
        if (e) hold_slow_ms = atof(e);
        kernel_rb_park = rb_park_thread;   /* (kernel.c's kwait parks here while rb_hold is set) */
#ifdef __linux__
        e = getenv("SSBU_RB_ASLEEP");
        asleep_want = !(e && *e == '0');
        kernel_rb_resumed = rb_resumed_asleep;
        if (asleep_want) kernel_rb_presleep = rb_presleep;
#endif
#ifndef __APPLE__
        rt_crash_state_hook = crash_state;
#endif
    }
    park_reset(release_ev[(hold_no + 1) & 1]);
    InterlockedIncrement(&hold_no);   /* (before rb_hold: a thread that sees the hold parks in it) */
    rb_hold = 1;
#ifdef __linux__
    if (asleep_want > 0 && hold_asleep) kernel_rb_wake_some(count_asleep);
    else
#endif
    kernel_rb_wake_all();
    *n = others(self);
    double t0 = now_ms();
    u32 looks = 0;
    double counted = t0;
    double limit = rb_park_quick_ms > 0 ? rb_park_quick_ms : park_limit_ms;
    int slow_said = hold_slow_ms <= 0;
    for (;;) {
        if (parked_now(self) >= *n) {
            /* (counted once more: a thread started after the last count, by one that then parked, still runs - the hold was
             * complete without it. The one that started it is parked by now, so none is missed here.) */
            u32 now = others(self);
            if (now == *n) break;
            *n = now; counted = now_ms();
        }
        if (now_ms() - t0 > limit) {
            if (rb_park_quick_ms <= 0) fprintf(stderr, "[rb] hold: %u of %u threads parked within %.0f ms: not now\n", parked_now(self), *n, limit);
            if (limit >= 50 || hold_report_short) hold_report(self);
            release();
            return 0;
        }
        /* (a thread that was still ending when they were counted never parks: without a new count now and then the hold waited
         * for it until the limit, 500 ms, and gave up) */
        if (now_ms() - counted > 1) { *n = others(self); counted = now_ms(); }
        if (!slow_said && now_ms() - t0 > hold_slow_ms) { slow_said = 1; hold_report(self); }
        spin_look(&looks);
    }
    if (hold_slow_ms > 0 && now_ms() - t0 > hold_slow_ms) fprintf(stderr, "[rb] hold: SLOW, %.1f ms\n", now_ms() - t0);
    return 1;
}

/* ---------------------------------------------------------------- guest memory (M3: by chunks)
 * The savestate's copy of guest memory (the shadow) is kept from one save to the next, in 2 MB
 * chunks of the guest's address space, each with a bit per page: present, that is committed and
 * read-write in one of the guest's own regions (kernel.c's memory map) when memory last matched
 * the shadow. A save copies into the shadow, and a load copies back, only:
 *  - the present pages written since: the alias area (game heap, GPU memory) through the
 *    renderer's write-watch stamps (gpu_d3d11.c watch_rb_take / watch_rb_next), so its own news
 *    about textures stays its own; the heap, stack, thread-local and module areas through their own
 *    write watch (kernel.c and host.c reserve them with MEM_WRITE_WATCH in this build); anything
 *    else compared with the shadow;
 *  - the pages committed or decommitted since (kernel.c rb_mem_changed, which host.c's module
 *    loads note too: a page decommitted and committed again is zeros, with no write seen). A save
 *    takes their content and presence; a load puts both back: a page present in the shadow is
 *    committed again, one not present is decommitted, so a load gives memory its layout of then.
 * Windows is asked about the whole layout (some 16 ms) only at the first save and when the kernel's
 * map changed with nothing in the list to say where, or a change outside the alias area came with the list
 * full (settle_overflow). SSBU_RB_CHECKLOAD=1: after each save and load, every present page is compared
 * with the shadow, and presence with the layout (2: loads only). */
#define CH_SHIFT 21
#define CH_PAGES 512
#define CH_COUNT (0x8000000000ull >> CH_SHIFT)
enum { K_ALIAS, K_WATCHED, K_COMPARE };
typedef struct Chunk { u8 *base, *copy; u64 present[CH_PAGES / 64], pushed[CH_PAGES / 64], put[CH_PAGES / 64]; int kind, put_on; u32 pre; u16 noted[CH_PAGES], got[CH_PAGES]; } Chunk;   /* (noted, got: of a page with its bit in pushed or put, the 256-byte blocks that have it) */
/* pushed: an undo entry this save; put: listed by undo_put_list, in this pass */
static Chunk **chunk_map;            /* by guest address >> 21 */
static u32 *chunk_ids, nchunks, chunks_cap;   /* the chunks made, in address order */
static int shadow_ok, check_after = -1;
static u64 shadow_seen;              /* the renderer's stamp clock when memory last matched the shadow */
static u64 kmap_sig;                 /* the kernel's memory map then */
static struct { u64 pages, whole_pages, undo_pages, hot, calls, steady, span, g_hot, g_steady, g_copied, cooled, cool_cmp, cool_prot; u32 whole; int age; double ms, undo_ms, t[8], tx[6]; } mstat;
/* tx (round 5, rb_prof): the GPU sets' refresh before the questions, the copy jobs' run, the written pages' compare (wpend), the cooling's
 * protect calls, its byte compares, the census (ms) */
/* t: layout, alias stamps, alias pages, watched, committed/decommitted, compared, the steady pages' comparison, the state map's streaks (ms) */
extern u64 rb_mem_changed[][2];
extern volatile LONG rb_mem_nchanged;
#ifndef RB_CHANGES
#define RB_CHANGES 256
#endif
extern volatile LONG64 rb_mem_ovf[], rb_mem_ovf_chunks[];
extern volatile LONG rb_mem_wide;
u64 watch_rb_take(u64 lo, u64 hi);
u64 watch_rb_next(u64 p, u64 hi, u64 seen);
#ifdef __linux__
void watch_restamps_keep(void);   /* (the store marks' check: the stamps of real writes apart from watch_restamp's) */
u64 watch_wrote(u64 g);
#endif
u64 watch_rb_begin(void);
void watch_rb_end(void);
void watch_rb_dirty(u64 lo, u64 hi, u64 *bits);

/* (for the replay check and the logs: the present pages as runs) */
typedef struct Region { u8 *at; u64 size; } Region;
static Region *regions;
static u32 nregions, regions_cap;
static u64 mem_bytes;

static int kind_of(u64 g) {
    if (g >= ALIAS_BASE && g < ALIAS_BASE + ALIAS_SIZE) return K_ALIAS;
    if ((g >= HEAP_BASE && g < HEAP_BASE + HEAP_LIMIT) || (g >= STACK_BASE && g < STACK_BASE + STACK_SIZE) ||
        (g >= KERNEL_BASE && g < KERNEL_BASE + 0x1000000) || (g >= 0x7100000000ull && g < NATIVE_BASE)) return K_WATCHED;
    return K_COMPARE;
}


static u64 *sm_lazy, *sm_unc;          /* (below) */
/* SSBU_RB_LAZY_FIRST=1 (OpenSmash runtime round 3, default off; Windows, with the state map and the lazy shadow on): the
 * first save copies no page of the alias area. It makes every present one read-only and lazy at once - the state its
 * cold pages reach when a fight's state map starts (see "the shadow's cold pages" below) - so the shadow shares them
 * with memory from the first save on, and an alias chunk's copy is only reserved: each page of it is committed when
 * the shadow first needs it (shadow_page, lazy_fill_locked). Before: the first save copied all ~2.1 GB of guest memory
 * into fully committed chunks (~750 ms, the match's set-up), and the state map gave ~1.9 GB of it back some 300 frames
 * later - the rollback match's peak (9.1 GB private). The other areas (heap, stacks, modules) are copied as before. */
static int lazy1_want = -1;
/* The shadow's pages shared with memory (see "the shadow's cold pages" below): SSBU_RB_LAZY_SHADOW, on by default on
 * Windows, macOS and Linux, =0 off. Linux: only with the kernel's own write watch (without it a page that changes cannot
 * be told from one that did not); the state map must be able to run (rb_state_map_fight). */
static int lazy_want = -1;
static int lazy_on(void) {
    if (lazy_want < 0) {
        const char *e = getenv("SSBU_RB_LAZY_SHADOW");
#if defined(_WIN32) || defined(__APPLE__)
        lazy_want = !(e && *e == '0');
#elif defined __linux__
        lazy_want = !(e && *e == '0') && !strncmp(rt_ww_mode(), "kernel", 6);
#else
        (void)e;
        lazy_want = 0;
#endif
    }
    return lazy_want;
}
/* A copy's pages given back and taken again. Linux: they stay readable and writable, only their memory goes (the next
 * write brings a page back by itself) - changing the protection of single pages instead would cut the copies into
 * thousands of mappings, each change a system call that holds up every other thread's page faults. */
#ifdef __linux__
#include <sys/mman.h>
static int copy_back(void *p) { (void)p; return 1; }
static int copy_give(void *p, u64 n) { return !madvise(p, n, MADV_DONTNEED); }
#else
static int copy_back(void *p) { return VirtualAlloc(p, 0x1000, MEM_COMMIT, PAGE_READWRITE) != NULL; }
static int copy_give(void *p, u64 n) { return VirtualFree(p, n, MEM_DECOMMIT) != 0; }
#endif
static long long lazy1_pages, lazy1_copied;
static double lazy1_ms;
static int lazy1_on(void) {
    if (lazy1_want < 0) {
#if defined(_WIN32) || defined(__APPLE__)
        const char *e = getenv("SSBU_RB_LAZY_FIRST");
        lazy1_want = !(e && *e == '0');   /* (test/os-opt: on by default; =0 off) */
#elif defined __linux__
        const char *e = getenv("SSBU_RB_LAZY_FIRST");
        lazy1_want = lazy_on() && !(e && *e == '0');   /* (only with the shared shadow) */
#else
        lazy1_want = 0;
#endif
    }
    return lazy1_want;
}

static Chunk *chunk_of(const u8 *p, int make) {
    u64 id = H2G(p) >> CH_SHIFT;
    if (id >= CH_COUNT) return NULL;
    if (!chunk_map) chunk_map = calloc(CH_COUNT, sizeof *chunk_map);
    Chunk *c = chunk_map[id];
    if (c || !make) return c;
    c = calloc(1, sizeof *c);
    if (!c) return NULL;
    c->base = G2V(id << CH_SHIFT);
    c->kind = kind_of(id << CH_SHIFT);
    /* (SSBU_RB_LAZY_FIRST: an alias chunk's copy reserved only, every page of it marked not committed - sm_unc) */
    int reserve_only = lazy1_want > 0 && sm_unc && sm_lazy && c->kind == K_ALIAS;
#ifdef __linux__
    c->copy = VirtualAlloc(NULL, 1ull << CH_SHIFT, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);   /* (memory comes with the first write) */
#else
    c->copy = VirtualAlloc(NULL, 1ull << CH_SHIFT, reserve_only ? MEM_RESERVE | MEM_TOP_DOWN : MEM_RESERVE | MEM_COMMIT | MEM_TOP_DOWN, PAGE_READWRITE);
#endif
    if (!c->copy) { free(c); return NULL; }
    if (reserve_only) {   /* (whole words: a chunk is 512 pages, 2 MB aligned, so no other chunk shares them) */
        u64 b = ((id << CH_SHIFT) - ALIAS_BASE) >> 12;
        for (u32 w = 0; w < CH_PAGES / 64; w++) sm_unc[(b >> 6) + w] = ~0ull;
    }
    chunk_map[id] = c;
    if (nchunks == chunks_cap) chunk_ids = realloc(chunk_ids, sizeof *chunk_ids * (chunks_cap = chunks_cap ? chunks_cap * 2 : 1024));
    /* (put in its place: a qsort of the whole list for each new chunk cost the first save some tens of ms, ~1,250 chunks) */
    u32 at = nchunks;
    { u32 lo = 0, hi = nchunks; while (lo < hi) { u32 m = (lo + hi) / 2; if (chunk_ids[m] < (u32)id) lo = m + 1; else hi = m; } at = lo; }
    memmove(chunk_ids + at + 1, chunk_ids + at, sizeof *chunk_ids * (nchunks - at));
    chunk_ids[at] = (u32)id;
    nchunks++;
    return c;
}
static int is_present(const Chunk *c, u32 i) { return c && (c->present[i >> 6] >> (i & 63) & 1); }
static void set_present(Chunk *c, u32 i, int on) { if (on) c->present[i >> 6] |= 1ull << (i & 63); else c->present[i >> 6] &= ~(1ull << (i & 63)); }
static void shadow_ensure(Chunk *c, const u8 *p);   /* (below: the state map's cold pages share memory's) */
static volatile LONG64 lazy_pages;
static int sm_ap_lazy(const u8 *p);
/* A page's copy in the shadow (committed, and its content there, if it was the page's own: see sm_lazy). */
static u8 *shadow_page(Chunk *c, const u8 *p) {
    if (sm_unc && sm_ap_lazy(p)) shadow_ensure(c, p);
    return c->copy + (p - c->base);
}

/* ---- the fight's state map (the alias area) ----
 * Asking the write watch costs by the range asked, written or not: over the alias area's ~1.9 GB
 * (game heap, GPU memory) some 7 ms a save and as much a load, though a fight frame writes ~12 MB
 * of it and a whole fight some tens of MB. So in a fight (rb_state_map_fight, from hle_rb_core.c)
 * the save that starts it makes every present page of the alias area read-only except the pages
 * that save found written (HOT); a write to a read-only one (COLD) faults into sm_fault, which
 * makes its group of pages (SSBU_RB_SM_GROUP, default 16: 64 KB) writable again and hot for the
 * rest of the fight. A cold page has not been written since that save, so it is the shadow's
 * already: each save and load asks the write watch about the hot pages only (their runs, gaps
 * under 1 MB merged). Pages committed since (a commit is read-write) become hot when a save or a
 * load settles them. Writers that don't fault (the system writing for us: file reads) open their
 * pages first (rb_guest_writing). At the fight's end every cold page is made writable again.
 * SSBU_RB_SM=0: off (the whole alias area asked at each save and load, as before). */
#define SM_PAGES (ALIAS_SIZE >> 12)
static u64 *sm_cold, *sm_hot;          /* a bit per alias page */
/* STEADY: hot pages written at each of the last SM_STEADY saves. Resetting a page's write watch bit
 * costs some 2 us (measured in a fight: 6,146 pages reset a frame shown, 14.4 ms), and a fight frame
 * writes ~3,000 pages, nearly all of them every frame. So a steady page is never asked about: each
 * save and load compares it with the shadow and copies it if it differs. One the comparison finds
 * unchanged at SM_IDLE saves in a row (10 s) goes back to being asked about (not sooner: much of
 * what a frame writes it writes the same as before, and such a page is written all the same). */
static int SM_STEADY = 2, SM_IDLE = 600;   /* (SSBU_RB_SM_STEADY, SSBU_RB_SM_IDLE) */
static u64 *sm_steady, *sm_wr;         /* (sm_wr: a non-steady page found written by this save) */
static u16 *sm_streak; static u8 *sm_same;        /* a byte per alias page: saves in a row written (or, steady, unchanged); the last comparison */
static long long sm_promoted, sm_demoted;
static int sm_steady_between(u64 a, u64 b) {   /* a steady page in [a, b) */
    for (u64 i = a; i < b;) {
        if (!(i & 63) && i + 64 <= b) { if (sm_steady[i >> 6]) return 1; i += 64; continue; }
        if (sm_steady[i >> 6] >> (i & 63) & 1) return 1;
        i++;
    }
    return 0;
}
static volatile int sm_on;             /* the protection is on: in a fight */
/* The pages a fault opens at once, the saves a neighbour of the written page stays open unchanged and those a page does
 * (SSBU_RB_SM_GROUP, _COLD_NEAR, _COLD). Linux: a fault or a protection costs more there, so fewer pages are opened and
 * they are closed later: 16 faults a save instead of 68, 0.3 ms of them instead of 1.8 (an i5-7400, one fight). */
#ifdef __linux__
#define SM_GROUP_DEF 4
#define SM_NEAR_DEF 30
#define SM_COLD_DEF 120
#else
#define SM_GROUP_DEF 16
#define SM_NEAR_DEF 2
#define SM_COLD_DEF 30
#endif
static int sm_want = -1, sm_group = SM_GROUP_DEF;
static SRWLOCK sm_lock = SRWLOCK_INIT;
#ifndef __APPLE__
static PVOID sm_veh;
#endif
static volatile LONG64 sm_faults, sm_opened, sm_sys_opened, sm_fault_ticks;   /* (sm_fault_ticks: QPC ticks inside sm_fault, round 5's profile) */
/* SSBU_RB_SM_COLD_NEAR=<n> (OpenSmash runtime round 5, default 0: off). A write to a cold page opens its whole group (SSBU_RB_SM_GROUP,
 * 16 pages), and every page of it then stays hot - compared at every save and load - until SSBU_RB_SM_COLD (30) saves in a row find it
 * unchanged. Most of a group is not written at all: a fight's saves compared ~12,000 hot pages to find ~1,650 changed. With this, the
 * pages a fault opened only as the faulting page's neighbours (sm_near) cool after <n> unchanged saves instead; one found changed
 * once is a written page like any other (the bit goes). A neighbour that is written after it cooled faults as any cold page. */
static u64 *sm_near;
static int sm_cold_near = -1;
static long long undo_opened;   /* (cold pages a load's undo records opened one by one: rb_prof) */
/* SSBU_RB_LOAD_UNDO_SKIP=1 (OpenSmash runtime round 5, default off). A load of an older state first brings memory back to the newest
 * state (the sync: every hot page compared with the shadow, those that differ copied back), then puts the undo records of the states
 * in between back, in memory and in the shadow. A page in one of those records ends with the record's bytes whatever the sync did, so
 * the sync leaves the hot alias pages listed there alone (sm_uskip, set from the records before it and cleared after): ~1,600 of a
 * fight load's ~6,300 compared pages. */
static u64 *sm_uskip;
static int load_uskip = -1, uskip_now;
static long long uskip_pages;
static long long sm_fights, sm_cold_pages;
static double sm_on_ms, sm_off_ms;
static u64 sm_ap(const void *p) { return (H2G(p) - ALIAS_BASE) >> 12; }
static int sm_alias(const void *p) { u64 a = H2G(p); return a >= ALIAS_BASE && a < ALIAS_BASE + ALIAS_SIZE; }
static int sm_bit(const u64 *m, u64 i) { return (int)(m[i >> 6] >> (i & 63) & 1); }
static int sm_is_cold(const void *p) { return sm_cold && sm_alias(p) && sm_bit(sm_cold, sm_ap(p)); }
/* Pages leaving the cold set, counted by 2 MB of the alias area (Linux: rb_cold_key). A cold page is read-only: nothing writes it
 * before its bit is cleared and then this count raised (in that order: who reads the count first and the bits after can't take a
 * page about to open for a cold one), and only then is it writable. */
#ifdef __linux__
static volatile LONG sm_opens[ALIAS_SIZE >> 21], sm_opens_all;
static void sm_opening(u64 a) { InterlockedIncrement(&sm_opens[a >> 9]); }
/* (gpu_watch.c) A number for guest pages [lo, hi) of the alias area that stays the same until one of them leaves the cold set; 0:
 * no saying (no fight's state map, or memory committed or given back that no save has looked at yet). */
u64 rb_cold_key(u64 lo, u64 hi) {
    if (!sm_on || rb_mem_nchanged || lo < ALIAS_BASE || hi > ALIAS_BASE + ALIAS_SIZE || lo >= hi) return 0;
    u64 k = 1 + (u32)sm_opens_all;
    for (u64 i = (lo - ALIAS_BASE) >> 21, e = (hi - 1 - ALIAS_BASE) >> 21; i <= e; i++) k += (u32)sm_opens[i];
    return k;
}
int rb_cold_all(u64 lo, u64 hi) {   /* every page of it cold (rb_cold_key asked first) */
    const volatile u64 *m = sm_cold;
    for (u64 i = (lo - ALIAS_BASE) >> 12, e = (hi - ALIAS_BASE) >> 12; i < e;) {
        if (!(i & 63) && i + 64 <= e) { if (~m[i >> 6]) return 0; i += 64; continue; }
        if (!(m[i >> 6] >> (i & 63) & 1)) return 0;
        i++;
    }
    return 1;
}
#else
#define sm_opening(a) ((void)0)
#endif
/* The system protects SM_HP guest pages at a time: one, but on macOS four (16 KB). The rule there: a guest page marked
 * cold lies in a host page that is read-only. So a host page is opened with every cold page of it (each one hot, its
 * shadow copy made first: a write to one is not seen any more), and one is cooled only when all its present pages may
 * be. (A hot page in a host page that is still read-only does no harm: its next write faults and opens them all.) */
#ifdef __APPLE__
#define SM_HP 4
#else
#define SM_HP 1
#endif
/* VirtualProtect of a run of pages that may cross the alias area's reservations (one call can't: it fails whole,
 * and a page left read-only that the map counts as open made a later write crash - the Online mode's results, after
 * a fight with rollback): on a failure, a reservation at a time. */
static void sm_protect(void *at, u64 len, DWORD prot) {
    DWORD old;
    if (VirtualProtect(at, len, prot, &old)) return;
    u8 *p = at, *end = p + len;
    while (p < end) {
        MEMORY_BASIC_INFORMATION m;
        if (!VirtualQuery(p, &m, sizeof m)) break;
        u8 *stop = (u8 *)m.BaseAddress + m.RegionSize;
        if (stop > end) stop = end;
        if (m.State == MEM_COMMIT) VirtualProtect(p, (SIZE_T)(stop - p), prot, &old);
        p = stop;
    }
}
/* ---- the shadow's cold pages: shared with memory (copy on write) ----
 * A cold page is read-only and unchanged since the save that made it so: its copy in the shadow is the same bytes as
 * memory. So that copy is given back (decommitted) when the state map makes the page cold - some 1.85 GB of a fight's
 * 1.9 (the fight's own state, the hot pages, is some tens of MB) - and made again from memory just before the page
 * can change: a write faults (sm_fault) or the system is about to write it (rb_guest_writing) - sm_open_locked -, the
 * kernel is about to decommit it (rb_shadow_note, from kernel.c's rb_mem_note), or the shadow's copy is read
 * (shadow_page). Such a page (LAZY) stays read-only after the fight too, until written: memory and shadow never differ
 * on it, whatever is saved or loaded. sm_unc: the shadow's copy is not committed (a lazy page's, or one a load
 * decommitted since). SSBU_RB_LAZY_SHADOW=0: off (the shadow keeps a copy of every page, as before). */
static long long lazy_filled, lazy_lost, lazy_between;   /* (lazy_between: lazy pages given their copy between fights) */
static int sm_ap_lazy(const u8 *p) { return sm_unc && sm_alias(p) && (sm_unc[sm_ap(p) >> 6] >> (sm_ap(p) & 63) & 1); }   /* (its shadow copy not committed) */
static volatile int sdrop_nocopy;   /* (sm_lock; SSBU_RB_SHADOW_DROP, below) the copy is given up: a shared page is opened without one */
/* (sm_lock held) Alias page a: its shadow copy committed, and memory's bytes in it if it was lazy. */
static void lazy_fill_locked(u64 a) {
    if (!sm_lazy || !sm_bit(sm_unc, a)) return;
    u8 *p = G2V(ALIAS_BASE + (a << 12));
    Chunk *c = chunk_of(p, 0);
    if (!c) return;
    int was_lazy = sm_bit(sm_lazy, a);
    if (sdrop_nocopy) {
        if (!was_lazy) return;
        sm_lazy[a >> 6] &= ~(1ull << (a & 63)); InterlockedDecrement64(&lazy_pages);
    } else {
        u8 *sh = c->copy + (p - c->base);
        if (!copy_back(sh)) rt_fatal("rollback: cannot commit a page of the shadow (error %lu)", (unsigned long)GetLastError());
        if (was_lazy) { memcpy(sh, p, 0x1000); sm_lazy[a >> 6] &= ~(1ull << (a & 63)); lazy_filled++; InterlockedDecrement64(&lazy_pages); }
        sm_unc[a >> 6] &= ~(1ull << (a & 63));
    }
    /* (between fights a cold page is a lazy one and nothing else: once it has its copy it is writable and not cold -
     * else a page decommitted and committed again, read-write, kept its cold mark into the next fight, whose state map
     * then took it for a shared one while it was written without a fault, and a load did not put it back) */
#if SM_HP > 1
    if (!sm_on && sm_bit(sm_cold, a)) {   /* (with the others of its host page: each its copy, then all writable) */
        for (u64 j = a & ~(u64)(SM_HP - 1), e = j + SM_HP; j < e; j++) {
            if (!sm_bit(sm_cold, j)) continue;
            sm_cold[j >> 6] &= ~(1ull << (j & 63));
            sm_opening(j);
            if (j != a) lazy_fill_locked(j);   /* (not cold any more: its copy only) */
        }
        sm_protect(p, 0x1000, PAGE_READWRITE);
        lazy_between++;
        return;
    }
#endif
    if (!sm_on && sm_bit(sm_cold, a)) {
        sm_cold[a >> 6] &= ~(1ull << (a & 63));
        sm_opening(a);
        if (was_lazy) { DWORD old; VirtualProtect(p, 0x1000, PAGE_READWRITE, &old); lazy_between++; }
    }
}
static void shadow_ensure(Chunk *c, const u8 *p) {
    (void)c;
    AcquireSRWLockExclusive(&sm_lock);
    lazy_fill_locked(sm_ap(p));
    ReleaseSRWLockExclusive(&sm_lock);
}
/* (kernel.c, rb_mem_note: guest memory [at, at + size) is about to be committed, decommitted or unmapped) The lazy
 * pages there get their copy now, while memory still has it. */
static u64 sm_open_locked(u64 i, u64 e);
void rb_shadow_note(u64 at, u64 size) {
    if ((SM_HP > 1 ? !sm_on && !lazy_pages : !lazy_pages) || !size) return;
    u64 lo = at, hi = at + size;
    if (hi <= ALIAS_BASE || lo >= ALIAS_BASE + ALIAS_SIZE) return;
    if (lo < ALIAS_BASE) lo = ALIAS_BASE;
    if (hi > ALIAS_BASE + ALIAS_SIZE) hi = ALIAS_BASE + ALIAS_SIZE;
    AcquireSRWLockExclusive(&sm_lock);
    /* (SSBU_RB_LAZY_FIRST: the lazy pages only - a copy not committed that holds nothing, an absent page's, is committed
     * when the shadow first needs it; else a large range mapped there committed its whole copy at once) */
    for (u64 a = (lo - ALIAS_BASE) >> 12, e = (hi - ALIAS_BASE + 0xFFF) >> 12; a < e; a++)
        if (lazy1_want > 0 ? sm_bit(sm_lazy, a) : sm_bit(sm_unc, a)) lazy_fill_locked(a);
    /* (a page given back and taken again within a host page that stays read-only for its neighbours would keep its cold
     * mark: opened now) */
    if (SM_HP > 1 && sm_cold) sm_open_locked((lo - ALIAS_BASE) >> 12, (hi - ALIAS_BASE + 0xFFF) >> 12);
    ReleaseSRWLockExclusive(&sm_lock);
}
/* Pages [i, e) of the alias area: cold to read-write and hot (sm_lock held). Returns the pages opened. */
static u64 sm_open_locked(u64 i, u64 e) {
    u64 n = 0;
#if SM_HP > 1
    i &= ~(u64)(SM_HP - 1); e = (e + SM_HP - 1) & ~(u64)(SM_HP - 1);
    u64 lo = e, hi = i;
    for (u64 j = i; j < e; j++) {   /* (every copy made before any page is writable) */
        if (!(j & 63) && j + 64 <= e && !sm_cold[j >> 6]) { j += 63; continue; }
        if (!sm_bit(sm_cold, j)) continue;
        lazy_fill_locked(j);
        if (j < lo) lo = j;
        hi = j + 1;
        n++;
    }
    if (n) {
        for (u64 j = lo; j < hi; j++)
            if (sm_bit(sm_cold, j)) { sm_cold[j >> 6] &= ~(1ull << (j & 63)); sm_hot[j >> 6] |= 1ull << (j & 63); }
        sm_protect(G2V(ALIAS_BASE + (lo << 12)), (hi - lo) << 12, PAGE_READWRITE);
    }
    return n;
#endif
    while (i < e) {
        if (!sm_bit(sm_cold, i)) { i++; continue; }
        u64 j = i;
        while (j < e && sm_bit(sm_cold, j)) { lazy_fill_locked(j); sm_cold[j >> 6] &= ~(1ull << (j & 63)); sm_hot[j >> 6] |= 1ull << (j & 63); sm_opening(j); j++; }
        sm_protect(G2V(ALIAS_BASE + (i << 12)), (j - i) << 12, PAGE_READWRITE);
        n += j - i;
        i = j;
    }
    return n;
}
static void al_cpu_wrote(u64 g, u64 n);   /* (below: SSBU_RB_SKIP_GPU=2) */
#ifdef __APPLE__
/* (macos/memory.c, on the faulting thread's signal stack, or before the system writes there) A write to a read-only
 * page of a watched area: ours opened with its group. 1: it may go again. No thread-local is touched: the first use
 * of one on a thread allocates. */
static int sm_cold_fault(void *a) {
    if (!sm_cold || !sm_alias(a)) return 0;
    u64 i = sm_ap(a), h = i & ~(u64)(SM_HP - 1), grp = sm_group < SM_HP ? SM_HP : sm_group, g = i & ~(grp - 1);
    LARGE_INTEGER f0, f1;
    QueryPerformanceCounter(&f0);
    AcquireSRWLockExclusive(&sm_lock);
    if (sm_cold[h >> 6] >> (h & 63) & ((1u << SM_HP) - 1)) {
        if (sm_near) {
            for (u64 j = g; j < g + grp; j++) if (j != i && sm_bit(sm_cold, j)) sm_near[j >> 6] |= 1ull << (j & 63);
            sm_near[i >> 6] &= ~(1ull << (i & 63));
        }
        al_cpu_wrote(H2G(a), 1); sm_opened += sm_open_locked(g, g + grp); sm_faults++;
    } else sm_protect(G2V(ALIAS_BASE + (h << 12)), SM_HP << 12, PAGE_READWRITE);   /* (opened by another thread meanwhile, or no page of it cold) */
    ReleaseSRWLockExclusive(&sm_lock);
    QueryPerformanceCounter(&f1);
    InterlockedAdd64(&sm_fault_ticks, f1.QuadPart - f0.QuadPart);
    return 1;
}
#else
/* Page faults whose record says the upper halves of ymm0-15 were in use (a write by code of ours should not come with any: runtime/
 * upper_halves.h), and those at a 32-byte write with them marked unused: all zeros there, or lost. With the first few instructions'
 * places, for the split log (hle_rb_core.c). Under sm_lock; a field and a few bytes read a fault. */
static long long up_used, up_unmarked; static u64 up_at[4]; static int up_n;
static void upper_note(EXCEPTION_POINTERS *e) {
#if defined(_WIN32) && defined(_M_X64)
    CONTEXT *x = e->ContextRecord;
    if ((x->ContextFlags & 0x00100040) != 0x00100040) return;   /* (CONTEXT_XSTATE: CONTEXT_EX comes after the CONTEXT) */
    const struct { LONG at; DWORD size; } *area = (const void *)(x + 1);   /* (all, legacy, xstate) */
    int used = (int)(*(const u64 *)((const u8 *)area + area[2].at) >> 2 & 1);
    const u8 *i = (const u8 *)x->Rip;
    int wide = (i[0] == 0xC5 && i[1] & 4) || (i[0] == 0xC4 && i[2] & 4);   /* (VEX, 32 bytes) */
    if (used) up_used++; else if (wide) up_unmarked++; else return;
    for (int k = 0; k < up_n; k++) if (up_at[k] == x->Rip) return;
    if (up_n < 4) up_at[up_n++] = x->Rip;
#else
    (void)e;
#endif
}
static LONG WINAPI sm_fault(EXCEPTION_POINTERS *e) {
    EXCEPTION_RECORD *r = e->ExceptionRecord;
    if (r->ExceptionCode != EXCEPTION_ACCESS_VIOLATION || r->NumberParameters < 2 || r->ExceptionInformation[0] != 1 || !sm_cold) return EXCEPTION_CONTINUE_SEARCH;
    void *a = (void *)(uintptr_t)r->ExceptionInformation[1];
    if (!sm_alias(a)) return EXCEPTION_CONTINUE_SEARCH;
    u64 i = sm_ap(a), g = i & ~(u64)(sm_group - 1);
    LARGE_INTEGER f0, f1;
    QueryPerformanceCounter(&f0);
    AcquireSRWLockExclusive(&sm_lock);
    int ours = sm_bit(sm_cold, i);
    if (ours) {
        if (sm_near) for (u64 j = g; j < g + sm_group; j++) if (j != i && sm_bit(sm_cold, j)) sm_near[j >> 6] |= 1ull << (j & 63);
        if (sm_near) sm_near[i >> 6] &= ~(1ull << (i & 63));
        al_cpu_wrote(H2G(a), 1); sm_opened += sm_open_locked(g, g + sm_group); sm_faults++;
        upper_note(e);
    }
    ReleaseSRWLockExclusive(&sm_lock);
    QueryPerformanceCounter(&f1);
    InterlockedAdd64(&sm_fault_ticks, f1.QuadPart - f0.QuadPart);
    if (ours) return EXCEPTION_CONTINUE_EXECUTION;
    /* (another thread opened it meanwhile: writable now, the write goes again) */
    MEMORY_BASIC_INFORMATION m;
    if (VirtualQuery(a, &m, sizeof m) && m.State == MEM_COMMIT && (m.Protect & PAGE_READWRITE)) return EXCEPTION_CONTINUE_EXECUTION;
    return EXCEPTION_CONTINUE_SEARCH;
}
#endif
/* (hle_rb_core.c, the split log) -1: not counted here - Linux and macOS give a fault's registers back whole. where: module+offset. */
void rb_upper_get(long long *used, long long *unmarked, char *where, size_t cap) {
    *used = *unmarked = -1;
    if (cap) *where = 0;
#if defined(_WIN32) && defined(_M_X64)
    AcquireSRWLockShared(&sm_lock);
    *used = up_used; *unmarked = up_unmarked;
    int n = up_n; u64 at[4]; memcpy(at, up_at, sizeof at);
    ReleaseSRWLockShared(&sm_lock);
    size_t k = 0;
    for (int i = 0; i < n && k + 1 < cap; i++) {
        HMODULE m = NULL; char path[MAX_PATH] = "";
        if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (const char *)(uintptr_t)at[i], &m) || !GetModuleFileNameA(m, path, sizeof path)) m = NULL;
        const char *name = strrchr(path, '\\');   /* (its name alone: no folder of the player's) */
        int w = snprintf(where + k, cap - k, " %.32s+0x%llx", m ? name ? name + 1 : path : "?", (unsigned long long)(m ? at[i] - (u64)(uintptr_t)m : 0));
        if (w < 0 || (size_t)w >= cap - k) { where[k] = 0; break; }
        k += (size_t)w;
    }
#else
    (void)where;
#endif
}
/* The system is about to write guest memory [p, p + n) for us (a file read, a socket): it cannot
 * fault into sm_fault, so its pages are opened first. */
void rb_guest_writing(void *p, u64 n) {
#ifdef __APPLE__
    if (rt_query_exact && n) rt_ww_prepare_write(p, n);   /* (every area is watched then, by protection: macos/memory.c) */
#endif
    if ((!sm_on && !lazy_pages) || !n) return;
    u64 lo = H2G(p), hi = lo + n;
    if (hi <= ALIAS_BASE || lo >= ALIAS_BASE + ALIAS_SIZE) return;
    if (lo < ALIAS_BASE) lo = ALIAS_BASE;
    if (hi > ALIAS_BASE + ALIAS_SIZE) hi = ALIAS_BASE + ALIAS_SIZE;
    AcquireSRWLockExclusive(&sm_lock);
    al_cpu_wrote(lo, hi - lo);
    if (sm_cold) sm_sys_opened += sm_open_locked((lo - ALIAS_BASE) >> 12, (hi - ALIAS_BASE + 0xFFF) >> 12);
    ReleaseSRWLockExclusive(&sm_lock);
}
/* (fighter registry and the like: writing the page would not fault for good) */
int rb_page_cold(const void *p) { return (sm_on || lazy_pages) && sm_is_cold(p); }
/* A page read-write now (committed since, by the game or by a load): hot, whatever its bit said. */
static void sm_present(const u8 *p) {   /* (between fights too: a cold mark there is a lazy page's, and it is gone) */
    if (!sm_cold || !sm_alias(p)) return;
    u64 i = sm_ap(p);
    AcquireSRWLockExclusive(&sm_lock);
    sm_cold[i >> 6] &= ~(1ull << (i & 63));
    sm_opening(i);
    sm_hot[i >> 6] |= 1ull << (i & 63);
    ReleaseSRWLockExclusive(&sm_lock);
}
static void sm_gone(const u8 *p) {   /* a page decommitted: its protection went with it (between fights too) */
    if (!sm_cold || !sm_alias(p)) return;
    u64 i = sm_ap(p);
    AcquireSRWLockExclusive(&sm_lock);
    sm_cold[i >> 6] &= ~(1ull << (i & 63));
    sm_opening(i);
    sm_hot[i >> 6] &= ~(1ull << (i & 63));
    sm_steady[i >> 6] &= ~(1ull << (i & 63));
    if (sm_near) sm_near[i >> 6] &= ~(1ull << (i & 63));
    sm_streak[i] = 0;
    if (sm_lazy && sm_bit(sm_lazy, i)) { sm_lazy[i >> 6] &= ~(1ull << (i & 63)); InterlockedDecrement64(&lazy_pages); }   /* (absent: no content to keep) */
    ReleaseSRWLockExclusive(&sm_lock);
}

/* An undo record (the ring, below): pages with what they were in an older state: their content,
 * committed or not, and the shadow page. A save fills undo_to with what it overwrites in the shadow. */
enum { U_CONTENT, U_COMMIT, U_ABSENT };   /* U_COMMIT: content, and the page was decommitted since */
/* An entry has the bytes of the 256-byte blocks of its page that `part` names, one after another from `at` on (counted in 256 bytes); a whole
 * page is 0xFFFF. A block is in one entry of a record at most, whatever their order (Chunk.noted). Records by the block, not the page, are
 * AlephZeroChill's idea, from osu-dragoon (runtime/hle_rb_marked.h, GPL-3.0). */
typedef struct Undo { u8 **cur; u8 *how; u16 *part; u32 *at; u16 *blk; u32 n, cap, acap, fill; } Undo;   /* blk: its blocks of the pool, cap: the pages they hold; fill: used, in 256 bytes; acap: entries the lists have room for */
#define UNDO_ALL 0xFFFFu
static Undo *undo_to;
static int undo_lost;   /* (memory ran out for the record: the older states are dropped) */
#define NO_SLOT 0xFFFFFFFFu
/* The records' page copies lie in blocks of UNDO_STEP pages that all records share: one address range reserved once, never
 * moved (the copy threads' pointers stay good), a block committed when none is free. A record takes blocks as it grows and
 * gives them all back when its state goes; the last given back is the next taken. So what is committed is what the states
 * kept at one time ever needed together. Before (SSBU_RB_UNDO_POOL=0) each state's record kept the blocks of the largest
 * it ever held: a frame with many changes, at some time or other in each of the ring's 21 places, and in a match of 20
 * minutes 245 MB became 424 with some 150 in use, still growing. Free blocks above what the last saves needed twice over
 * are given back to the system (undo_window). */
#define UNDO_SPAN (1u << 20)   /* pages: 4 GB a record at most (more than every page of guest memory a fight has) */
#define UNDO_STEP 256u         /* pages: 1 MB, a block */
#define UNDO_BLOCKS 32768u     /* (32 GB of address) */
static u8 *undo_mem;
static u16 undo_free[UNDO_BLOCKS], undo_bare[UNDO_BLOCKS];   /* blocks committed and in no record, the last given back on top; and given back to the system */
static u32 undo_nfree, undo_nbare, undo_top, undo_out;       /* (undo_top: never used from here on; undo_out: blocks in records) */
static SRWLOCK undo_lock = SRWLOCK_INIT;                     /* (the GPU's thread takes blocks too: gdef_apply) */
static long long undo_committed;   /* pages committed, for the ring's memory line */
static int undo_pool(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_UNDO_POOL"); v = !(e && *e == '0'); }
    return v;
}
static u8 *undo_page(const Undo *u, u32 i) { u32 at = u->at[i]; return undo_mem + (((size_t)u->blk[at / (UNDO_STEP * 16)] * (UNDO_STEP * 16) + at % (UNDO_STEP * 16)) << 8); }
static u32 undo_used(const Undo *u) { return (u->fill + 15) / 16; }   /* (pages) */
/* d <- the blocks `part` of page s, one after another. */
static void blocks_pack(u8 *d, const u8 *s, u32 part, int nt) {
    for (; part; part &= part - 1, d += 0x100) {
        const u8 *q = s + (__builtin_ctz(part) << 8);
        if (!nt) { memcpy(d, q, 0x100); continue; }
        for (int i = 0; i < 0x100; i += 16) _mm_stream_si128((__m128i *)(d + i), _mm_loadu_si128((const __m128i *)(q + i)));
    }
}
static int undo_more(Undo *u) {
    if (u->cap >= UNDO_SPAN) return 0;
    u32 cap = u->cap + UNDO_STEP;
    if (!u->blk && !(u->blk = malloc(sizeof *u->blk * (UNDO_SPAN / UNDO_STEP)))) return 0;
    int got = 1;
    u16 b = 0;
    AcquireSRWLockExclusive(&undo_lock);
    if (undo_nfree) b = undo_free[--undo_nfree];
    else if ((!undo_mem && !(undo_mem = VirtualAlloc(NULL, (size_t)UNDO_BLOCKS * UNDO_STEP << 12, MEM_RESERVE, PAGE_READWRITE))) ||
             (!undo_nbare && undo_top == UNDO_BLOCKS)) got = 0;
    else {
        b = undo_nbare ? undo_bare[--undo_nbare] : (u16)undo_top++;
        if (VirtualAlloc(undo_mem + ((size_t)b * UNDO_STEP << 12), (size_t)UNDO_STEP << 12, MEM_COMMIT, PAGE_READWRITE)) undo_committed += UNDO_STEP;
        else { undo_bare[undo_nbare++] = b; got = 0; }
    }
    if (got) undo_out++;
    ReleaseSRWLockExclusive(&undo_lock);
    if (!got) return 0;
    u->blk[u->cap / UNDO_STEP] = b;
    u->cap = cap;
    return 1;
}
static int undo_lists(Undo *u) {   /* (the entry arrays: doubled, they are small) */
    u32 a = u->acap ? u->acap * 2 : 4096;
    u8 **c = realloc(u->cur, sizeof *c * a); if (c) u->cur = c;
    u8 *h = realloc(u->how, a); if (h) u->how = h;
    u16 *p = realloc(u->part, sizeof *p * a); if (p) u->part = p;
    u32 *t = realloc(u->at, sizeof *t * a); if (t) u->at = t;
    if (!c || !h || !p || !t) return 0;
    u->acap = a;
    return 1;
}
/* A new entry of u, its content not copied yet: its number (NO_SLOT: no memory). The bytes of one entry lie in one block of the pool. */
static u32 undo_new(Undo *u, u8 *cur, int how, u32 part) {
    u32 w = __popcnt(part), at = u->fill, step = UNDO_STEP * 16;
    if (at % step + w > step) at += step - at % step;
    if ((u->n == u->acap && !undo_lists(u)) || (at + w > u->cap * 16 && !undo_more(u))) return NO_SLOT;
    u->cur[u->n] = cur; u->how[u->n] = (u8)how; u->part[u->n] = (u16)part; u->at[u->n] = at;
    u->fill = at + w;
    return u->n++;
}
/* The blocks of page k that this save's record has not yet; some of them now have an entry. */
static u32 undo_left(const Chunk *c, u32 k) { return c->pushed[k >> 6] >> (k & 63) & 1 ? ~(u32)c->noted[k] & UNDO_ALL : UNDO_ALL; }
static void undo_note(Chunk *c, u32 k, u32 part) {
    c->noted[k] = (u16)(~undo_left(c, k) | part);
    c->pushed[k >> 6] |= 1ull << (k & 63);
}
/* SSBU_RB_UNDO_BLOCKS (default 1, with store marks only; 0: whole pages, as before) Of a page that changed, only its changed blocks go into
 * the record: 3 MB a save instead of 7. */
static int undo_parts(void) {
#ifdef SSBU_STORE_MARKS
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_UNDO_BLOCKS"); v = !(e && *e == '0'); }
    return v;
#else
    return 0;
#endif
}
/* A record's blocks above `keep` pages free for the others. (Its first on top: the next record begins with it.) */
static void undo_back(Undo *u, u32 keep) {
    if (keep < undo_used(u)) keep = undo_used(u);
    keep = (keep + UNDO_STEP - 1) / UNDO_STEP * UNDO_STEP;
    if (u->cap <= keep) return;
    AcquireSRWLockExclusive(&undo_lock);
    for (; u->cap > keep; undo_out--) { u->cap -= UNDO_STEP; undo_free[undo_nfree++] = u->blk[u->cap / UNDO_STEP]; }
    ReleaseSRWLockExclusive(&undo_lock);
}
/* The record of a state that goes, or that is written anew. */
static void undo_empty(Undo *u) { u->n = u->fill = 0; if (undo_pool()) undo_back(u, 0); }
/* `most` free blocks given back to the system, those free for longest. */
static void undo_give(u32 most) {
    AcquireSRWLockExclusive(&undo_lock);
    u32 k = most < undo_nfree ? most : undo_nfree;
    for (u32 i = 0; i < k; i++) {
        VirtualFree(undo_mem + ((size_t)undo_free[i] * UNDO_STEP << 12), (size_t)UNDO_STEP << 12, MEM_DECOMMIT);
        undo_bare[undo_nbare++] = undo_free[i];
    }
    memmove(undo_free, undo_free + k, sizeof *undo_free * (undo_nfree -= k));
    undo_committed -= (long long)k * UNDO_STEP;
    ReleaseSRWLockExclusive(&undo_lock);
}
/* An entry for the page in undo_to, its content not copied yet: its slot (NO_SLOT: none, as when the
 * page has one this save already). */
static u32 undo_reserve(Chunk *ch, u32 k, u8 *cur, int how) {
    Undo *u = undo_to;
    u32 left = u ? undo_left(ch, k) : 0;
    if (!left) return NO_SLOT;   /* (a block once a save: the first, the content of then) */
    if (how != U_CONTENT && left != UNDO_ALL) { undo_lost = 1; return NO_SLOT; }   /* (never: a page that comes or goes is settled before its blocks) */
    undo_note(ch, k, left);
    u32 slot = undo_new(u, cur, how, left);
    if (slot == NO_SLOT) undo_lost = 1;
    return slot;
}
/* (hle_rb_marks.h) The same for the blocks `want`, those a save is about to write in the shadow. */
static u32 undo_reserve_part(Chunk *ch, u32 k, u8 *cur, u32 want) {
    if (!undo_parts()) return undo_reserve(ch, k, cur, U_CONTENT);
    Undo *u = undo_to;
    want &= u ? undo_left(ch, k) : 0;
    if (!want) return NO_SLOT;
    undo_note(ch, k, want);
    u32 slot = undo_new(u, cur, U_CONTENT, want);
    if (slot == NO_SLOT) undo_lost = 1;
    return slot;
}
static void undo_push(Chunk *ch, u32 k, u8 *cur, int how) {
    u32 slot = undo_reserve(ch, k, cur, how);
    if (slot != NO_SLOT && how != U_ABSENT) blocks_pack(undo_page(undo_to, slot), shadow_page(ch, cur), undo_to->part[slot], 0);
}

/* ---- page copies on several threads (M4) ----
 * A save, a load and the undo records each copy some thousands of 4 KB pages: listed first (copy
 * jobs: s1 -> d1, then s2 -> d2; slot: d1 is that slot of undo_to, resolved when they run, as the
 * record may grow meanwhile), then copied by SSBU_RB_COPY_THREADS host threads (default: copy_threads_for) and this
 * one. Under 256 pages: here alone. A page is in one job at most within a batch. */
/* THE STEADY PAGES BY HASH. A save compared each steady page (some 6,000-7,000 in a fight, written at every save, most
 * of them with the same bytes) with its copy in the shadow: two pages read, 1.3-2 ms a save on the copy threads. With this
 * each keeps the hash of its copy in the shadow (sm_hash; sm_hv: valid while it holds the epoch, sm_hepoch); a save
 * reads the page alone, and an unchanged hash is taken for unchanged bytes. OFF since 0.6.4 unless SSBU_RB_SM_HASH=1, and only where
 * SSBU_RB_PHASH is not used (a processor without AES, or SSBU_RB_PHASH=0): the steady pages are compared byte for byte there. What a
 * game writes is not chance: small numbers, the same change in two places, which the first page_hash below missed at a page's end. This
 * hash was never tried on that. Whatever else writes the shadow's copy makes it invalid: a load (the undo records:
 * the epoch moves on), the GPU's pages copied again, a page settled, a page becoming steady; an invalid one is compared
 * as before and gets its hash then. */
static u64 *sm_hash;
static u8 *sm_hv, sm_hepoch = 1;
static int sm_hash_want = -1;
static long long sm_hash_used, sm_hash_cmp;   /* (steady pages listed with a valid hash / without) */
static void sm_hash_forget(u64 a) { if (sm_hv) sm_hv[a] = 0; }
static void sm_hash_forget_all(void) { if (sm_hv && !++sm_hepoch) { memset(sm_hv, 0, SM_PAGES); sm_hepoch = 1; } }
static __m128i mul64x32(__m128i x, __m128i prime) {   /* (each 64-bit lane times a 32-bit prime, mod 2^64) */
    return _mm_add_epi64(_mm_mul_epu32(x, prime), _mm_slli_epi64(_mm_mul_epu32(_mm_srli_epi64(x, 32), prime), 32));
}
static u64 sm_page_hash(const u8 *p) {   /* (xxh3's accumulate and scramble over a page, its key moving on with every 64 bytes) */
    __m128i k0 = _mm_set_epi32(0x85ebca6b, 0xc2b2ae35, 0x27d4eb2f, 0x165667b1), k1 = _mm_set_epi32(0x9e3779b1, 0x7feb352d, 0x846ca68b, 0x2545f491);
    __m128i k2 = _mm_set_epi32(0x61c88647, 0x3c6ef372, 0xbb67ae85, 0x6a09e667), k3 = _mm_set_epi32(0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab);
    const __m128i step = _mm_set_epi32(0x9e3779b9, 0x7f4a7c15, 0xf39cc060, 0x5ced2a59), prime = _mm_set1_epi32((int)0x9e3779b1);
    __m128i a0 = _mm_setzero_si128(), a1 = a0, a2 = a0, a3 = a0;
    for (int i = 0; i < 4096; i += 64) {
        __m128i d0 = _mm_loadu_si128((const __m128i *)(p + i)), d1 = _mm_loadu_si128((const __m128i *)(p + i + 16));
        __m128i d2 = _mm_loadu_si128((const __m128i *)(p + i + 32)), d3 = _mm_loadu_si128((const __m128i *)(p + i + 48));
        __m128i x0 = _mm_xor_si128(d0, k0), x1 = _mm_xor_si128(d1, k1), x2 = _mm_xor_si128(d2, k2), x3 = _mm_xor_si128(d3, k3);
        a0 = _mm_add_epi64(a0, _mm_add_epi64(_mm_mul_epu32(x0, _mm_srli_epi64(x0, 32)), _mm_shuffle_epi32(d0, 0x4E)));
        a1 = _mm_add_epi64(a1, _mm_add_epi64(_mm_mul_epu32(x1, _mm_srli_epi64(x1, 32)), _mm_shuffle_epi32(d1, 0x4E)));
        a2 = _mm_add_epi64(a2, _mm_add_epi64(_mm_mul_epu32(x2, _mm_srli_epi64(x2, 32)), _mm_shuffle_epi32(d2, 0x4E)));
        a3 = _mm_add_epi64(a3, _mm_add_epi64(_mm_mul_epu32(x3, _mm_srli_epi64(x3, 32)), _mm_shuffle_epi32(d3, 0x4E)));
        k0 = _mm_add_epi32(k0, step); k1 = _mm_xor_si128(k1, k0); k2 = _mm_add_epi32(k2, k1); k3 = _mm_xor_si128(k3, k2);
        if ((i & 1023) == 960) {   /* (every 1 KB: acc ^= acc >> 47, ^= key, *= prime) */
            a0 = mul64x32(_mm_xor_si128(_mm_xor_si128(a0, _mm_srli_epi64(a0, 47)), k3), prime);
            a1 = mul64x32(_mm_xor_si128(_mm_xor_si128(a1, _mm_srli_epi64(a1, 47)), k2), prime);
            a2 = mul64x32(_mm_xor_si128(_mm_xor_si128(a2, _mm_srli_epi64(a2, 47)), k1), prime);
            a3 = mul64x32(_mm_xor_si128(_mm_xor_si128(a3, _mm_srli_epi64(a3, 47)), k0), prime);
        }
    }
    u64 l[8];
    _mm_storeu_si128((__m128i *)l, a0); _mm_storeu_si128((__m128i *)(l + 2), a1); _mm_storeu_si128((__m128i *)(l + 4), a2); _mm_storeu_si128((__m128i *)(l + 6), a3);
    u64 h = 0x9e3779b97f4a7c15ull;
    for (int i = 0; i < 8; i++) { h ^= l[i] * 0xc2b2ae3d27d4eb4full; h = (h << 31 | h >> 33) * 0x9e3779b97f4a7c15ull; }
    h ^= h >> 29; h *= 0xbf58476d1ce4e5b9ull; h ^= h >> 32;
    return h;
}
/* (merged: hx, hdir are SSBU_RB_PHASH's - ph_job, below; hpage is SSBU_RB_SM_HASH's - sm_hash, above. A job has one of
 * them at most: SSBU_RB_PHASH on means SSBU_RB_SM_HASH is not used) */
typedef struct CopyJob { u8 *d1; const u8 *s1; u8 *d2; const u8 *s2; u32 slot; u8 *same; int cmp_only; u32 hx; u8 hdir; u64 hpage; u8 put; u32 mk; u16 part; } CopyJob;   /* part: the blocks at d1 (a save: s1's, one after another), or with put at s1, of which mk are written; 0: whole pages */
/* same: compared first (the state map's steady pages): 1 written there if d2 already was s2 */
#ifdef SSBU_STORE_MARKS
#include "hle_rb_marks.h"
#else
enum { mk_on = 0 };
#endif
static CopyJob *jobs;
static u32 njobs, jobs_cap;
static volatile LONG jobs_next, jobs_done;
static HANDLE jobs_go[16], jobs_th[16];
static int nworkers = -1;
static DWORD_PTR jobs_mask;   /* (rb_copy_threads_mask: where the copy threads run; 0: anywhere) */
static double jobs_ms;
#if defined __linux__ || defined _WIN32
#define COPY_GATE 1   /* (macOS: not tried there yet) */
#endif
#ifdef COPY_GATE
/* Who works on the listed jobs. Before, the listing thread waited until every copy thread had woken and come by, also
 * when nothing was left to do: with 4 processors, all busy, one of them could stay in the queue for up to 67 ms, the
 * game standing still meanwhile. Now a copy thread enters by the gate, open only while there is work: one that wakes too
 * late finds it closed and touches nothing, and only those inside, with jobs taken, are waited for. One word for both
 * (JOBS_OPEN and how many are inside), so that no thread can enter unseen while it closes.
 * SSBU_RB_COPY_GATE=0: as before. SSBU_RB_COPY_GATE_FLIP=<n> (tests): by the gate always, but every other n logic frames all
 * the threads called are waited for, as before, so that one game measures both ways (what is copied is the same). */
#define JOBS_OPEN 0x40000000
static volatile LONG jobs_gate;
static int jobs_gate_on = -1;
static int jobs_gate_flip;
static long long jobs_waits[2], jobs_waits_long[2]; static double jobs_wait_sum[2], jobs_wait_max[2];   /* ([1]: every thread waited for) */
#endif
/* SSBU_RB_COPY_EARLY (default 1; 0: as before; 2, tests: on and off in turn, as SSBU_RB_UNDO_ONCE=2) The copy threads begin while the pages are
 * still being listed. Before, they slept until the list was whole: a load's some 5,000 pages and a save's 6,600 take this thread
 * a third to half a millisecond a list. jobs_start opens the list, job_add shows them the jobs before the one it adds (that
 * one is still being filled in by its caller), 32 at a time, and jobs_run shows the rest and closes it. Only for lists
 * whose making reads nothing their jobs write. A save's compares come in one list too, the pages its write watches report
 * with the hot ones (they were a list of their own). */
static volatile LONG jobs_pub, jobs_shut;   /* (the jobs that may be taken; no more will come) */
static int js_open;                         /* (this thread is listing, the copy threads at work already) */
static void jobs_run(void), jobs_start(void);
static void job_add(u8 *d1, const u8 *s1, u8 *d2, const u8 *s2, u32 slot) {
    if (njobs == jobs_cap) {
        int open = js_open;
        if (open) jobs_run();   /* (the array moves: what is listed is done first; the rest is a list of its own) */
        jobs = realloc(jobs, sizeof *jobs * (jobs_cap = jobs_cap ? jobs_cap * 2 : 8192));
        if (!jobs) rt_fatal("rollback: out of memory (the copies' list)");
        if (open) jobs_start();
    }
    if (js_open && !(njobs & 31)) __atomic_store_n(&jobs_pub, (LONG)njobs, __ATOMIC_RELEASE);
    u32 part = 0;
    if (slot != NO_SLOT) { d1 = undo_page(undo_to, slot); part = undo_to->part[slot]; if (part == UNDO_ALL) part = 0; }   /* (its bytes never move, the record's lists may) */
    jobs[njobs++] = (CopyJob){d1, s1, d2, s2, slot, NULL, 0, 0, 0, 0, 0, 0, (u16)part};
}
/* (a load beside the GPU's queue, memory_load) The GPU's pages a load writes back, held until the queue is done:
 * shadow s2 -> memory d2, compared first when `same` (a steady page). ld_defer: sync lists them here. */
static CopyJob *djobs;
static u32 ndjobs, djobs_cap;
static int ld_defer;
static void djob_add(u8 *d2, const u8 *s2, u8 *same) {
    if (ndjobs == djobs_cap) djobs = realloc(djobs, sizeof *djobs * (djobs_cap = djobs_cap ? djobs_cap * 2 : 4096));
    djobs[ndjobs++] = (CopyJob){NULL, NULL, d2, s2, NO_SLOT, same, 0, 0, 0, 0, 0, 0};
}
/* (SSBU_RB_STAMPS=3: the alias stamps' ranges, asked on the copy threads too; see sync) */
void watch_rb_scan(u64 lo, u64 hi, u64 stamp, void **pages);
static u64 (*scan_ranges)[2];
static u32 nscan, scan_cap;
static u64 scan_stamp;
static u64 *scan_dirty;   /* (a load's questions: the pages found written set here, nothing reset - watch_rb_dirty_scan) */
void watch_rb_dirty_scan(u64 lo, u64 hi, u64 *bits, void **pages);
/* (SSBU Arena's LOADNT, b1e8629) A load's page copies with non-temporal stores: the pages a load writes back (some MB)
 * are not read again at once, and a plain copy first reads every destination line into the cache (and pushes the
 * game's own data out of it). The bytes written are the same. Off unless SSBU_RB_LOADNT=1 (round 4, 17/11: alternated six-stage runs
 * gave the load's memory part 4.06 against 4.24 ms and no gain on the tick, 38.0 against 37.5 ms: not kept on). */
#include <emmintrin.h>
static int jobs_nt;   /* (set around a load's memory_load) */
/* SSBU_RB_UNDO_NT=1 (OpenSmash runtime round 5, default off): a save's copies into the undo records (the shadow's old bytes of each
 * page that changed: ~1,650 pages, 6.6 MB a save in a fight) with non-temporal stores - a record is read again only by a load of an
 * older state, if ever, and a plain copy reads every destination line first and pushes the game's data out of the caches. */
static int undo_nt = -1;
static int loadnt_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_LOADNT"); on = e && !strcmp(e, "1"); }
    return on;
}
/* ---- THE STEADY PAGES' HASHES (round 6, SSBU_RB_PHASH=1; after SSBU Arena's LOADHASH) --------------------------------
 * A steady page (written at every save: some 7800 of a fight's pages, 31 MB) is compared with its copy in the shadow at
 * each save and each load, and five in six are found unchanged: 62 MB read, at the memory's pace (2.6 ms a save, 2.4 a
 * load on five threads), and the shadow's 31 MB pushed through the caches for nothing. With this, the shadow's copy of
 * such a page is not read: a 64-bit hash of it is kept (ph_hash, by alias page) and the page in memory is hashed and
 * compared with that - half the bytes, none of them the shadow's.
 * The hash kept is always the hash of the shadow's bytes, taken from the shadow page itself right after it was written
 * or compared equal byte for byte. It counts only if the sync before this one (a save's or a load's) confirmed or set
 * it (ph_tag == ph_seq - 1): a page that left the steady set for a sync, was not present, was left out, or whose shadow
 * was written by anything else (the undo records of a load of an older state, the pages the GPU wrote during a save:
 * both clear the tag; the GPU's own pages are never hashed) is compared byte for byte again, and hashed from there.
 * Two different pages can have the same hash: chance alone would do it once in 2^64 (some 10^9 comparisons in a long session), if the hash
 * mixes every byte well. The first one did not, in the page's last 64 bytes: see page_hash, and tests/test_rb_page_hash.py for what is asked of it.
 * Needs AES instructions (every x86-64 processor since 2011; without them: off). SSBU_RB_CHECKLOAD=1 checks it: every
 * present page against the shadow after each save and load. */
#include <wmmintrin.h>
#include <smmintrin.h>
#ifdef _WIN32
#include <intrin.h>
#endif
static int ph_on = -1;
static u64 *ph_hash; static u32 *ph_tag; static u8 *ph_ok;   /* by alias page; ph_ok: by 2 MB chunk of the alias area, its entries committed */
static u32 ph_seq = 2;   /* the sync under way (a hash confirmed by sync n is good at sync n + 1 only) */
static LONG64 ph_n[4];   /* pages found equal by hash, found different by hash, compared byte for byte (no hash yet), hashes set
                           * (LONG64, as InterlockedAdd64 takes: Linux's is long, not long long - 0.6.1, new compilers' error) */
#if defined(__x86_64__) || defined(_M_X64)
__attribute__((target("aes,sse4.1")))
#endif
static u64 page_hash(const u8 *p) {
    const __m128i k = _mm_set_epi64x((long long)0x9e3779b97f4a7c15ull, (long long)0xbf58476d1ce4e5b9ull);
    __m128i a = _mm_set_epi64x(0x243f6a8885a308d3ll, 0x13198a2e03707344ll), b = _mm_set_epi64x((long long)0xa4093822299f31d0ull, 0x082efa98ec4e6c89ll);
    __m128i c = _mm_set_epi64x(0x452821e638d01377ll, (long long)0xbe5466cf34e90c6cull), d = _mm_set_epi64x((long long)0xc0ac29b7c97c50ddull, 0x3f84d5b5b5470917ll);
    for (int i = 0; i < 0x1000; i += 64) {
        a = _mm_aesenc_si128(_mm_xor_si128(a, _mm_loadu_si128((const __m128i *)(p + i))), k);
        b = _mm_aesenc_si128(_mm_xor_si128(b, _mm_loadu_si128((const __m128i *)(p + i + 16))), k);
        c = _mm_aesenc_si128(_mm_xor_si128(c, _mm_loadu_si128((const __m128i *)(p + i + 32))), k);
        d = _mm_aesenc_si128(_mm_xor_si128(d, _mm_loadu_si128((const __m128i *)(p + i + 48))), k);
    }
    /* Each lane is mixed whole before two are put together. Without this the page's last 64 bytes had had one round only: the same change in
     * two neighbours there (an action's frame counter and its twin, at +0xfe0 and +0xff0 or +0xfc0 and +0xfd0) cancelled out once in some
     * 130 times, the page was taken for unchanged, and a rollback put an old counter back (tests/test_rb_page_hash.py). */
    for (int i = 0; i < 3; i++) { a = _mm_aesenc_si128(a, k); b = _mm_aesenc_si128(b, k); c = _mm_aesenc_si128(c, k); d = _mm_aesenc_si128(d, k); }
    a = _mm_aesenc_si128(_mm_xor_si128(a, b), k); c = _mm_aesenc_si128(_mm_xor_si128(c, d), k);
    a = _mm_aesenc_si128(_mm_xor_si128(a, c), k); a = _mm_aesenc_si128(a, k); a = _mm_aesenc_si128(a, k); a = _mm_aesenc_si128(a, k);
    return (u64)_mm_cvtsi128_si64(a) ^ (u64)_mm_extract_epi64(a, 1);
}
static int ph_init(void) {
    if (ph_on < 0) {
        const char *e = getenv("SSBU_RB_PHASH");
        int info[4];
        __cpuid(info, 1);
        int want = !e || !*e ? 2 : *e == '1' || *e == '2' ? *e - '0' : 0;   /* (2 by default since v0.5.0, round 7; 0: off) */
        ph_on = (info[2] >> 25 & 1) && (info[2] >> 19 & 1) ? want : 0;   /* (AES, SSE4.1) */
        if (ph_on) {
            ph_hash = VirtualAlloc(NULL, (ALIAS_SIZE >> 12) * sizeof *ph_hash, MEM_RESERVE, PAGE_READWRITE);
            ph_tag = VirtualAlloc(NULL, (ALIAS_SIZE >> 12) * sizeof *ph_tag, MEM_RESERVE, PAGE_READWRITE);
            ph_ok = calloc(ALIAS_SIZE >> CH_SHIFT, 1);
            if (!ph_hash || !ph_tag || !ph_ok) ph_on = 0;
        }
    }
    return ph_on;
}
/* The last job listed is a steady page's (alias page a, not the GPU's): compared, and its hash kept, by the hash.
 * dir 1: d2 is the shadow's copy and s2 the page in memory (a save); 0: the other way (a load). */
static void ph_job(u64 a, int dir) {
    if (ph_on <= 0) return;
    u64 ch = a >> (CH_SHIFT - 12);
    if (!ph_ok[ch]) {   /* (this chunk's 512 entries: a page of hashes, half a page of tags) */
        if (!VirtualAlloc(ph_hash + (ch << (CH_SHIFT - 12)), CH_PAGES * sizeof *ph_hash, MEM_COMMIT, PAGE_READWRITE) ||
            !VirtualAlloc(ph_tag + (ch << (CH_SHIFT - 12)), CH_PAGES * sizeof *ph_tag, MEM_COMMIT, PAGE_READWRITE)) return;
        ph_ok[ch] = 1;
    }
    jobs[njobs - 1].hx = (u32)a + 1; jobs[njobs - 1].hdir = (u8)dir;
}
/* (round 7) SSBU_RB_PHASH=2: the GPU's own steady pages too (a third of the steady pages, compared byte for byte until
 * now: both copies read). A page the GPU's thread writes during a save or a load is in its log and copied again after
 * (gpu_pages_again clears its hash; a load's copies leave the shadow as it is), as for the byte comparison. */
static u64 *sm_gpu;   /* (below: a bit per alias page, in an nvmap allocation) */
static int ph_gpu_ok(u64 a) { return ph_on > 0 && (ph_on == 2 || !(sm_gpu && sm_bit(sm_gpu, a))); }
/* (a page's shadow written outside the steady pages' jobs: its hash no longer counts) */
static void ph_forget(const u8 *p) {
    if (ph_on > 0 && sm_alias(p)) {
        u64 a = sm_ap(p);
        if (ph_ok[a >> (CH_SHIFT - 12)]) ph_tag[a] = 0;
    }
}
static void ph_forget_all(void) { ph_seq += 2; }
static void page_copy_as(u8 *d, const u8 *s, int nt) {
    if (!nt || ((uintptr_t)d & 15)) { memcpy(d, s, 0x1000); return; }
    for (int i = 0; i < 0x1000; i += 64) {
        __m128i a = _mm_loadu_si128((const __m128i *)(s + i)), b = _mm_loadu_si128((const __m128i *)(s + i + 16));
        __m128i c = _mm_loadu_si128((const __m128i *)(s + i + 32)), e = _mm_loadu_si128((const __m128i *)(s + i + 48));
        _mm_stream_si128((__m128i *)(d + i), a); _mm_stream_si128((__m128i *)(d + i + 16), b);
        _mm_stream_si128((__m128i *)(d + i + 32), c); _mm_stream_si128((__m128i *)(d + i + 48), e);
    }
}
/* SSBU_RB_UNDO_ONCE (default 1; 0: as before) A load of a state some saves back puts back the pages of every state between,
 * and a page written at each frame is in each of their records: it was written once a record, to memory and to the shadow,
 * whole. Now each page is written once, with the oldest record's bytes (the ones that stayed at the end before), and of
 * these only the 64-byte lines that differ: a line written back alike costs the memory a write for nothing. The shadow's
 * new hash is kept too (ph_hash), so the next save need not compare the two copies byte for byte.
 * 2 (tests): on and off in turn, every load and the frames up to the next one, so that one game measures both. */
static u64 once_seen;   /* (pages the last load put back once each) */
static int undo_once = -1, copy_early, load_merge, once_now, early_now, merge_now, put_side = -1;   /* (put_side: the side under way, -1: no turns) */
static int put_flag(const char *name) { const char *e = getenv(name); return e && *e >= '0' && *e <= '2' ? *e - '0' : 1; }
static void put_flags(int turn) {   /* (turn: at the start of each load's memory) */
    if (undo_once < 0) { undo_once = put_flag("SSBU_RB_UNDO_ONCE"); copy_early = put_flag("SSBU_RB_COPY_EARLY"); load_merge = put_flag("SSBU_RB_LOAD_MERGE"); }
    if (turn && (undo_once == 2 || copy_early == 2 || load_merge == 2)) put_side = put_side != 1;
    int side = put_side > 0;
    once_now = undo_once == 2 ? side : undo_once; early_now = copy_early == 2 ? side : copy_early; merge_now = load_merge == 2 ? side : load_merge;
}
int rb_put_side(void) { return put_side; }   /* (hle_rb_core.c: the catch-ups' times by side) */
static void page_put(u8 *d, const u8 *s) {
    for (int i = 0; i < 0x1000; i += 64) {
        u64 a[8], b[8], x = 0;
        memcpy(a, s + i, 64); memcpy(b, d + i, 64);
        for (int k = 0; k < 8; k++) x |= a[k] ^ b[k];
        if (x) memcpy(d + i, a, 64);
    }
}
/* Of the blocks `part` at s, one after another, those in `mk` to pages d and e, where they differ. */
static void blocks_put(u8 *d, u8 *e, const u8 *s, u32 part, u32 mk) {
    for (; part; part &= part - 1, s += 0x100) {
        u32 o = (u32)__builtin_ctz(part) << 8;
        if (!(mk >> (o >> 8) & 1)) continue;
        for (u32 i = 0; i < 0x100; i += 64) {
            __m128i x0 = _mm_loadu_si128((const __m128i *)(s + i)), x1 = _mm_loadu_si128((const __m128i *)(s + i + 16)), x2 = _mm_loadu_si128((const __m128i *)(s + i + 32)), x3 = _mm_loadu_si128((const __m128i *)(s + i + 48));
            for (int t = 0; t < 2; t++) {
                __m128i *q = (__m128i *)((t ? e : d) + o + i);
                __m128i x = _mm_and_si128(_mm_and_si128(_mm_cmpeq_epi8(x0, _mm_loadu_si128(q)), _mm_cmpeq_epi8(x1, _mm_loadu_si128(q + 1))),
                                          _mm_and_si128(_mm_cmpeq_epi8(x2, _mm_loadu_si128(q + 2)), _mm_cmpeq_epi8(x3, _mm_loadu_si128(q + 3))));
                if (_mm_movemask_epi8(x) != 0xFFFF) { _mm_storeu_si128(q, x0); _mm_storeu_si128(q + 1, x1); _mm_storeu_si128(q + 2, x2); _mm_storeu_si128(q + 3, x3); }
            }
        }
    }
}
static void page_copy(u8 *d, const u8 *s) { page_copy_as(d, s, jobs_nt); }
#ifdef SSBU_STORE_MARKS
/* (hle_rb_walk.h) What a thread counted: open pages, those with marks, their blocks, the blocks changed, the pages copied, the records' entries put back, pages left to the records. */
typedef struct WkSum { long long open, pages, blocks, diff, copied, puts, skip; } WkSum;
enum { WK_OPEN, WK_PAGES, WK_BLOCKS, WK_DIFF, WK_COPIED, WK_PUTS, WK_SKIP };
static volatile LONG wk_pub, wk_next;   /* (the units that may be taken; the next one) */
static int wk_one(WkSum *s);
static void wk_leave(const WkSum *s);
#else
enum { wk_pub = 0 };
#endif
static void jobs_work(void) {
    if (nscan) {
        static __declspec(thread) void **buf;
        if (!buf) buf = malloc(sizeof *buf * 65536);
        for (LONG j; buf && (j = InterlockedIncrement(&jobs_next) - 1) < (LONG)nscan;)
            if (scan_dirty) watch_rb_dirty_scan(scan_ranges[j][0], scan_ranges[j][1], scan_dirty, buf);
            else watch_rb_scan(scan_ranges[j][0], scan_ranges[j][1], scan_stamp, buf);
        return;
    }
    long long hn[4] = {0, 0, 0, 0};
#ifdef SSBU_STORE_MARKS
    WkSum ws = {0};
#endif
    for (;;) {
        LONG j, e;
        for (u32 looks = 0;;) {
            int shut = __atomic_load_n(&jobs_shut, __ATOMIC_ACQUIRE);   /* (read first: closed, the number after it is the last one) */
            LONG lim = __atomic_load_n(&jobs_pub, __ATOMIC_ACQUIRE);
            j = __atomic_load_n(&jobs_next, __ATOMIC_RELAXED);
            if (j < lim) {
                e = j + 32 < lim ? j + 32 : lim;
                if (InterlockedCompareExchange(&jobs_next, e, j) == j) break;
                continue;
            }
#ifdef SSBU_STORE_MARKS
            if (wk_one(&ws)) { looks = 0; continue; }   /* (shown before the list is closed, as the jobs are) */
            if (shut) wk_leave(&ws);
#endif
            if (shut) { for (int k = 0; k < 4; k++) if (hn[k]) InterlockedAdd64(&ph_n[k], hn[k]); return; }
            if (++looks > 400) SwitchToThread(); else YieldProcessor();   /* (the listing thread may be the one without a processor) */
        }
        for (; j < e; j++) {
            CopyJob *q = &jobs[j];
            if (q->put) {   /* (undo_put_list: a page of an older state, s1, to memory and to the shadow) */
                if (q->part) { blocks_put(q->d1, q->d2, q->s1, q->part, q->mk); continue; }
                page_put(q->d1, q->s1); page_put(q->d2, q->s1);
                if (q->hx) { ph_hash[q->hx - 1] = page_hash(q->s1); ph_tag[q->hx - 1] = ph_seq; }
                continue;
            }
            int nt = jobs_nt || (undo_nt > 0 && q->slot != NO_SLOT);
            if (q->part) blocks_pack(q->d1, q->s1, q->part, nt);
            else if (q->d1) page_copy_as(q->d1, q->s1, nt);
#ifdef SSBU_STORE_MARKS
            if (q->mk) {   /* (hle_rb_marks.h) its marked blocks: compared (cmp_only: which differ, noted), or those that differ copied */
                u32 d = q->hdir ? q->mk : mk_compare(q->d2, q->s2, q->mk);   /* (hdir: known already) */
                if (q->same) *q->same = !d;
                if (q->cmp_only) mk_diff[q->hpage] = (u16)d; else if (d) mk_copy(q->d2, q->s2, d);
                continue;
            }
#endif
            if (q->hx) {   /* (a steady page with its hash: see page_hash) */
                u32 a = q->hx - 1;
                const u8 *live = q->hdir ? q->s2 : q->d2, *shadow = q->hdir ? q->d2 : q->s2;
                int good = ph_tag[a] == ph_seq - 1;
                if (q->same) {
                    if (good) { *q->same = page_hash(live) == ph_hash[a]; hn[!*q->same]++; }
                    else {
                        *q->same = !memcmp(q->d2, q->s2, 0x1000); hn[2]++;
                        if (*q->same) { ph_hash[a] = page_hash(shadow); good = 1; }
                    }
                    if (*q->same) { ph_tag[a] = ph_seq; continue; }
                    if (q->cmp_only) continue;   /* (its copy is a job of its own, listed after: it sets the hash) */
                }
                page_copy(q->d2, q->s2);
                if (q->hdir || !good) { ph_hash[a] = page_hash(shadow); hn[3]++; }   /* (the shadow's bytes, as written or as they are) */
                ph_tag[a] = ph_seq;
                continue;
            }
            if (q->same && q->hpage) {   /* (SSBU_RB_SM_HASH - with SSBU_RB_PHASH=0: a steady page by its hash, d2 the shadow's copy, s2 memory) */
                u64 a = q->hpage - 1, h = sm_page_hash(q->s2);
                if (sm_hv[a] == sm_hepoch) *q->same = h == sm_hash[a];
                else { *q->same = !memcmp(q->d2, q->s2, 0x1000); sm_hv[a] = sm_hepoch; }
                sm_hash[a] = h;   /* (unchanged, or memory's bytes, which the copy below or the undo pass puts in the shadow) */
                if (*q->same || q->cmp_only) continue;
            } else if (q->same) { *q->same = !memcmp(q->d2, q->s2, 0x1000); if (*q->same || q->cmp_only) continue; }
            if (q->d2) page_copy(q->d2, q->s2);
        }
        if (jobs_nt || undo_nt > 0) _mm_sfence();
    }
}
static DWORD WINAPI jobs_worker(void *p) {
    HANDLE go = p;
#ifdef COPY_GATE
    for (;;) {
        WaitForSingleObject(go, INFINITE);
        if (!jobs_gate_on) { jobs_work(); InterlockedIncrement(&jobs_done); continue; }
        if (InterlockedIncrement(&jobs_gate) & JOBS_OPEN) jobs_work();
        InterlockedDecrement(&jobs_gate);
        if (jobs_gate_flip) InterlockedIncrement(&jobs_done);
    }
#else
    for (;;) { WaitForSingleObject(go, INFINITE); jobs_work(); InterlockedIncrement(&jobs_done); }
#endif
}
/* the copy threads called (jobs_next is 0, the lists are ready, or open: jobs_start) */
static int jobs_all;   /* (this time every one of them is waited for: the gate off, or the flip's other side) */
static void jobs_call(int helpers) {
#ifdef COPY_GATE
    if (jobs_gate_on < 0) {
        const char *e = getenv("SSBU_RB_COPY_GATE"), *f = getenv("SSBU_RB_COPY_GATE_FLIP");
        jobs_gate_flip = f && atoi(f) > 0 ? atoi(f) : 0;
        jobs_gate_on = !(e && *e == '0');
    }
    jobs_all = !jobs_gate_on || (jobs_gate_flip && ld32(0x71052c5184ull) / (u32)jobs_gate_flip & 1);   /* (the logic frame) */
    if (helpers && jobs_gate_on) InterlockedExchangeAdd(&jobs_gate, JOBS_OPEN);
#endif
    for (int i = 0; i < helpers; i++) SetEvent(jobs_go[i]);
}
/* the work done with them, and the last of it waited for */
static void jobs_finish(int helpers) {
    jobs_work();
#ifdef COPY_GATE
    if (!helpers) return;
    int all = jobs_all;
    double t = now_ms();
    if (jobs_gate_on && all) while (jobs_done < helpers) YieldProcessor();   /* (the flip's other side) */
    if (jobs_gate_on) InterlockedExchangeAdd(&jobs_gate, -JOBS_OPEN);
    /* (one with jobs in hand may have lost its processor, to this very thread too: after a moment it is given way) */
    for (int n = 0; jobs_gate_on ? jobs_gate != 0 : jobs_done < helpers; n++)
        if (jobs_gate_on && n >= 2000) SwitchToThread(); else YieldProcessor();
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    t = now_ms() - t;
    jobs_waits[all]++; jobs_wait_sum[all] += t; if (t > 2) jobs_waits_long[all]++; if (t > jobs_wait_max[all]) jobs_wait_max[all] = t;
#else
    while (jobs_done < helpers) YieldProcessor();
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
#endif
}
static void jobs_together(int helpers) { jobs_call(helpers); jobs_finish(helpers); }
void rb_copy_wait_report(void) {   /* (at the fight's end, and with hle_rb_core.c's cost lines) */
#ifdef COPY_GATE
    for (int k = 0; k < 2; k++) if (jobs_waits[k])
        fprintf(stderr, "[rb] copy threads: waited for %lld times (%s): %.1f ms in all, %lld over 2 ms, worst %.1f ms\n", jobs_waits[k],
                k ? "every thread, as before" : "only those with work, SSBU_RB_COPY_GATE", jobs_wait_sum[k], jobs_waits_long[k], jobs_wait_max[k]);
#endif
}
/* How many copy threads a computer with n logical processors gets, without SSBU_RB_COPY_THREADS.
 * Half of them, 4 to 8: the guest threads are held while they copy. 8 against 4 on a 16-thread PC: the steady pages' comparison 0.9 ms a
 * save instead of 1.4, the hashes then reading memory alone. With 4 or fewer: 2 (it was 4). The listing thread copies as well, so 4 more were
 * five threads for four processors. 2 against 4 on a 4-core Linux PC, 3 rounds each in turn, one fight: a load 4.78 ms instead of 5.08, 6.60
 * instead of 7.04 with two games; a save 3.64 instead of 3.71, 5.02 instead of 5.26; the longest wait for them 12.0 ms instead of 23.5. */
static int copy_threads_for(int n) { return n <= 4 ? 2 : n < 8 ? 4 : n > 16 ? 8 : n / 2; }
static void jobs_workers(void) {
    if (undo_nt < 0) { const char *e = getenv("SSBU_RB_UNDO_NT"); undo_nt = !(e && *e == '0'); }   /* (test/os-opt: on by default) */
    if (nworkers < 0) {
        const char *e = getenv("SSBU_RB_COPY_THREADS");
        nworkers = e && *e ? atoi(e) : copy_threads_for((int)rt_cpu_count());
        if (nworkers > 16) nworkers = 16;
        for (int i = 0; i < nworkers; i++) {
            jobs_go[i] = CreateEventA(NULL, FALSE, FALSE, NULL);
            HANDLE h = CreateThread(NULL, 0, jobs_worker, jobs_go[i], 0, NULL);
            if (h) { SetThreadDescription(h, L"rollback copies"); jobs_th[i] = h; if (jobs_mask) SetThreadAffinityMask(h, jobs_mask); }
        }
    }
}
static void jobs_run(void) {
    double t = now_ms();
    if (js_open) {   /* (they are at work: the rest of the list shown, and closed) */
        __atomic_store_n(&jobs_pub, (LONG)njobs, __ATOMIC_RELEASE);
        __atomic_store_n(&jobs_shut, 1, __ATOMIC_RELEASE);
        jobs_finish(nworkers);
        js_open = 0;
    } else {
        jobs_workers();
        jobs_next = 0; jobs_done = 0; jobs_pub = (LONG)njobs; jobs_shut = 1;
        jobs_together(njobs >= 256 || wk_pub ? nworkers : 0);
    }
    njobs = 0;
    jobs_ms += now_ms() - t;
}
/* (SSBU_RB_COPY_EARLY) The copy threads at the list from now on, until jobs_run; what is listed already is part of it. */
static void jobs_start(void) {
    if (js_open) return;
    jobs_workers();
    if (nworkers < 1) return;
    jobs_next = 0; jobs_done = 0; jobs_shut = 0;
    __atomic_store_n(&jobs_pub, (LONG)(njobs & ~31u), __ATOMIC_RELEASE);
    js_open = 1;
    jobs_call(nworkers);
}
/* (hle_rb_core.c rb_pin) the copy threads' processors; 0: every processor of the process again */
void rb_copy_threads_mask(u64 mask) {
    DWORD_PTR pa = 0, sa = 0;
    if (!mask) GetProcessAffinityMask(GetCurrentProcess(), &pa, &sa);
    jobs_mask = (DWORD_PTR)mask;
    for (int i = 0; i < 16; i++) if (jobs_th[i]) SetThreadAffinityMask(jobs_th[i], mask ? (DWORD_PTR)mask : pa);
}
/* The scan ranges listed (scan_ranges, nscan) on this thread and the copy threads at once. */
static void scan_run(void) {
    if (nworkers < 0) jobs_run();   /* (starts the copy threads: no jobs listed) */
    jobs_next = 0; jobs_done = 0;
    jobs_together(nworkers);
    nscan = 0;
}
/* part 0: every entry; 1: only the content of pages not the GPU's (a load beside the GPU's queue, before it is done:
 * memory_load); 2: every entry but those */
static int is_gpu_page(const void *p);
static int settle_runs(void);
static void give_back(u8 *lo, u8 *hi);
static void undo_apply(const Undo *u, int part) {
    for (u32 i = 0; i < u->n; i++) {
        u8 *p = u->cur[i];
        if (part && (part == 1) != (u->how[i] == U_CONTENT && !is_gpu_page(p))) continue;
        Chunk *c = chunk_of(p, 1);
        if (!c) continue;
        u32 k = (u32)((p - c->base) >> 12);
        if (u->how[i] == U_ABSENT) {
            /* (its neighbours too, when they are the entries after it: they came together, and the record has them in that order) */
            u32 n = 1;
            while (settle_runs() && i + n < u->n && u->how[i + n] == U_ABSENT && u->cur[i + n] == p + ((u64)n << 12)) n++;
            if (n > 1) {
                give_back(p, p + ((u64)n << 12));
                for (u32 q = 0; q < n; q++) { u8 *g = p + ((u64)q << 12); set_present(chunk_of(g, 1), (u32)(H2G(g) >> 12) & (CH_PAGES - 1), 0); }
                i += n - 1;
                continue;
            }
            gpu_memory_unmapping(H2G(p), 0x1000);
            if (kernel_rb_keep_page(p)) ld_ev_note(2, p);   /* (SSBU_RB_DCDEFER: kept committed, its protection as it is) */
            else { ld_ev_note(0, p); VirtualFree(p, 0x1000, MEM_DECOMMIT); sm_gone(p); }
            set_present(c, k, 0);
            continue;
        }
        if (u->how[i] == U_COMMIT) { ld_ev_note(1, p); VirtualAlloc(p, 0x1000, MEM_COMMIT, PAGE_READWRITE); sm_present(p); }
        else if (sm_near && sm_on && sm_is_cold(p)) {   /* (SSBU_RB_SM_COLD_NEAR: opened here, alone - not by a copy thread's fault, with its group) */
            u64 a = sm_ap(p);
            AcquireSRWLockExclusive(&sm_lock);
            undo_opened += sm_open_locked(a, a + 1);
            ReleaseSRWLockExclusive(&sm_lock);
        }
        job_add(p, undo_page(u, i), shadow_page(c, p), undo_page(u, i), NO_SLOT);
        if (u->part[i] != UNDO_ALL) { CopyJob *q = &jobs[njobs - 1]; q->put = 1; q->part = u->part[i]; q->mk = q->part; }
        ph_forget(p);
        set_present(c, k, 1);
    }
    jobs_run();
}

/* (SSBU_RB_UNDO_ONCE) The records of states 1..age, all of them nothing but content (undo_beside), at once: the oldest first and
 * each page only the first time, which is what is left when they are put back one after another. gpu: the GPU's pages, or the others.
 * SSBU_RB_LOAD_MERGE (default 1; 0: as before; 2, tests: in turn; with SSBU_RB_UNDO_ONCE only): gpu 2, the records gone through once, in the list
 * of the load's own pages: the others' jobs, and the GPU's kept (ujobs) for the one list after its queue. The pages' marks (put) stay
 * until undo_marks_off: the sync leaves these pages alone. So a load has two lists, before its queue is done and after, not four or five. */
static const Undo *undo_at(int age);
static CopyJob *ujobs; static u32 nujobs, ujobs_cap;
static Chunk **put_on; static u32 nput_on, put_on_cap;
static int is_put(const Chunk *c, u32 k) { return (int)(c->put[k >> 6] >> (k & 63) & 1); }
static u32 put_got(const Chunk *c, u32 k) { return is_put(c, k) ? c->got[k] : 0; }   /* (its blocks listed) */
static void undo_marks_off(void) {
    for (u32 i = 0; i < nput_on; i++) { memset(put_on[i]->put, 0, sizeof put_on[i]->put); put_on[i]->put_on = 0; }
    nput_on = 0;
}
static void put_on_add(Chunk *c) {
    if (c->put_on) return;
    if (nput_on == put_on_cap) { put_on = realloc(put_on, sizeof *put_on * (put_on_cap = put_on_cap ? put_on_cap * 2 : 1024)); if (!put_on) rt_fatal("rollback: out of memory (a load's chunks)"); }
    put_on[nput_on++] = c; c->put_on = 1;
}
/* Entry i of u listed, for its blocks no older record has: 1. */
static int undo_put_one(const Undo *u, u32 i, int gpu) {
    u8 *p = u->cur[i];
    int gp = is_gpu_page(p) != 0;
    if (gpu != 2 && gp != gpu) return 0;
    Chunk *c = chunk_of(p, 1);
    if (!c) return 0;
    u32 k = (u32)((p - c->base) >> 12);
    u32 part = u->part[i], got = put_got(c, k), m = part & ~got;
    if (!m) return 0;
    put_on_add(c);
    c->put[k >> 6] |= 1ull << (k & 63); c->got[k] = (u16)(got | m);
    int al = sm_alias(p) != 0; u64 ap = al ? sm_ap(p) : 0;
    if (sm_near && sm_on && sm_is_cold(p)) {   /* (as in undo_apply) */
        AcquireSRWLockExclusive(&sm_lock);
        undo_opened += sm_open_locked(ap, ap + 1);
        ReleaseSRWLockExclusive(&sm_lock);
    }
    u8 *data = undo_page(u, i);
    job_add(p, data, shadow_page(c, p), data, NO_SLOT);
    /* (a page whose copy in the shadow was given up is written whole, as before: the write is what brings the copy back) */
    jobs[njobs - 1].put = !(al && ((sm_lazy && sm_bit(sm_lazy, ap)) || (sm_unc && sm_bit(sm_unc, ap))));
    ph_forget(p);
    if (m != UNDO_ALL) { CopyJob *q = &jobs[njobs - 1]; q->put = 1; q->part = (u16)part; q->mk = m; }   /* (some blocks: the shadow has its copy of the page, shadow_page) */
    else if (jobs[njobs - 1].put && al && ph_gpu_ok(ap)) ph_job(ap, 0);
    set_present(c, k, 1);
    if (gpu == 2 && gp) {   /* (not yet: after the GPU's queue) */
        if (nujobs == ujobs_cap) { ujobs = realloc(ujobs, sizeof *ujobs * (ujobs_cap = ujobs_cap ? ujobs_cap * 2 : 4096)); if (!ujobs) rt_fatal("rollback: out of memory (a load's pages)"); }
        ujobs[nujobs++] = jobs[--njobs];
    }
    return 1;
}
static u64 undo_put_list(int age, int gpu) {
    u64 n = 0;
    for (int a = age; a >= 1; a--) {
        const Undo *u = undo_at(a);
        for (u32 i = 0; i < u->n; i++) n += (u64)undo_put_one(u, i, gpu);
    }
    if (gpu != 2) { undo_marks_off(); jobs_run(); }
    return n;
}

/* ---- the layout ---- */
static u64 kmap(u64 (*guest)[2], u32 *n) {
    *n = kernel_rb_regions(guest, 16384);
    if (*n > 16384) *n = 16384;
    u64 sig = 0xcbf29ce484222325ull;
    for (u32 g = 0; g < *n; g++) { sig = (sig ^ guest[g][0]) * 0x100000001b3ull; sig = (sig ^ guest[g][1]) * 0x100000001b3ull; }
    return sig;
}
static int base_cmp(const void *a, const void *b) { u64 x = ((const u64 *)a)[0], y = ((const u64 *)b)[0]; return (x > y) - (x < y); }
/* Is guest address a in one of the regions (sorted by base)? */
static int in_guest(u64 a, u64 (*guest)[2], u32 ng) {
    u32 lo = 0, hi = ng;
    while (lo < hi) { u32 m = (lo + hi) / 2; if (guest[m][0] <= a) lo = m + 1; else hi = m; }
    return lo && a < guest[lo - 1][0] + guest[lo - 1][1];
}
static int rw_committed(const MEMORY_BASIC_INFORMATION *m) {
    return m->State == MEM_COMMIT && (m->Protect & (PAGE_READWRITE | PAGE_EXECUTE_READWRITE)) && !(m->Protect & PAGE_GUARD);
}

/* A page's presence and content now differ from the shadow's, or may (committed or decommitted
 * since): to_shadow, the shadow takes them (with an undo entry); else memory takes the shadow's. */
static void settle_page(u8 *p, int now, int to_shadow) {
    if (!now && lazy_pages && sm_alias(p) && sm_bit(sm_lazy, sm_ap(p))) {
        /* (a lazy page gone from memory without rb_shadow_note first: its bytes are lost. Never seen; the states
         * before this save can't be rebuilt then - dropped, as when memory runs out for an undo record) */
        AcquireSRWLockExclusive(&sm_lock);
        if (sm_bit(sm_lazy, sm_ap(p))) { sm_lazy[sm_ap(p) >> 6] &= ~(1ull << (sm_ap(p) & 63)); sm_cold[sm_ap(p) >> 6] &= ~(1ull << (sm_ap(p) & 63)); sm_opening(sm_ap(p)); InterlockedDecrement64(&lazy_pages); lazy_lost++; if (to_shadow) undo_lost = 1; }
        ReleaseSRWLockExclusive(&sm_lock);
    }
    Chunk *c = chunk_of(p, now && to_shadow);   /* (no chunk: no page of it present in the shadow) */
    u32 k = c ? (u32)((p - c->base) >> 12) : 0;
    int was = is_present(c, k);
    if (!c && (to_shadow || !now)) return;
    if (to_shadow) ph_forget(p);   /* (merged: SSBU_RB_PHASH's hash of the shadow's page too) */
#ifdef SSBU_STORE_MARKS
    if (to_shadow && mk_had && sm_alias(p)) mk_had[sm_ap(p)] = mk_gen;   /* (the check: this save takes it whole) */
#endif
    if (to_shadow && sm_alias(p)) sm_hash_forget(sm_ap(p));
    if (to_shadow) {
        if (now) {
            undo_push(c, k, p, was ? U_CONTENT : U_ABSENT);
            memcpy(shadow_page(c, p), p, 0x1000);
            set_present(c, k, 1);
        } else if (was) {
            undo_push(c, k, p, U_COMMIT);
            set_present(c, k, 0);
        } else return;
    } else {
        if (was) {
            if (!now) { ld_ev_note(1, p); VirtualAlloc(p, 0x1000, MEM_COMMIT, PAGE_READWRITE); sm_present(p); }
            memcpy(p, shadow_page(c, p), 0x1000);
        } else if (now) {
            gpu_memory_unmapping(H2G(p), 0x1000);
            if (kernel_rb_keep_page(p)) ld_ev_note(2, p);   /* (SSBU_RB_DCDEFER: kept committed, its protection as it is) */
            else { ld_ev_note(0, p); VirtualFree(p, 0x1000, MEM_DECOMMIT); sm_gone(p); }
        } else return;
    }
    mstat.whole_pages++;
}

/* (SSBU_RB_SETTLE_RUNS, on unless 0 on Windows and Linux, off unless 1 on macOS) A load commits again and gives back pages in
 * whole runs: the renderer asked once for a run (gpu_memory_unmapping looks through every GPU allocation: some 10 us, for each
 * page before), one decommit for it. 2,112 pages - a stage or a fighter's move that takes some MB - cost a load 26 ms. The pages that
 * the older states' records give back too (undo_apply). */
static int settle_runs(void) {
    static int on = -1;
    if (on < 0) {
        const char *e = getenv("SSBU_RB_SETTLE_RUNS");
#ifndef __APPLE__
        on = !(e && *e == '0');
#else
        on = e && *e == '1';
#endif
    }
    return on;
}
static void give_back(u8 *lo, u8 *hi) {   /* (settle_page's last case, for each page of [lo, hi): there now, not in the shadow) */
    gpu_memory_unmapping(H2G(lo), (u64)(hi - lo));
    for (u8 *p = lo; p < hi;) {
        if (kernel_rb_keep_page(p)) { ld_ev_note(2, p); p += 0x1000; continue; }
        u8 *q = p + 0x1000;
        while (q < hi && !kernel_rb_keep_page(q)) q += 0x1000;
        ld_ev_note(0, p); ld_ev_note(0, q - 0x1000);
        if (!VirtualFree(p, (SIZE_T)(q - p), MEM_DECOMMIT)) for (u8 *g = p; g < q; g += 0x1000) VirtualFree(g, 0x1000, MEM_DECOMMIT);   /* (over two reservations) */
        for (; p < q; p += 0x1000) sm_gone(p);
        if (q < hi) { ld_ev_note(2, q); p = q + 0x1000; }   /* (that one is kept, and said so) */
    }
}

/* Pages in [lo, hi) as they are now, against the shadow (Windows asked about that range only). */
static void settle_range(u8 *lo, u8 *hi, int to_shadow) {
    MEMORY_BASIC_INFORMATION m;
    for (u8 *p = lo; p < hi;) {
        if (!VirtualQuery(p, &m, sizeof m)) break;
        u8 *end = (u8 *)m.BaseAddress + m.RegionSize;
        if (end > hi) end = hi;
        int now = rw_committed(&m);
        if (now && !to_shadow && settle_runs()) {
            while (p < end) {
                u8 *q = p;
                for (; q < end; q += 0x1000) {
                    Chunk *c = chunk_of(q, 0);
                    if (is_present(c, c ? (u32)((q - c->base) >> 12) : 0)) break;
                    sm_present(q);
                }
                if (q > p) { give_back(p, q); mstat.whole_pages += (u64)(q - p) >> 12; }
                if (q < end) { sm_present(q); settle_page(q, 1, 0); q += 0x1000; }
                p = q;
            }
            continue;
        }
        if (now) { for (; p < end; p += 0x1000) { sm_present(p); settle_page(p, 1, to_shadow); } continue; }
        if ((sm_on || lazy_pages) && m.State == MEM_COMMIT && m.Protect == PAGE_READONLY && sm_alias(p)) {
            /* (the state map's cold pages: present, and the shadow's own since it made them read-only) */
            for (; p < end; p += 0x1000) {
                if (sm_is_cold(p)) continue;
                if (SM_HP > 1) { sm_present(p); settle_page(p, 1, to_shadow); continue; }   /* (read-only for a neighbour's sake: there, and hot) */
                /* (opened since the question above by a thread that is not held, the GPU's or the sound's, with its group: there, and hot.
                 * Taken for gone, as it was, the states lost it. Asked under the lock: its mark goes before its protection) */
                AcquireSRWLockExclusive(&sm_lock);
                MEMORY_BASIC_INFORMATION o;
                int there = VirtualQuery(p, &o, sizeof o) && rw_committed(&o);
                ReleaseSRWLockExclusive(&sm_lock);
                if (there) { sm_present(p); settle_page(p, 1, to_shadow); continue; }
                Chunk *c = chunk_of(p, 0);
                if (c && is_present(c, (u32)((p - c->base) >> 12))) settle_page(p, 0, to_shadow);
            }
            continue;
        }
        /* not there now: only the pages the shadow has matter (a large range the game gave up or
         * never used is mostly chunks the shadow doesn't have: skipped whole) */
        while (p < end) {
            u8 *ce = (u8 *)(uintptr_t)((((u64)(uintptr_t)p >> CH_SHIFT) + 1) << CH_SHIFT);
            if (ce > end) ce = end;
            Chunk *c = chunk_of(p, 0);
            if (c && !to_shadow && settle_runs()) {   /* (its pages committed again in runs, then taken from the shadow as ones that are there) */
                while (p < ce) {
                    u8 *q = p;
                    while (q < ce && is_present(c, (u32)((q - c->base) >> 12)) && !(lazy_pages && sm_alias(q) && sm_bit(sm_lazy, sm_ap(q)))) q += 0x1000;
                    if (q > p && VirtualAlloc(p, (SIZE_T)(q - p), MEM_COMMIT, PAGE_READWRITE)) {
                        ld_ev_note(1, p); ld_ev_note(1, q - 0x1000);
                        for (; p < q; p += 0x1000) { sm_present(p); settle_page(p, 1, 0); }
                    } else {
                        if (is_present(c, (u32)((p - c->base) >> 12))) settle_page(p, 0, 0);
                        p += 0x1000;
                    }
                }
                continue;
            }
            if (c) for (; p < ce; p += 0x1000) if (is_present(c, (u32)((p - c->base) >> 12))) settle_page(p, 0, to_shadow);
            p = ce;
        }
    }
}

/* The whole layout: every page of the guest's regions (some 16 ms), and every page the shadow has. */
/* Shared pages of chunk c (sm_lazy: read-only, memory's bytes stand for the shadow's) outside the game's map now, but still in
 * memory: given back by the game and kept committed by the kernel (SSBU_RB_DCDEFER). settle_page, told only that they are not
 * there, took their marks and left them read-only: a stray write to one, which DCDEFER keeps them for, was then nobody's fault
 * to handle and a crash; and the older states were dropped, their bytes taken for lost. So they are opened first, as a write
 * opens them: each its copy, then writable. By runs: a question about memory reads the whole map of it on an older Linux. */
static void settle_kept(Chunk *c, u64 (*guest)[2], u32 ng) {
    static int told;
    if (c->kind != K_ALIAS || !lazy_pages) return;
    u64 b = sm_ap(c->base);
    for (u32 k = 0, e; k < CH_PAGES; k = e) {
#define KEPT(i) (is_present(c, i) && sm_bit(sm_lazy, b + (i)) && !in_guest(H2G(c->base + ((u64)(i) << 12)), guest, ng))
        e = k + 1;
        if (!KEPT(k)) continue;
        while (e < CH_PAGES && KEPT(e)) e++;
#undef KEPT
        for (u8 *p = c->base + ((u64)k << 12), *end = c->base + ((u64)e << 12); p < end;) {
            MEMORY_BASIC_INFORMATION m;
            if (!VirtualQuery(p, &m, sizeof m)) break;
            u8 *re = (u8 *)m.BaseAddress + m.RegionSize;
            if (re > end) re = end;
            if (m.State == MEM_COMMIT) {
                AcquireSRWLockExclusive(&sm_lock);
                sm_open_locked(sm_ap(p), sm_ap(p) + ((u64)(re - p) >> 12));
                ReleaseSRWLockExclusive(&sm_lock);
                if (!told++) fprintf(stderr, "[rb] shared pages the game gave back, kept in memory: writable again, with their copies (first %#llx, %llu pages; said once)\n", H2G(p), (u64)(re - p) >> 12);
            }
            p = re;
        }
    }
}
static void settle_all(int to_shadow) {
    static u64 guest[16384][2];
    u32 ng;
    kmap_sig = kmap(guest, &ng);
    /* present pages outside the guest's regions now: gone (unmapped) */
    qsort(guest, ng, sizeof *guest, base_cmp);
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        settle_kept(c, guest, ng);
        for (u32 k = 0; k < CH_PAGES; k++) {
            if (!is_present(c, k)) continue;
            if (!in_guest(H2G(c->base + ((u64)k << 12)), guest, ng)) settle_page(c->base + ((u64)k << 12), 0, to_shadow);
        }
    }
    for (u32 g = 0; g < ng; g++) settle_range(G2V(guest[g][0]), G2V(guest[g][0] + guest[g][1]), to_shadow);
}

/* The present pages as runs (regions[]), for the replay check and the logs. */
static void present_runs(void) {
    nregions = 0; mem_bytes = 0;
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        for (u32 k = 0; k < CH_PAGES; k++) {
            if (!is_present(c, k)) continue;
            u8 *p = c->base + ((u64)k << 12);
            mem_bytes += 0x1000;
            if (nregions && regions[nregions - 1].at + regions[nregions - 1].size == p) { regions[nregions - 1].size += 0x1000; continue; }
            if (nregions == regions_cap) regions = realloc(regions, sizeof *regions * (regions_cap = regions_cap ? regions_cap * 2 : 1024));
            regions[nregions].at = p; regions[nregions].size = 0x1000; nregions++;
        }
    }
}

/* The write watches start again from now (memory matches the shadow): the renderer's stamps for the
 * alias area, the others reset (by reservation: a call may not span two). */
static void watches_reset(void) {
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind == K_ALIAS) { shadow_seen = watch_rb_take(H2G(c->base), H2G(c->base) + (1ull << CH_SHIFT)); continue; }
        if (c->kind != K_WATCHED) continue;
        MEMORY_BASIC_INFORMATION m;
        for (u8 *p = c->base, *end = c->base + (1ull << CH_SHIFT); p < end && VirtualQuery(p, &m, sizeof m);) {
            u8 *e = (u8 *)m.BaseAddress + m.RegionSize;
            if (e > end) e = end;
            if (rw_committed(&m)) ResetWriteWatch(p, (SIZE_T)(e - p));
            p = e;
        }
    }
}

/* Called after a load put the kernel's tables back: the map signature of that state. */
static void kmap_refresh(void) {
    static u64 guest[16384][2];
    u32 ng;
    kmap_sig = kmap(guest, &ng);
}

/* (the stamp strategies, timed: see sync) */
static double stamp_ms[4];
static long long stamp_n[4], stamp_calls[4];
static u64 sm_seen_before;
static u64 SM_GAP = 1u << 20;
/* (The write watch's costs, measured on Windows 11 with the alias area's 64 GB reservation and some
 * 1.9 GB of it in use: a call ~15 us whatever its size, a page of its range ~4.5 ns, a written page
 * reset ~0.6 us (a question that resets nothing: nothing more). In units of a page of the range:
 * SSBU_RB_SM_CALL, SSBU_RB_SM_SCOST.) */
static u64 SM_CALL_COST = 3300, SM_STEADY_COST = 130;   /* (hot runs closer than this many pages are asked in one call: SSBU_RB_SM_GAP) */
static int sm_split = 1;
static u64 SM_QGAP = 256;   /* (was 1 << 20, so a load merged runs as a save does, up to 3300 pages apart: some 180,000 pages
                              * of range a load, 15 ns each. A call costs ~130 pages of range: runs closer than 256 merged) */
/* (a load's questions, which reset nothing: a call ~2 us, a page of the range ~15 ns; SSBU_RB_SM_QGAP) */    /* (SSBU_RB_SM_SPLIT=0: steady pages inside a run asked about too) */
void rb_stamp_report(void) {
    for (int m = 0; m < 4; m++)
        if (stamp_n[m])
            fprintf(stderr, "[rb] alias stamps, %s: %.3f ms a save over %lld saves, %.1f calls a save\n", m == 3 ? "the state map's hot pages" : m == 2 ? "runs on the copy threads too" : m ? "one call over all of it" : "a call per run of chunks",
                    stamp_ms[m] / stamp_n[m], stamp_n[m], (double)stamp_calls[m] / stamp_n[m]);
}

/* COOLING (SSBU_RB_SM_COOL=<n>, default 30; 0 off). A page a fight writes once is hot for the rest of the fight, and so
 * is the rest of its 64 KB group: a fight's hot set grew to ~15,000 pages a save while ~1,500 of them were written in
 * a save (the census, hle_rb_map.c) - each save asked the write watch about every one of them. A hot page that is not
 * steady, not the GPU's, not left out, and that no save found written for <n> saves in a row is made read-only again
 * (cold) at the end of a save's copies: memory is the shadow's there (nothing wrote it since the save before, and the
 * guest threads are held). A write by a thread not held between this save's questions and the protection is caught by
 * asking those pages once more (sm_cool_check): such a page is opened again, hot. Its next write faults it hot again. */
static u64 gpu_word(u64 i);
static u64 skip_word(u64 i);
static int SM_COOL = -1;
static u8 *sm_idle;                     /* a byte per alias page: saves in a row a hot page that is not steady was found unwritten */
static long long sm_cooled_wr, sm_cool_back, sm_cooled;
static void sm_cool_check(u64 lo, u64 hi, u64 save_clock) {   /* (alias pages [lo, hi): some of them cooled now) */
    u64 glo = ALIAS_BASE + (lo << 12), ghi = ALIAS_BASE + (hi << 12);
    watch_rb_take(glo, ghi);
    for (u64 p = watch_rb_next(glo, ghi, save_clock); p < ghi; p = watch_rb_next(p + 0x1000, ghi, save_clock)) {
        u64 k = sm_ap(G2H(p));
        AcquireSRWLockExclusive(&sm_lock);
        if (sm_bit(sm_cold, k)) { sm_open_locked(k, k + 1); sm_cool_back++; }
        ReleaseSRWLockExclusive(&sm_lock);
    }
}
/* SSBU_RB_SM_COOL_CHECK=<n> (a test's): every n saves, each page cooling made cold that is still cold is compared with
 * the shadow - a cold page is the shadow's by the state map's rule, so any difference is a write cooling missed. */
static u64 *sm_cmap;   /* (a bit per alias page: made cold by cooling) */
static int cool_check = -1;
static long long cool_checks, cool_checked, cool_bad;
static void sm_cool_verify(void) {
    static long long n;
    if (cool_check < 0) { const char *e = getenv("SSBU_RB_SM_COOL_CHECK"); cool_check = e && *e ? atoi(e) : 0; }
    if (cool_check <= 0) return;
    if (!sm_cmap) sm_cmap = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!sm_cmap || ++n % cool_check) return;
    long long bad = 0, seen = 0;
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base);
        for (u32 w = 0; w < CH_PAGES / 64; w++)
            for (u64 bits = sm_cmap[(b >> 6) + w] & sm_cold[(b >> 6) + w]; bits; bits &= bits - 1) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                u8 *p = c->base + ((u64)(w * 64 + z) << 12);
                if (!is_present(c, w * 64 + z) || sm_ap_lazy(p)) continue;
                seen++;
                if (memcmp(p, c->copy + (p - c->base), 0x1000)) { if (bad++ < 3) fprintf(stderr, "[rb] cooling check: cold page %p differs from the shadow\n", (void *)p); }
            }
    }
    cool_checks++; cool_checked += seen; cool_bad += bad;
}
/* (a save's sync, after its copies) Steady pages in and out (see SM_STEADY), and the cooling above. */
static void sm_streaks(u64 save_clock) {
    if (SM_COOL < 0) { const char *e = getenv("SSBU_RB_SM_COOL"); SM_COOL = e && *e ? atoi(e) : 30; if (SM_COOL > 250) SM_COOL = 250; }
    if (SM_COOL > 0 && !sm_idle) sm_idle = VirtualAlloc(NULL, SM_PAGES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    int cool_on = SM_COOL > 0 && sm_idle && save_clock;
    sm_cool_verify();
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base), clo = ~0ull, chi = 0;
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            u64 wi = (b >> 6) + w, cool = 0;
            for (u64 bits = sm_hot[wi]; bits; bits &= bits - 1) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                u64 a = (wi << 6) + z, m = 1ull << z;
                if (sm_steady[wi] & m) {
                    if (!sm_same[a]) sm_streak[a] = 0;
                    else if (++sm_streak[a] >= SM_IDLE) { sm_steady[wi] &= ~m; sm_streak[a] = 0; sm_demoted++; }
                    if (cool_on) sm_idle[a] = 0;
                } else if (sm_wr[wi] & m) {
                    if (++sm_streak[a] >= SM_STEADY) { sm_steady[wi] |= m; sm_streak[a] = 0; sm_promoted++; sm_hash_forget(a); }
                    if (cool_on) sm_idle[a] = 0;
                } else {
                    sm_streak[a] = 0;
                    if (cool_on && !((gpu_word(wi) | skip_word(wi)) & m) && ++sm_idle[a] >= SM_COOL && is_present(c, w * 64 + z)) cool |= m;
                }
            }
            sm_wr[wi] = 0;
            if (!cool) continue;
            AcquireSRWLockExclusive(&sm_lock);
            for (u64 left = cool; left;) {   /* (runs of a word at a time) */
                unsigned long z;
                _BitScanForward64(&z, left);
                u32 e = z;
                while (e < 64 && (left >> e & 1)) e++;
                sm_protect(c->base + ((u64)(w * 64 + z) << 12), (u64)(e - z) << 12, PAGE_READONLY);
                u64 m = (e == 64 ? ~0ull : (1ull << e) - 1) & ~((1ull << z) - 1);
                sm_hot[wi] &= ~m; sm_cold[wi] |= m;
                for (u32 k = z; k < e; k++) sm_idle[(wi << 6) + k] = 0;
                sm_cooled_wr += e - z; sm_cooled += e - z;
                if (sm_cmap) sm_cmap[wi] |= m;
                if ((wi << 6) + z < clo) clo = (wi << 6) + z;
                if ((wi << 6) + e > chi) chi = (wi << 6) + e;
                left &= ~m;
            }
            ReleaseSRWLockExclusive(&sm_lock);
        }
        if (chi) sm_cool_check(clo, chi, save_clock);
    }
}

/* (the sync, the state map on) The write watch over the hot pages that are not steady. A save takes
 * the news (resets the bits: measured in a fight ~19 us a call, ~1 us a page found written, ~11 ns
 * a page of the range), in runs merged where a merge costs less than a call; a load only asks
 * (no reset: the next save's reset takes those pages' news, which are written again by the load
 * anyway) and lists the pages in sm_dirty. */
static u64 *sm_dirty;
/* ---- GPU memory: the nvmap allocations (hle_nv.c) ----
 * Command buffers, constant and vertex data, textures: what the game writes there each frame the GPU reads, and the fight
 * never reads back. SSBU_RB_SKIP_GPU=1 (experimental, off): in a fight those pages are left out of saves and loads (not
 * asked about, not compared, not copied). Fight hashes stayed equal over whole fights so, but 3 fights of 7 hung after a
 * rollback, the game's main thread spinning in the SDK (sdk+0x427010 -> 0x3ce7d0: NVN), also with the semaphores' pages
 * kept in (gpu_written_in): the CPU's own data in the GPU's memory is state too. Off: in, counted in the SAVE lines. */
static int skip_gpu = -1;
static u64 *sm_gpu;                    /* a bit per alias page: in an nvmap allocation */
static u64 *sm_skip;                   /* a bit per alias page: left out (the GPU's with SSBU_RB_SKIP_GPU=1, SSBU_RB_SKIP's ranges) */
static u64 *sm_gpuw;                   /* a bit per alias page: the GPU thread wrote it (semaphores, reports, uploads): kept in */
static u64 gpuw_cursor;               /* (the GPU log's runs read so far) */
static u64 (*gpu_rng)[2]; static u32 ngpu_rng;   /* every allocation, sorted and merged (guest addresses) */
/* SSBU_RB_SKIP_GPU=2: only the GPU's pure data left out. Every allocation (al, sorted by address, not merged) is kept
 * in once a thread other than the GPU's wrote any page of it (al_cpu: a fault on its read-only pages, sm_fault, or the
 * system writing for us, rb_guest_writing): NVN's own structures, the command memory and the constants the CPU fills,
 * file data. Its pages are made read-only at the fight's first save and again every SSBU_RB_GPU_REPROTECT saves (60)
 * while none was found, so a write by the CPU faults; the GPU's own writes open them and say nothing. Nothing is left
 * out before SSBU_RB_GPU_WARMUP saves of the fight (120). */
static u64 (*al)[2]; static u8 *al_cpu; static u32 nal;
static volatile LONG al_dirty;
static volatile int rb_loading_mem;     /* (a load writes memory: its faults are no CPU writes) */
static long long fight_saves, al_found;
static int gpu_warmup = 120, gpu_reprotect = 60;
static long al_find(u64 g) {   /* the allocation holding guest address g, or -1 */
    long lo = 0, hi = (long)nal;
    while (lo < hi) { long m = (lo + hi) / 2; if (al[m][1] <= g) lo = m + 1; else hi = m; }
    return lo < (long)nal && al[lo][0] <= g ? lo : -1;
}
/* (sm_lock held or not: a flag set once) A write by a thread other than the GPU's to [g, g + n) of the GPU's memory. */
static void al_cpu_wrote(u64 g, u64 n) {
    if (skip_gpu != 2 || rb_loading_mem || !al || gpu_rb_is_gpu_thread()) return;
    for (u64 a = g & ~0xFFFull; a < g + n; a += 0x1000) {
        long i = al_find(a);
        if (i >= 0 && !al_cpu[i]) { al_cpu[i] = 1; al_found++; InterlockedExchange(&al_dirty, 1); }
    }
}
static long gpu_gen_seen = -1;
extern volatile long nv_rb_gen;
u32 nv_rb_maps(u64 (*out)[2], u32 max);
static int rng_cmp(const void *a, const void *b) { u64 x = ((const u64 *)a)[0], y = ((const u64 *)b)[0]; return (x > y) - (x < y); }
extern int rb_save_home_only;   /* (below: run-ahead's saves; their states keep the GPU's memory, as before) */
static u64 *sm_skip_old;
static long long skip_left;   /* (pages that left the left-out set: copied into the shadow then) */
static void gpu_set_refresh(int to_shadow) {
    static int skip_env = -1;
    if (skip_env < 0) {
        const char *e = getenv("SSBU_RB_SKIP_GPU"), *w = getenv("SSBU_RB_GPU_WARMUP"), *r = getenv("SSBU_RB_GPU_REPROTECT");
        skip_env = e && (*e == '1' || *e == '2') ? *e - '0' : 0;
        if (w && *w) gpu_warmup = atoi(w);
        if (r && atoi(r) > 0) gpu_reprotect = atoi(r);
    }
    int want = rb_save_home_only ? 0 : skip_env;
    if (want != skip_gpu) { skip_gpu = want; gpu_gen_seen = -1; }
    if (!to_shadow && gpu_rng) return;   /* (a load: the set as the last save left it) */
    int warm_now = skip_gpu == 2 && sm_on && fight_saves == gpu_warmup;
    static long map_gen_seen = -1;
    if (gpu_gen_seen == nv_rb_gen && gpu_rng && !al_dirty && !warm_now && map_gen_seen == rb_map_gen) return;
    InterlockedExchange(&al_dirty, 0);
    gpu_gen_seen = nv_rb_gen;
    map_gen_seen = rb_map_gen;
    if (sm_skip && to_shadow) {
        if (!sm_skip_old) sm_skip_old = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (sm_skip_old) memcpy(sm_skip_old, sm_skip, SM_PAGES / 8);
    }
    static u64 (*tmp)[2];
    if (!tmp) tmp = malloc(sizeof *tmp * 65536);
    if (!gpu_rng) gpu_rng = malloc(sizeof *gpu_rng * 65536);
    if (!sm_gpu) sm_gpu = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!sm_skip) sm_skip = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!tmp || !gpu_rng || !sm_gpu || !sm_skip) { skip_gpu = 0; return; }
    u32 n = nv_rb_maps(tmp, 65536);
    qsort(tmp, n, sizeof *tmp, rng_cmp);
    {   /* (the allocations one by one, their flags carried over by address) */
        u64 (*na)[2] = malloc(sizeof *na * (n ? n : 1)); u8 *nc = calloc(n ? n : 1, 1);
        if (na && nc) {
            for (u32 i = 0; i < n; i++) {
                na[i][0] = tmp[i][0] & ~0xFFFull; na[i][1] = (tmp[i][0] + tmp[i][1] + 0xFFF) & ~0xFFFull;
                long j = al ? al_find(na[i][0]) : -1;
                nc[i] = j >= 0 && al[j][0] == na[i][0] ? al_cpu[j] : 0;
            }
            AcquireSRWLockExclusive(&sm_lock);   /* (sm_fault reads them) */
            u64 (*oa)[2] = al; u8 *oc = al_cpu;
            al = na; al_cpu = nc; nal = n;
            ReleaseSRWLockExclusive(&sm_lock);
            free(oa); free(oc);
        } else { free(na); free(nc); }
    }
    ngpu_rng = 0;
    for (u32 i = 0; i < n; i++) {
        u64 lo = tmp[i][0] & ~0xFFFull, hi = (tmp[i][0] + tmp[i][1] + 0xFFF) & ~0xFFFull;
        if (ngpu_rng && lo <= gpu_rng[ngpu_rng - 1][1]) { if (hi > gpu_rng[ngpu_rng - 1][1]) gpu_rng[ngpu_rng - 1][1] = hi; continue; }
        gpu_rng[ngpu_rng][0] = lo; gpu_rng[ngpu_rng][1] = hi; ngpu_rng++;
    }
    memset(sm_gpu, 0, SM_PAGES / 8);
    for (u32 i = 0; i < ngpu_rng; i++)
        for (u64 g = gpu_rng[i][0]; g < gpu_rng[i][1]; g += 0x1000) {
            u8 *p = (u8 *)G2V(g);
            if (sm_alias(p)) { u64 a = sm_ap(p); sm_gpu[a >> 6] |= 1ull << (a & 63); }
        }
    /* SSBU_RB_SKIP=<lo>-<hi>[,...]: guest ranges of the alias area left out too (hex; the state map's experiments) */
    memset(sm_skip, 0, SM_PAGES / 8);
    if (skip_gpu > 0) {
        if (!sm_gpuw) sm_gpuw = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (skip_gpu == 1) for (u64 i = 0; i < SM_PAGES / 64; i++) sm_skip[i] = sm_gpu[i] & ~(sm_gpuw ? sm_gpuw[i] : 0);
        else if (fight_saves >= gpu_warmup)
            for (u32 i = 0; i < nal; i++) {
                if (al_cpu[i]) continue;
                for (u64 g = al[i][0]; g < al[i][1]; g += 0x1000) {
                    u8 *p = (u8 *)G2V(g);
                    if (!sm_alias(p)) continue;
                    u64 a = sm_ap(p);
                    if (!(sm_gpuw && sm_bit(sm_gpuw, a))) sm_skip[a >> 6] |= 1ull << (a & 63);
                }
            }
    }
    const char *r = getenv("SSBU_RB_SKIP");
    while (r && *r) {
        char *e;
        u64 lo = strtoull(r, &e, 16), hi = *e == '-' ? strtoull(e + 1, &e, 16) : lo;
        for (u64 g = lo & ~0xFFFull; g < hi; g += 0x1000) {
            u8 *p = (u8 *)G2V(g);
            if (sm_alias(p)) { u64 a = sm_ap(p); sm_skip[a >> 6] |= 1ull << (a & 63); }
        }
        r = *e == ',' ? e + 1 : NULL;
    }
    /* the allocations of the sites left out (hle_rb_map.c): their live blocks' whole pages */
    static u64 map_pages;
    if (rb_map_active()) map_pages = rb_map_skip_pages(sm_skip);
    /* pages no longer left out: the shadow takes them now (the older states keep what it had: stale, once) */
    if (sm_skip_old && to_shadow && sm_on)
        for (u64 w = 0; w < SM_PAGES / 64; w++) {
            u64 leave = sm_skip_old[w] & ~sm_skip[w];
            sm_skip_old[w] = 0;
            for (; leave; leave &= leave - 1) {
                unsigned long z;
                _BitScanForward64(&z, leave);
                u8 *p = G2V(ALIAS_BASE + (((w << 6) + z) << 12));
                Chunk *c = chunk_of(p, 0);
                if (!c || !is_present(c, (u32)((p - c->base) >> 12))) continue;
                undo_push(c, (u32)((p - c->base) >> 12), p, U_CONTENT);
                memcpy(shadow_page(c, p), p, 0x1000);
                ph_forget(p);
                skip_left++;
            }
        }
    static int told;
    if (!told && rb_map_active()) fprintf(stderr, "[rb] state map: left out: the presentation sites' allocations (%llu pages now)\n", (unsigned long long)map_pages);
    if (!told++ && (skip_gpu > 0 || getenv("SSBU_RB_SKIP"))) fprintf(stderr, "[rb] state map: left out: %s%s%s\n", skip_gpu > 0 ? "GPU memory (nvmap allocations) " : "",
                                                                 getenv("SSBU_RB_SKIP") ? "ranges " : "", getenv("SSBU_RB_SKIP") ? getenv("SSBU_RB_SKIP") : "");
}
static int is_gpu_page(const void *p) {
    if (sm_alias(p)) return sm_gpu && sm_bit(sm_gpu, sm_ap(p));
    u64 lo = 0, hi = ngpu_rng;
    while (lo < hi) { u64 m = (lo + hi) / 2; if ((u64)(uintptr_t)G2H(gpu_rng[m][1]) <= (u64)(uintptr_t)p) lo = m + 1; else hi = m; }
    return lo < ngpu_rng && (u64)(uintptr_t)G2H(gpu_rng[lo][0]) <= (u64)(uintptr_t)p;
}
static u64 gpu_word(u64 i) { return sm_gpu ? sm_gpu[i] : 0; }   /* (a word of sm_gpu) */
static u64 skip_word(u64 i) { return sm_skip ? sm_skip[i] : 0; }
static int is_skip_page(const void *p) {
    if (!sm_on) return 0;   /* (outside a fight every page is in) */
    if (sm_alias(p)) return sm_skip && sm_bit(sm_skip, sm_ap(p));
    return skip_gpu > 0 && is_gpu_page(p);
}
int rb_left_out(u64 g) { return is_skip_page(G2H(g)); }   /* (diagnostic: a guest page left out of the states now) */
/* (a save's sync, the GPU's memory left out) The pages of the semaphores the GPU released since the last look
 * (gpu_rb_semaphore) are kept in from now on: the game waits on what the GPU writes there (NVN's fences and the
 * command memory's tracking; the uploads' and constant buffers' pages, which the GPU writes too, stay out), and with those pages left out a load put the game's side back and not theirs - the main
 * thread spun for good in the SDK (two fights). A page taken in is copied into the shadow now (its undo entry holds
 * what the shadow had: stale for the older states, once). */
static void gpu_written_in(void) {
    u64 to = gpu_rb_sema_count();
    if (skip_gpu <= 0 || !sm_gpuw || !sm_skip) { gpuw_cursor = to; return; }
    if (to - gpuw_cursor > 4096) gpuw_cursor = to - 4096;   /* (older entries overwritten in the log) */
    for (u64 i = gpuw_cursor; i < to; i++) {
        u64 lo = gpu_rb_sema_at(i), hi = lo + 0x1000;
        if (!lo) continue;
        for (u64 g = lo; g < hi; g += 0x1000) {
            u8 *p = (u8 *)G2V(g);
            if (!sm_alias(p)) continue;
            u64 a = sm_ap(p);
            if (sm_bit(sm_gpuw, a)) continue;
            sm_gpuw[a >> 6] |= 1ull << (a & 63);
            if (!sm_bit(sm_skip, a)) continue;
            sm_skip[a >> 6] &= ~(1ull << (a & 63));
            Chunk *c = chunk_of(p, 0);
            if (!c || !is_present(c, (u32)((p - c->base) >> 12))) continue;
            AcquireSRWLockExclusive(&sm_lock);
            if (sm_cold && sm_bit(sm_cold, a)) sm_open_locked(a, a + 1); else if (sm_hot) sm_hot[a >> 6] |= 1ull << (a & 63);
            ReleaseSRWLockExclusive(&sm_lock);
            undo_push(c, (u32)((p - c->base) >> 12), p, U_CONTENT);
            memcpy(shadow_page(c, p), p, 0x1000);
            ph_forget(p);
        }
    }
    gpuw_cursor = to;
}
/* (SSBU_RB_SKIP_GPU=2, the end of a save: the GPU idle, every guest thread held, memory the shadow's for every page
 * kept in) The pages of the allocations no CPU write was seen in, opened since (by the GPU's writes), read-only again:
 * a CPU write to them faults, and their allocation is kept in from then on. */
static long long gpu_reprotected;
static void gpu_reprotect_now(void) {
    if (skip_gpu != 2 || !sm_on || !al || !sm_cold) return;
    AcquireSRWLockExclusive(&sm_lock);
    for (u32 i = 0; i < nal; i++) {
        if (al_cpu[i]) continue;
        for (u64 g = al[i][0]; g < al[i][1];) {
            u8 *p = (u8 *)G2V(g);
            if (!sm_alias(p)) { g += 0x1000; continue; }
            u64 a = sm_ap(p);
            Chunk *c = chunk_of(p, 0);
            int ok = sm_bit(sm_hot, a) && !(sm_gpuw && sm_bit(sm_gpuw, a)) && c && is_present(c, (u32)((p - c->base) >> 12));
            if (!ok) { g += 0x1000; continue; }
            u64 e = g;
            while (e < al[i][1]) {
                u8 *q = (u8 *)G2V(e);
                if (!sm_alias(q)) break;
                u64 b = sm_ap(q);
                Chunk *d = chunk_of(q, 0);
                if (!(sm_bit(sm_hot, b) && !(sm_gpuw && sm_bit(sm_gpuw, b)) && d && is_present(d, (u32)((q - d->base) >> 12)))) break;
                sm_hot[b >> 6] &= ~(1ull << (b & 63)); sm_steady[b >> 6] &= ~(1ull << (b & 63)); sm_cold[b >> 6] |= 1ull << (b & 63);
                e += 0x1000;
            }
            sm_protect(p, e - g, PAGE_READONLY);
            gpu_reprotected += (e - g) >> 12;
            g = e;
        }
    }
    ReleaseSRWLockExclusive(&sm_lock);
}
/* SSBU_RB_SM_CMP (ON by default since v0.5.0, round 7: six stages, the tick with a rollback 10.9 -> 9.9 ms with
 * SSBU_RB_PHASH=2 and SSBU_RB_SM_COOL_GPU, a save's memory part 5.35 -> 3.8 ms, a load's 3.7 -> 2.6, and the frames between saves faster - no
 * write watch bit is reset, so the frame's first write to a page no longer goes through the system; =0: the write watch
 * asked, as before. It was experimental and off: tried only with the GPU's memory left out, where a save cost about the
 * same as asking; the hang seen then was SSBU_RB_SKIP_GPU's):
 * the fight's hot pages are never asked about (the write watch's ~80 calls a save, 2-3 ms, one after
 * the other in the system): every hot page is compared with the shadow at each save and load, as the steady ones were,
 * and a hot page found unchanged at SSBU_RB_SM_COLD saves in a row (default 30) is made read-only again (cold) at the
 * end of the save, every thread held and the page the shadow's own: a write to it faults it hot again. So the pages
 * compared are those written lately: the fight's state, as the game writes it, and what the frame writes besides. */
static int sm_cmp = -1, sm_cold_after = SM_COLD_DEF;
/* (round 7) SSBU_RB_SM_COOL_GPU (on by default; =0: off): the GPU's own pages are made cold again too (they never were: a fight's
 * 2700 to 9600 hot pages of GPU memory stayed compared at every save and load, though under half are written each
 * save). Its thread's write to a cold page faults it hot as any thread's, and is in its log as before. */
static int sm_cool_gpu;
/* (sm_cooled, sm_cool_back - above, with SSBU_RB_SM_COOL, which runs only with SSBU_RB_SM_CMP=0: here, pages made cold again;
 * pages found changed once read-only, left hot) */
static u64 cmp_word(u64 i) { return (sm_cmp > 0 ? sm_hot[i] : sm_steady[i]) & ~skip_word(i); }
/* SSBU_RB_COOL_HASH=1 (OpenSmash runtime round 5, default off): the cooling's check of a page made read-only (round 7, below) by
 * its hash when this save's comparison left the shadow's hash confirmed (SSBU_RB_PHASH: ph_tag == ph_seq) - the page alone read,
 * not it and its shadow copy; else byte for byte as before. */
static int cool_hash = -1;
static void sm_cool(void) {
    if (cool_hash < 0) { const char *e = getenv("SSBU_RB_COOL_HASH"); cool_hash = !(e && *e == '0'); }   /* (test/os-opt: on by default) */
    AcquireSRWLockExclusive(&sm_lock);
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base);
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            u64 wi = (b >> 6) + w, cool = 0;
            for (u64 bits = cmp_word(wi) & ~(sm_cool_gpu ? 0 : gpu_word(wi)); bits; bits &= bits - 1) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                u64 a = (wi << 6) + z;
                if (!sm_same[a]) { sm_streak[a] = 0; if (sm_near) sm_near[wi] &= ~(1ull << z); continue; }
                int after = sm_near && (sm_near[wi] >> z & 1) ? sm_cold_near : sm_cold_after;   /* (SSBU_RB_SM_COLD_NEAR) */
                if (++sm_streak[a] >= after && is_present(c, w * 64 + z)) cool |= 1ull << z;
            }
#if SM_HP > 1
            if (cool) {   /* (whole host pages only: each present page of them, or neither) */
                u64 out = 0;
                for (u32 k = 0; k < 64; k++) if (!((cool | sm_cold[wi]) >> k & 1) && is_present(c, w * 64 + k)) out |= 0xFull << (k & ~3u);
                cool &= ~out;
            }
#endif
            while (cool) {   /* (runs of a word at a time) */
                unsigned long z;
                _BitScanForward64(&z, cool);
                u32 e = z;
                while (e < 64 && (cool >> e & 1)) e++;
                double tq = now_ms();
                sm_protect(c->base + ((u64)(w * 64 + z) << 12), (u64)(e - z) << 12, PAGE_READONLY);
                double tc = now_ms();
                mstat.tx[3] += tc - tq; mstat.cool_prot++;
                u64 m = (e == 64 ? ~0ull : (1ull << e) - 1) & ~((1ull << z) - 1), all = m;
                /* (round 7) read-only now: compared once more, byte for byte. A host thread (not held by the save) that wrote
                 * the page between the save's comparison and here would leave a cold page that is not the shadow's, and
                 * nothing would look at it again until its next write; such a page stays hot. */
                for (u32 k = z; k < e; k++) {
                    u8 *cur = c->base + ((u64)(w * 64 + k) << 12);
                    mstat.cool_cmp++;
                    u64 ap = (wi << 6) + k;
                    if (cool_hash > 0 && ph_on > 0 && ph_ok[ap >> (CH_SHIFT - 12)] && ph_tag[ap] == ph_seq) { if (page_hash(cur) == ph_hash[ap]) continue; }
                    else if (!memcmp(cur, shadow_page(c, cur), 0x1000)) continue;
                    sm_protect(cur, 0x1000, PAGE_READWRITE);
#if SM_HP > 1
                    u64 hp = 0xFull << (k & ~3u);   /* (its host page with it) */
                    sm_hot[wi] |= sm_cold[wi] & hp; sm_cold[wi] &= ~hp;
                    m &= ~hp;
#endif
                    m &= ~(1ull << k); sm_cool_back++;
                }
                mstat.tx[4] += now_ms() - tc;
                mstat.cooled += (u64)__popcnt64(m);
                sm_hot[wi] &= ~m; sm_steady[wi] &= ~m; sm_cold[wi] |= m;
                if (sm_near) sm_near[wi] &= ~m;
                for (u32 k = z; k < e; k++) sm_streak[(wi << 6) + k] = 0;
                sm_cooled += (u64)__popcnt64(m);
                cool &= ~all;
            }
        }
    }
    ReleaseSRWLockExclusive(&sm_lock);
}
static u64 sm_steady_count(u64 a, u64 b) {
    u64 n = 0;
    for (u64 i = a; i < b;) {
        if (!(i & 63) && i + 64 <= b) { n += (u64)__popcnt64(sm_steady[i >> 6]); i += 64; continue; }
        n += sm_steady[i >> 6] >> (i & 63) & 1;
        i++;
    }
    return n;
}
/* SSBU_RB_SM_PAR (default 1): a save's runs asked on the copy threads too, under the renderer's lock taken once (as
 * SSBU_RB_STAMPS=3 does for the whole area): the ~85 runs of a fight's save cost two system calls each, some 3-5 ms
 * one after the other. 0: one after the other on this thread. */
static int sm_par = -1;
void watch_rb_prepare(u64 lo, u64 hi);
static void sm_run(int reset, u64 lo, u64 hi, u64 *clock, u32 *calls) {
    if (sm_par) {   /* (a save's and a load's runs alike, asked on the copy threads too: sm_ask) */
        if (nscan == scan_cap) scan_ranges = realloc(scan_ranges, sizeof *scan_ranges * (scan_cap = scan_cap ? scan_cap * 2 : 256));
        scan_ranges[nscan][0] = ALIAS_BASE + (lo << 12); scan_ranges[nscan][1] = ALIAS_BASE + (hi << 12);
        nscan++;
    }
    else if (reset) *clock = watch_rb_take(ALIAS_BASE + (lo << 12), ALIAS_BASE + (hi << 12));
    else watch_rb_dirty(ALIAS_BASE + (lo << 12), ALIAS_BASE + (hi << 12), sm_dirty);
    (*calls)++; mstat.span += hi - lo;
}
static void sm_ask(int reset, u64 *clock, u32 *calls) {
    u64 lo = 0, hi = 0;
    if (sm_par < 0) { const char *e = getenv("SSBU_RB_SM_PAR"); sm_par = !(e && *e == '0'); }
    if (sm_cmp > 0) { if (reset) { *clock = watch_rb_begin(); watch_rb_end(); } mstat.calls = 0; return; }   /* (nothing asked: SSBU_RB_SM_CMP) */
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base);
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            u64 bits = sm_hot[(b >> 6) + w] & ~sm_steady[(b >> 6) + w];
            mstat.g_hot += (u64)__popcnt64(bits & gpu_word((b >> 6) + w));
            bits &= ~skip_word((b >> 6) + w);
            while (bits) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                u64 pg = b + w * 64 + z;
                bits &= bits - 1;
                mstat.hot++;
                if (hi) {
                    /* (merged when cheaper than another call; in units of a page of the range) */
                    u64 gap = pg - hi;
                    int merge = gap < (reset ? SM_GAP : SM_QGAP) && gap + (reset && sm_split ? SM_STEADY_COST * sm_steady_count(hi, pg) : 0) < SM_CALL_COST;
                    if (merge) { hi = pg + 1; continue; }
                    sm_run(reset, lo, hi, clock, calls);
                }
                lo = pg; hi = pg + 1;
            }
        }
    }
    if (hi) sm_run(reset, lo, hi, clock, calls);
    if (reset && sm_par && nscan) {
        for (u32 j = 0; j < nscan; j++) watch_rb_prepare(scan_ranges[j][0], scan_ranges[j][1]);   /* (no chunk made on two threads at once) */
        scan_stamp = watch_rb_begin(); scan_run(); *clock = scan_stamp; watch_rb_end();
    }
    /* (a load: its runs asked on the copy threads too, under the renderer's lock taken once, as a save's are: a load's
     * questions were one call after the other, ~2.8 ms a load over some 180,000 pages of range - r27) */
    if (!reset && sm_par && nscan) {
        watch_rb_begin(); scan_dirty = sm_dirty; scan_run(); scan_dirty = NULL; watch_rb_end();
    }
    if (reset && !*calls) { *clock = watch_rb_begin(); watch_rb_end(); }
    mstat.calls = *calls;
}

/* (a save with older states kept) The pages written since the last save, compared with the shadow before they get an
 * undo entry: one the frames wrote back as it was (a buffer filled again alike, a value set to what it held) is the
 * shadow's already - no entry, no copy. Its older state's content is the shadow's, as for a page not written at all.
 * Compared on the copy threads, with the steady pages listed before them. Measured: SSBU_RB pairs, see wr_same. */
typedef struct WPend { Chunk *c; u8 *cur; } WPend;
static WPend *wpend;
static u8 *wsame;
static u32 nwpend, wpend_cap;
static int wpend_early;   /* (SSBU_RB_COPY_EARLY: compared as they are listed, with the hot pages) */
static long long wr_same, wr_diff;   /* (written pages found unchanged / changed, every save so far) */
static void wpend_add(Chunk *c, u8 *cur) {
    if (nwpend == wpend_cap) {
        int open = js_open;
        if (open) jobs_run();   /* (wsame moves: the compares listed write there) */
        u32 cap = wpend_cap ? wpend_cap * 2 : 8192;
        WPend *w = realloc(wpend, sizeof *w * cap);
        u8 *s = w ? realloc(wsame, cap) : NULL;
        if (w) wpend = w;
        if (!s) rt_fatal("rollback: out of memory (the written pages' list)");
        wsame = s; wpend_cap = cap;
        if (open) jobs_start();
    }
    if (wpend_early) { job_add(NULL, NULL, shadow_page(c, cur), cur, NO_SLOT); jobs[njobs - 1].same = &wsame[nwpend]; jobs[njobs - 1].cmp_only = 1; }
    wpend[nwpend++] = (WPend){c, cur};
}
/* The compare, then a copy with its undo entry for each page that changed: the pages found unchanged. */
static u32 wpend_run(int compared) {
    if (!compared) {
        for (u32 i = 0; i < nwpend; i++) {
            job_add(NULL, NULL, shadow_page(wpend[i].c, wpend[i].cur), wpend[i].cur, NO_SLOT);
            jobs[njobs - 1].same = &wsame[i];
            jobs[njobs - 1].cmp_only = 1;
        }
        jobs_run();   /* (with the jobs listed before them: other pages) */
    }
    u32 same = 0;
    for (u32 i = 0; i < nwpend; i++) {
        if (wsame[i]) { same++; continue; }
        Chunk *c = wpend[i].c;
        u8 *cur = wpend[i].cur, *sh = shadow_page(c, cur);
        job_add(NULL, sh, sh, cur, undo_reserve(c, (u32)((cur - c->base) >> 12), cur, U_CONTENT));
    }
    wr_same += same; wr_diff += nwpend - same;
    nwpend = 0;
    return same;
}

/* (SSBU_RB_MAP_CENSUS, a save's sync before the streaks) Every hot alias page with what this save found: steady, and
 * written (a steady page found changed, another the write watch reported). */
static void census_pages(void) {
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base);
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            u64 wi = (b >> 6) + w;
            for (u64 bits = sm_hot[wi]; bits; bits &= bits - 1) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                u64 a = (wi << 6) + z, m = 1ull << z;
                int sk = (skip_word(wi) & m) != 0;   /* (left out: never compared, its sm_same stale) */
                int st = !sk && (sm_cmp > 0 || (sm_steady[wi] & m) != 0);   /* (SSBU_RB_SM_CMP, the default: every hot page compared) */
                rb_map_census_page(a, st, !sk && (st ? !sm_same[a] : (sm_wr[wi] & m) != 0), (gpu_word(wi) & m) != 0, sk);
            }
        }
    }
}

#ifdef SSBU_STORE_MARKS
/* (SSBU_RB_MARKS_CHECK=1, a test) The write watch as the judge: every page it says was written since the last save or load had a
 * mark; and every open page's bytes are the shadow's now, but for what is marked again already (a thread that is not held). */
static void mk_verify(void) {
    static u32 told, told2;
    u64 lo = 0, hi = 0;
    for (u32 i = 0; i < nchunks; i++)
        if (chunk_map[chunk_ids[i]]->kind == K_ALIAS) { if (!lo) lo = (u64)chunk_ids[i] << CH_SHIFT; hi = ((u64)chunk_ids[i] + 1) << CH_SHIFT; }
    if (!lo) return;
    u64 now = watch_rb_take(lo, hi);
    mk_chk_saves++;
    if (mk_seen)
        for (u64 p = watch_rb_next(lo, hi, mk_seen); p < hi; p = watch_rb_next(p + 0x1000, hi, mk_seen)) {
            u64 a = (p - ALIAS_BASE) >> 12;
            Chunk *c = chunk_of(G2V(p), 0);
            if (!(cmp_word(a >> 6) >> (a & 63) & 1) || !c || !is_present(c, (u32)((p >> 12) & (CH_PAGES - 1)))) continue;
            mk_chk_written++;
            if (sm_bit(mk_stack, a)) { mk_chk_stack++; continue; }
#ifdef __APPLE__
            /* macOS reports 16 KiB host pages as four 4 KiB subpages: only an entire 16 KiB group with
             * no mark is flagged here; a single unmarked write sharing a 16 KiB page with a marked one
             * is still caught by the byte-for-byte shadow comparison below. */
            {
                u64 g0 = a & ~3ull;
                int any = 0;
                for (u64 s = 0; s < 4; s++)
                    if (g0 + s < SM_PAGES && (mk_had[g0 + s] == mk_gen || mk_marked(g0 + s) || sm_bit(mk_stack, g0 + s))) any = 1;
                if (any) continue;
            }
#else
            if (mk_had[a] == mk_gen || mk_marked(a)) continue;
#endif
#ifdef __linux__
            if (watch_wrote(p) <= mk_seen) { mk_chk_told++; continue; }   /* (only counted as written, for the renderer: linux/gpu_apart.inc's end) */
#endif
            mk_chk_unmarked++;
            if (told++ < 60) fprintf(stderr, "[rb] marks check: page %#llx written without a mark%s\n", p, sm_gpu && sm_bit(sm_gpu, a) ? " (the GPU's memory)" : "");
        }
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base);
        for (u32 w = 0; w < CH_PAGES / 64; w++)
            for (u64 bits = cmp_word((b >> 6) + w); bits; bits &= bits - 1) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                u32 k = w * 64 + z;
                if (!is_present(c, k)) continue;
                u8 *cur = c->base + ((u64)k << 12), *sh = shadow_page(c, cur);
                if (!memcmp(cur, sh, 0x1000) || mk_marked(b + k)) continue;
                mk_chk_bad++;
                if (told2++ < 60) {
                    u32 o = 0; while (o < 0x1000 && *(u64 *)(cur + o) == *(u64 *)(sh + o)) o += 8;
                    fprintf(stderr, "[rb] marks check: %#llx is not the shadow's (%016llx, there %016llx)%s\n", H2G(cur) + o, *(u64 *)(cur + (o & 0xFF8)), *(u64 *)(sh + (o & 0xFF8)),
                            sm_gpu && sm_bit(sm_gpu, b + k) ? " (the GPU's memory)" : "");
                }
                memcpy(sh, cur, 0x1000);   /* (told once) */
            }
    }
    mk_seen = now;
}
static void mk_after_load(void) {   /* (a load writes memory itself: the watch from here) */
    if (!mk_on || !mk_check) return;
    u64 lo = 0, hi = 0;
    for (u32 i = 0; i < nchunks; i++)
        if (chunk_map[chunk_ids[i]]->kind == K_ALIAS) { if (!lo) lo = (u64)chunk_ids[i] << CH_SHIFT; hi = ((u64)chunk_ids[i] + 1) << CH_SHIFT; }
    if (lo) mk_seen = watch_rb_take(lo, hi);
}
static void lk_say(void), wk_say(void);
static void mk_say(void) {   /* (since the fight's start; every 500 saves, 100 with the check, and at its end) */
    if (!mk_saves) return;
    double n = (double)mk_saves;
    fprintf(stderr, "[rb] store marks: %lld saves; a save: %.0f pages with marks, %.0f blocks looked at, %.0f changed\n", mk_saves, (double)mk_pages / n, (double)mk_blocks / n, (double)mk_changed / n);
    if (rt_fiber_no_stack) fprintf(stderr, "[rb] store marks: %ld fibers' stacks not found: their pages go by the marks, which stores to a stack do not set\n", rt_fiber_no_stack);
    if (mk_chk_saves) fprintf(stderr, "[rb] marks check: %lld saves, %lld written pages seen by the write watch (%lld of them fiber stacks), %lld without a mark; %lld pages not the shadow's\n",
                              mk_chk_saves, mk_chk_written, mk_chk_stack, mk_chk_unmarked, mk_chk_bad);
#ifdef __linux__
    if (mk_chk_told) fprintf(stderr, "[rb] marks check: %lld of those pages had no mark and no write either: counted as written when a frame drawn apart ended\n", mk_chk_told);
#endif
    lk_say();
    wk_say();
}
static void mk_report(void) {
    mk_say();
    mk_saves = mk_pages = mk_blocks = mk_changed = mk_chk_saves = mk_chk_written = mk_chk_stack = mk_chk_unmarked = mk_chk_bad = mk_chk_told = 0;
    mk_seen = 0;
}
#endif
/* ---- the sync ---- */
#ifdef SSBU_STORE_MARKS
static int lk_stays;   /* (hle_rb_look.h) this save's record keeps what the looks put there */
static u32 lk_epoch;
static Undo *lk_undo;
#define LK_STAYS lk_stays
#else
#define LK_STAYS 0
#endif
static int ld_marks;   /* (SSBU_RB_LOAD_MERGE: the older states' pages are listed already, their marks on: undo_put_list) */
/* (a page of which the older states' records write some blocks: the others copied alone. Only with store marks are there such) */
static void job_rest(CopyJob *q, u32 got) { q->same = NULL; q->mk = ~got & UNDO_ALL; q->hdir = 1; }
/* A page written since the last sync, where present then and now: listed (1). */
static int sync_page(Chunk *c, u8 *cur, int to_shadow) {
    u32 k = (u32)((cur - c->base) >> 12);
    u32 got = !to_shadow && ld_marks ? put_got(c, k) : 0;
    if (!is_present(c, k) || got == UNDO_ALL) return 0;
    u8 *sh = shadow_page(c, cur);
    int gp = is_gpu_page(cur);
    if (to_shadow && undo_to) wpend_add(c, cur);
    else if (to_shadow) job_add(NULL, sh, sh, cur, NO_SLOT);
    else if (ld_defer && gp) { djob_add(cur, sh, NULL); if (got) job_rest(&djobs[ndjobs - 1], got); }
    else { job_add(NULL, NULL, cur, sh, NO_SLOT); if (got) job_rest(&jobs[njobs - 1], got); }
    if (gp) mstat.g_copied++;
    return 1;
}
/* A chunk outside the alias area: its written pages by its write watch, or by comparing it. The pages listed. */
static u64 sync_other(Chunk *c, int to_shadow) {
    static void *pages[CH_PAGES];
    u64 n = 0;
    if (c->kind == K_WATCHED) {
        /* (by the runs of present pages: a call may not span two reservations; split where it fails) */
        for (u32 k = 0; k < CH_PAGES;) {
            if (!is_present(c, k)) { k++; continue; }
            u32 e = k;
            while (e < CH_PAGES && is_present(c, e)) e++;
            u8 *lo = c->base + ((u64)k << 12), *hi = c->base + ((u64)e << 12);
            while (lo < hi) {
                u8 *part = hi;
                ULONG_PTR count = CH_PAGES; ULONG gran;
                DWORD wf = to_shadow || !sm_on ? WRITE_WATCH_FLAG_RESET : 0;   /* (the state map on: a load only asks, as for the alias area) */
                if (GetWriteWatch(wf, lo, (SIZE_T)(hi - lo), pages, &count, &gran) != 0) {
                    MEMORY_BASIC_INFORMATION m;
                    if (!VirtualQuery(lo, &m, sizeof m)) break;
                    part = (u8 *)m.BaseAddress + m.RegionSize;
                    if (part > hi) part = hi;
                    count = CH_PAGES;
                    if (GetWriteWatch(wf, lo, (SIZE_T)(part - lo), pages, &count, &gran) != 0) count = 0;
                }
                for (ULONG_PTR q = 0; q < count; q++) { if (is_skip_page(pages[q])) continue; n += sync_page(c, pages[q], to_shadow); }
                lo = part;
            }
            k = e;
        }
    } else
        for (u32 k = 0; k < CH_PAGES; k++)
            if (is_present(c, k) && memcmp(c->base + ((u64)k << 12), c->copy + ((u64)k << 12), 0x1000)) n += sync_page(c, c->base + ((u64)k << 12), to_shadow);
    return n;
}
/* ---- more memory changes than the kernel's list holds (PR #875, qjoly) ----
 * A save comes only while pads are guessed: after a minute without a guess more than RB_CHANGES ranges have changed, and the
 * save walked all guest memory, a stop the player saw. The alias area's changes past the list are kernel.c's page bits,
 * settled here by runs, as the list's are. A change elsewhere past the list still walks everything.
 * SSBU_RB_LIST_BITS=0: everything walked, as before. */
static long long ovf_by_bits, ovf_pages, ovf_walks;   /* (syncs settled so, their pages, and the whole walks left) */
static int ovf_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_LIST_BITS"); on = !(e && *e == '0'); }
    return on;
}
static void settle_overflow(int to_shadow) {
    ovf_by_bits++;
    for (u32 w = 0; w < (ALIAS_SIZE >> 21) / 64; w++)
        for (u64 bits = (u64)rb_mem_ovf_chunks[w]; bits; bits &= bits - 1) {
            unsigned long z;
            _BitScanForward64(&z, bits);
            u64 p = (((u64)w << 6) + z) << 9, end = p + CH_PAGES;
            while (p < end) {
                if (!(rb_mem_ovf[p >> 6] >> (p & 63) & 1)) { p++; continue; }
                u64 q = p;
                while (q < end && (rb_mem_ovf[q >> 6] >> (q & 63) & 1)) q++;
                settle_range(G2V(ALIAS_BASE + (p << 12)), G2V(ALIAS_BASE + (q << 12)), to_shadow);
                ovf_pages += (long long)(q - p);
                p = q;
            }
        }
}
/* The changes are taken: list and bits empty (every guest thread is held). */
static void mem_changes_clear(void) {
    if (rb_mem_nchanged > RB_CHANGES)
        for (u32 w = 0; w < (ALIAS_SIZE >> 21) / 64; w++) {
            for (u64 bits = (u64)rb_mem_ovf_chunks[w]; bits; bits &= bits - 1) {
                unsigned long z;
                _BitScanForward64(&z, bits);
                memset((void *)&rb_mem_ovf[(((u64)w << 6) + z) << 3], 0, CH_PAGES / 8);
            }
            rb_mem_ovf_chunks[w] = 0;
        }
    rb_mem_wide = 0;
    rb_mem_nchanged = 0;
}

static u64 undo_entries(int age);
/* What a load puts back besides guest memory and the threads' stacks. With store marks a copy thread can do it beside the memory
 * (SSBU_RB_LOAD_HOST; 0: after it, as before). The idea is AlephZeroChill's, from osu-dragoon (runtime/hle_rb_state.c HostLoad, GPL-3.0).
 * Only when no page came or went since the state (what gives pages back asks the kernel's map of now) and when the GPU's queue is done:
 * its thread signals the kernel's events, and what it signals for the frame before must not reach the state put back. */
typedef struct HostLoad { const struct Slot *s; const u64 *live; u32 nlive, skipped; double t[3]; } HostLoad;   /* t: the kernel, files and map, fibers (ms) */
static void host_load(HostLoad *h);
static HostLoad *ld_host_of;
static int ld_host;   /* (this load's) 1: a copy thread may do it; 2: one does */
#ifdef SSBU_STORE_MARKS
#include "hle_rb_walk.h"
#endif
/* Brings memory and the shadow together: to_shadow (a save) copies memory into the shadow, else (a
 * load) the shadow into memory. The write watches then start again from here. */
static void sync(int to_shadow) {
    static u64 guest[16384][2];
    u64 n = 0, clock = 0;
    double t = now_ms();
    mstat.whole = 0; mstat.whole_pages = 0; mstat.hot = mstat.calls = mstat.steady = mstat.span = 0;
    mstat.g_hot = mstat.g_steady = mstat.g_copied = 0;
    memset(mstat.tx, 0, sizeof mstat.tx); mstat.cooled = mstat.cool_cmp = mstat.cool_prot = 0;
    if (ph_init()) ph_seq++;
    put_flags(0);
    if (sm_cmp < 0) {
        const char *e = getenv("SSBU_RB_SM_CMP"), *k = getenv("SSBU_RB_SM_COLD");
        sm_cmp = !(e && *e == '0');   /* (on by default since v0.5.0, round 7; 0: the write watch asked, as before) */
        if (k && atoi(k) > 0) sm_cold_after = atoi(k);
        const char *g = getenv("SSBU_RB_SM_COOL_GPU");
        sm_cool_gpu = !(g && *g == '0');   /* (on by default since v0.5.0, round 7) */
    }
#ifdef SSBU_STORE_MARKS
    mk_on = mk_use() && sm_cmp > 0;
    mk_last_page = ~0ull;
    if (mk_check && !++mk_gen) { memset(mk_had, 0, SM_PAGES); mk_gen = 1; }
#endif
#ifdef SSBU_STORE_MARKS
    if (to_shadow && rt_held_any) { rt_held_any = 0; memset(rt_held, 0, sizeof rt_held); }
    int lk = to_shadow && lk_stays;   /* (hle_rb_look.h: the record has entries already) */
    for (u32 i = 0; lk && i < nchunks; i++) { Chunk *c = chunk_map[chunk_ids[i]]; if (c->pre != lk_epoch) memset(c->pushed, 0, sizeof c->pushed); }
    if (!lk)
#endif
    if (to_shadow) for (u32 i = 0; i < nchunks; i++) memset(chunk_map[chunk_ids[i]]->pushed, 0, sizeof chunk_map[chunk_ids[i]]->pushed);
    if (to_shadow && sm_on) fight_saves++;
    gpu_set_refresh(to_shadow);   /* (after the undo marks' reset: pages leaving the left-out set get their entries) */
    if (to_shadow && sm_on) gpu_written_in();
    mstat.tx[0] = now_ms() - t;
    /* the renderer's stamps first, for the alias area. SSBU_RB_STAMPS (measuring which is cheaper):
     * 1 a call per run of consecutive chunks, 2 one call from the first chunk to the last (the
     * holes too: the alias area is one reservation), 0 the two in turn, each timed. Default 1:
     * the stamps cost goes with the range scanned (stamps run: 1.27 ms a save against 13.6). */
    static int stamp_mode = -1, turn;
    if (stamp_mode < 0) { const char *e = getenv("SSBU_RB_STAMPS"); stamp_mode = e && *e ? atoi(e) : 1; }   /* (measured: 2 costs ten times 1) */
    int mode = stamp_mode ? stamp_mode : (turn++ & 1) ? 3 : 1;   /* (0: 1 and 3 in turn) */
    u32 calls = 0;
    if (sm_on) {   /* the state map: the hot pages' runs only (see "the fight's state map") */
        sm_ask(to_shadow, &clock, &calls);
        mode = 4;
    } else if (mode == 2) {
        u64 lo = 0, hi = 0;
        for (u32 i = 0; i < nchunks; i++)
            if (chunk_map[chunk_ids[i]]->kind == K_ALIAS) { if (!lo) lo = (u64)chunk_ids[i] << CH_SHIFT; hi = ((u64)chunk_ids[i] + 1) << CH_SHIFT; }
        if (lo) { clock = watch_rb_take(lo, hi); calls = 1; }
    } else if (mode == 3) {
        /* the runs of consecutive alias chunks, cut to 16 chunks (32 MB) at most, asked on the copy
         * threads too, under the renderer's lock (its own questions wait: no news half stamped) */
        for (u32 i = 0; i < nchunks; i++) {
            if (chunk_map[chunk_ids[i]]->kind != K_ALIAS) continue;
            u32 j = i;
            while (j + 1 < nchunks && j - i < 15 && chunk_ids[j + 1] == chunk_ids[j] + 1 && chunk_map[chunk_ids[j + 1]]->kind == K_ALIAS) j++;
            if (nscan == scan_cap) scan_ranges = realloc(scan_ranges, sizeof *scan_ranges * (scan_cap = scan_cap ? scan_cap * 2 : 256));
            scan_ranges[nscan][0] = (u64)chunk_ids[i] << CH_SHIFT; scan_ranges[nscan][1] = ((u64)chunk_ids[j] + 1) << CH_SHIFT;
            nscan++;
            i = j;
        }
        calls = nscan;
        if (nscan) { scan_stamp = watch_rb_begin(); scan_run(); clock = scan_stamp; watch_rb_end(); }
    } else
        for (u32 i = 0; i < nchunks; i++) {
            u32 j = i;
            if (chunk_map[chunk_ids[i]]->kind != K_ALIAS) continue;
            while (j + 1 < nchunks && chunk_ids[j + 1] == chunk_ids[j] + 1 && chunk_map[chunk_ids[j + 1]]->kind == K_ALIAS) j++;
            clock = watch_rb_take((u64)chunk_ids[i] << CH_SHIFT, ((u64)chunk_ids[j] + 1) << CH_SHIFT);
            calls++;
            i = j;
        }
    mstat.t[1] = now_ms() - t;
    if (to_shadow) { stamp_ms[mode - 1] += mstat.t[1]; stamp_n[mode - 1]++; stamp_calls[mode - 1] += calls; }
    sm_seen_before = shadow_seen;   /* (the state map's start: the pages written since the last sync stay hot) */
    /* first the pages committed or decommitted since: their presence and content, whole (before the
     * written pages: a page written, then decommitted, is no longer there to copy) */
    t = now_ms();
    LONG nch = rb_mem_nchanged;
    u32 ng;
    u64 sig = kmap(guest, &ng);
    if ((nch > RB_CHANGES && (rb_mem_wide || !ovf_on())) || (sig != kmap_sig && !nch)) { ovf_walks += nch > RB_CHANGES; settle_all(to_shadow); mstat.whole = 1; undo_lost |= LK_STAYS && to_shadow; }   /* (a layout that changed unseen: the entries made ahead may be wrong) */
    else {
        if (nch > RB_CHANGES) settle_overflow(to_shadow);
        for (LONG i = 0; i < nch && i < RB_CHANGES; i++) {
            u8 *lo = G2V(rb_mem_changed[i][0] & ~0xFFFull), *hi = G2V((rb_mem_changed[i][0] + rb_mem_changed[i][1] + 0xFFF) & ~0xFFFull);
            settle_range(lo, hi, to_shadow);
        }
        kmap_sig = to_shadow ? sig : kmap_sig;
    }
    mstat.t[4] = now_ms() - t;
    /* (the state map, a save with older states kept: the steady pages compared first, so that only those that
     * changed get an undo entry: a steady page unchanged keeps the older states' content as it is) */
    int undo_cmp = sm_on && to_shadow && undo_to;
    int early = undo_cmp && early_now && sm_cmp > 0;   /* (SSBU_RB_COPY_EARLY; with SSBU_RB_SM_CMP=0, a test, written alias pages are listed after the first list: as before) */
    int walk = 0;   /* (hle_rb_walk.h) the pages of the alias area by the copy threads */
#ifdef SSBU_STORE_MARKS
    walk = mk_on && (undo_cmp || !to_shadow) && wk_on();
#endif
    t = now_ms();
#ifdef SSBU_STORE_MARKS
    if (walk && undo_cmp) { if (early) jobs_start(); wk_begin(1); }
#endif
    if (early) {
        jobs_start();
        wpend_early = 1;
        for (u32 i = 0; i < nchunks; i++) { Chunk *c = chunk_map[chunk_ids[i]]; if (c->kind != K_ALIAS) n += sync_other(c, to_shadow); }
        wpend_early = 0;
    }
#ifdef SSBU_STORE_MARKS
    if (walk && undo_cmp) { jobs_run(); n += wk_end(); }
    else
#endif
    if (undo_cmp) {
        for (u32 i = 0; i < nchunks; i++) {
            Chunk *c = chunk_map[chunk_ids[i]];
            if (c->kind != K_ALIAS) continue;
            u64 b = sm_ap(c->base);
            for (u32 w = 0; w < CH_PAGES / 64; w++)
                for (u64 bits = cmp_word((b >> 6) + w); bits; bits &= bits - 1) {
                    unsigned long z;
                    _BitScanForward64(&z, bits);
                    u32 k = w * 64 + z;
                    if (!is_present(c, k)) continue;
#ifdef SSBU_STORE_MARKS
                    if (mk_on) {   /* (only its marked blocks; without any it is the shadow's still) */
                        u32 look = mk_take(b + k);
                        if (!look) { sm_same[b + k] = 1; continue; }
                        mk_pages++; mk_blocks += __popcnt(look);
                        job_add(NULL, NULL, shadow_page(c, c->base + ((u64)k << 12)), c->base + ((u64)k << 12), NO_SLOT);
                        CopyJob *q = &jobs[njobs - 1];
                        q->same = &sm_same[b + k]; q->cmp_only = 1; q->mk = look; q->hpage = b + k;
                        continue;
                    }
#endif
                    job_add(NULL, NULL, shadow_page(c, c->base + ((u64)k << 12)), c->base + ((u64)k << 12), NO_SLOT);
                    jobs[njobs - 1].same = &sm_same[b + k];
                    jobs[njobs - 1].cmp_only = 1;
                    if (ph_gpu_ok(b + k)) ph_job(b + k, 1);
                    else if (ph_on <= 0 && sm_hash_want > 0) { jobs[njobs - 1].hpage = b + k + 1; if (sm_hv[b + k] == sm_hepoch) sm_hash_used++; else sm_hash_cmp++; }
                }
        }
        jobs_run();
    }
    mstat.t[6] = now_ms() - t;
    /* the pages written since, where present then and now */
    if (early || (!to_shadow && early_now && sm_on)) jobs_start();
#ifdef SSBU_STORE_MARKS
    if (!to_shadow && ld_marks && !(walk && wk_puts_on())) once_seen = undo_put_list(ld_marks, 2);
    if (walk && !to_shadow) wk_begin(0);
#else
    if (!to_shadow && ld_marks) once_seen = undo_put_list(ld_marks, 2);   /* (SSBU_RB_LOAD_MERGE) */
#endif
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        u8 *end = c->base + (1ull << CH_SHIFT);
        if (walk && c->kind == K_ALIAS) continue;
        t = now_ms();
        if (c->kind == K_ALIAS && sm_on) {
            u64 b = sm_ap(c->base);
            /* the steady pages: compared and copied every time, never asked about (see sm_steady) */
            for (u32 w = 0; w < CH_PAGES / 64; w++)
                for (u64 bits = cmp_word((b >> 6) + w); bits; bits &= bits - 1) {
                    unsigned long z;
                    _BitScanForward64(&z, bits);
                    u32 k = w * 64 + z;
                    if (!is_present(c, k)) continue;
#ifdef SSBU_STORE_MARKS
                    u32 look = mk_on && !undo_cmp ? mk_take(b + k) : 0;
#endif
                    u32 got = !to_shadow && ld_marks ? put_got(c, k) : 0;   /* (the blocks the older states' records write) */
#ifdef SSBU_STORE_MARKS
                    look &= ~(got | got << 16);
#endif
                    if ((uskip_now && sm_bit(sm_uskip, b + k)) || got == UNDO_ALL) { uskip_pages++; continue; }   /* (SSBU_RB_LOAD_UNDO_SKIP: the undo records write it) */
                    u8 *cur = c->base + ((u64)k << 12), *sh = shadow_page(c, cur);
                    mstat.steady++;
                    if (sm_gpu && sm_bit(sm_gpu, b + k)) mstat.g_steady++;
#ifdef SSBU_STORE_MARKS
                    if (mk_on && undo_cmp) {   /* (the changed blocks into the shadow, as they were into the record) */
                        if (sm_same[b + k] || !mk_diff[b + k]) continue;   /* (no blocks: opened by the GPU's thread since the comparison. Its marks stay, its bytes come after the save) */
                        job_add(NULL, sh, sh, cur, undo_reserve_part(c, k, cur, mk_diff[b + k]));
                        jobs[njobs - 1].mk = mk_diff[b + k]; jobs[njobs - 1].hdir = 1;
                        mk_changed += __popcnt(mk_diff[b + k]);
                        n++; if (sm_gpu && sm_bit(sm_gpu, b + k)) mstat.g_copied++;
                        continue;
                    }
                    if (mk_on) {
                        if (!look) { sm_same[b + k] = 1; continue; }
                        n++;
                        if (!to_shadow && ld_defer && sm_gpu && sm_bit(sm_gpu, b + k)) { djob_add(cur, sh, &sm_same[b + k]); djobs[ndjobs - 1].mk = look; continue; }
                        if (to_shadow) job_add(NULL, sh, sh, cur, NO_SLOT); else job_add(NULL, NULL, cur, sh, NO_SLOT);
                        jobs[njobs - 1].same = &sm_same[b + k]; jobs[njobs - 1].mk = look;
                        continue;
                    }
#endif
                    if (undo_cmp) { if (!sm_same[b + k]) { job_add(NULL, sh, sh, cur, undo_reserve(c, k, cur, U_CONTENT)); n++; if (sm_gpu && sm_bit(sm_gpu, b + k)) mstat.g_copied++; if (ph_gpu_ok(b + k)) ph_job(b + k, 1); } continue; }
                    n++;
                    if (got) {   /* (marks no longer used, with records of blocks: the others alone, for the records' own are written beside this) */
                        if (ld_defer && sm_gpu && sm_bit(sm_gpu, b + k)) { djob_add(cur, sh, NULL); job_rest(&djobs[ndjobs - 1], got); }
                        else { job_add(NULL, NULL, cur, sh, NO_SLOT); job_rest(&jobs[njobs - 1], got); }
                        continue;
                    }
                    if (!to_shadow && ld_defer && sm_gpu && sm_bit(sm_gpu, b + k)) {
                        djob_add(cur, sh, &sm_same[b + k]);
                        if (ph_on == 2) { job_add(NULL, NULL, NULL, NULL, NO_SLOT); ph_job(b + k, 0); djobs[ndjobs - 1].hx = jobs[njobs - 1].hx; djobs[ndjobs - 1].hdir = 0; njobs--; }
                        continue;
                    }   /* (after the GPU's queue: see memory_load) */
                    if (to_shadow) { job_add(NULL, sh, sh, cur, NO_SLOT); sm_hash_forget(b + k); } else job_add(NULL, NULL, cur, sh, NO_SLOT);
                    jobs[njobs - 1].same = &sm_same[b + k];
                    if (ph_gpu_ok(b + k)) ph_job(b + k, to_shadow);
                }
            for (u64 p = sm_cmp > 0 ? H2G(end) : watch_rb_next(H2G(c->base), H2G(end), shadow_seen); p < H2G(end); p = watch_rb_next(p + 0x1000, H2G(end), shadow_seen)) {
                u64 a = sm_ap(G2H(p));
                if (sm_bit(sm_steady, a) || (sm_skip && sm_bit(sm_skip, a))) continue;
                if (to_shadow) { sm_wr[a >> 6] |= 1ull << (a & 63); n += sync_page(c, G2V(p), to_shadow); }
                else sm_dirty[a >> 6] |= 1ull << (a & 63);   /* (stamped by the renderer's questions: their bits reset) */
            }
            if (!to_shadow)   /* (a load: the pages its questions found, and those stamped) */
                for (u32 w = 0; w < CH_PAGES / 64; w++) {
                    u64 *d = &sm_dirty[(b >> 6) + w];
                    for (u64 bits = *d & ~sm_steady[(b >> 6) + w] & ~skip_word((b >> 6) + w); bits; bits &= bits - 1) {
                        unsigned long z;
                        _BitScanForward64(&z, bits);
                        n += sync_page(c, c->base + ((u64)(w * 64 + z) << 12), to_shadow);
                    }
                    *d = 0;
                }
            mstat.t[2] += now_ms() - t;
        } else if (c->kind == K_ALIAS) {
            for (u64 p = watch_rb_next(H2G(c->base), H2G(end), shadow_seen); p < H2G(end); p = watch_rb_next(p + 0x1000, H2G(end), shadow_seen))
                n += sync_page(c, G2V(p), to_shadow);
            mstat.t[2] += now_ms() - t;
        } else if (!early) {
            n += sync_other(c, to_shadow);
            mstat.t[c->kind == K_WATCHED ? 3 : 5] += now_ms() - t;
        }
    }
    t = now_ms();
    if (nwpend) n -= wpend_run(early);
    mstat.tx[2] = now_ms() - t;
    t = now_ms();
    jobs_run();   /* (the copies of the pages listed above) */
#ifdef SSBU_STORE_MARKS
    if (walk && !to_shadow) n += wk_end();
#endif
    mstat.tx[1] = now_ms() - t;
    mstat.t[2] += mstat.tx[1];
    t = now_ms();
    if (sm_on && to_shadow && rb_map_census_want(fight_saves)) census_pages();
    mstat.tx[5] = now_ms() - t;
#ifdef SSBU_STORE_MARKS
    if (mk_on && to_shadow) { mk_saves++; if (mk_check) mk_verify(); if (!(mk_saves % (mk_check ? 100 : 500))) mk_say(); }
#endif
    if (sm_on && to_shadow && !mk_on) { if (sm_cmp > 0) sm_cool(); else sm_streaks(clock); }
    mstat.t[7] = now_ms() - t;
    if (clock) shadow_seen = clock;   /* (a page a load writes back is stamped later: copied again next time, the same bytes) */
    mem_changes_clear();
    mstat.pages = n + mstat.whole_pages;
}

/* SSBU_RB_CHECKLOAD: present pages that differ from the shadow, and pages whose presence differs
 * from the layout (both 0 right after a save or a load). */
#ifdef __linux__
static u64 mism_gpu;   /* (of the pages that differ, the GPU's own: SSBU_RB_CHECKLOAD=3) */
#endif
static u64 shadow_mismatches(u64 *first, u64 *layout_bad) {
    static u64 guest[16384][2];
    u32 ng;
    kmap(guest, &ng);
    qsort(guest, ng, sizeof *guest, base_cmp);
    u64 n = 0;
    *first = 0; *layout_bad = 0;
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        MEMORY_BASIC_INFORMATION m; u8 *m_end = NULL; int now = 0;
        for (u32 k = 0; k < CH_PAGES; k++) {
            u8 *p = c->base + ((u64)k << 12);
            if (p >= m_end) { if (!VirtualQuery(p, &m, sizeof m)) break; m_end = (u8 *)m.BaseAddress + m.RegionSize; now = rw_committed(&m); }
            int was = is_present(c, k);
            int there = now || ((sm_on || lazy_pages) && m.State == MEM_COMMIT && m.Protect == PAGE_READONLY && (SM_HP > 1 ? sm_alias(p) : sm_is_cold(p)));   /* (a cold page of the state map: there) */
            if (was != (there && in_guest(H2G(p), guest, ng))) {
                static u8 *run_end; static u32 told;   /* (diagnostic: the first runs of them, once) */
                if (told < 24 && p != run_end) { told++; extern int kernel_rb_region_at(u64, u64 *, u64 *); u64 rb_ = 0, rs_ = 0; int st_ = kernel_rb_region_at(H2G(p), &rb_, &rs_);
                    fprintf(stderr, "[rb] presence differs at %p: in the layout %d, committed rw %d, protect %#lx, in the guest map %d, cold %d; kernel region: state %d, %#llx + %#llx\n", (void *)p, was, now, (unsigned long)m.Protect, in_guest(H2G(p), guest, ng), sm_on ? sm_is_cold(p) : -1, st_, (unsigned long long)rb_, (unsigned long long)rs_); }
                run_end = p + 0x1000;
                (*layout_bad)++; continue;
            }
            if (was && is_skip_page(p)) continue;   /* (left out: SSBU_RB_SKIP_GPU) */
            if (was && sm_lazy && sm_alias(p) && sm_bit(sm_lazy, sm_ap(p))) {   /* (read-only since the shadow left it: the same) */
                if (m.State == MEM_COMMIT && m.Protect == PAGE_READONLY) continue;
                if (!n) *first = H2G(p);   /* (writable: it may have changed, and its copy is gone - a desync) */
                n++; continue;
            }
            if (was && memcmp(p, shadow_page(c, p), 0x1000)) { if (!n) *first = H2G(p); n++;
#ifdef __linux__
                if (is_gpu_page(p)) mism_gpu++;
#endif
            }
        }
    }
    return n;
}

static void flags_once(void) {
    if (check_after < 0) { const char *e = getenv("SSBU_RB_CHECKLOAD"); check_after = e ? atoi(e) : 0;   /* 1: after saves and loads, 2: after loads only */ }
}

/* ---- the state map: on and off (see "the fight's state map" above) ---- */
static int sm_wanted_fight;   /* (rb_state_map_fight) */
/* Right after a save's sync, every guest thread held: the pages written since the save before
 * (stamped after `before`) hot, every other present alias page cold (read-only). Then the alias
 * area asked whole once more: a page a thread not held wrote between the sync and its protection
 * is hot too. */
/* The state map's tables (once): 0 if they could not be made (the state map stays off). */
static int sm_alloc(void) {
    if (!sm_cold) {
        sm_cold = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        sm_hot = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        sm_steady = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        sm_wr = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        sm_dirty = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        sm_streak = VirtualAlloc(NULL, SM_PAGES * 2, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        sm_same = VirtualAlloc(NULL, SM_PAGES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        if (sm_hash_want < 0) { const char *e = getenv("SSBU_RB_SM_HASH"); sm_hash_want = e && *e == '1'; }   /* (off by default: see sm_hash) */
        if (sm_hash_want) {   /* (touched only where steady pages are: some MB of the 128 MB reserved) */
            sm_hash = VirtualAlloc(NULL, SM_PAGES * 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
            sm_hv = sm_hash ? VirtualAlloc(NULL, SM_PAGES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) : NULL;
            if (!sm_hv) sm_hash_want = 0;
        }
        if (!sm_cold || !sm_hot || !sm_steady || !sm_wr || !sm_dirty || !sm_streak || !sm_same) { sm_want = 0; return 0; }
        if (lazy_on()) {
            sm_unc = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
            sm_lazy = sm_unc ? VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) : NULL;
        }
        const char *gp = getenv("SSBU_RB_SM_GAP"), *sp = getenv("SSBU_RB_SM_SPLIT");
        if (gp && *gp) SM_GAP = strtoull(gp, NULL, 0);
        if (sp && *sp) sm_split = atoi(sp);
        const char *qg = getenv("SSBU_RB_SM_QGAP"), *st = getenv("SSBU_RB_SM_STEADY"), *id = getenv("SSBU_RB_SM_IDLE");
        if (qg && *qg) SM_QGAP = strtoull(qg, NULL, 0);
        const char *cc = getenv("SSBU_RB_SM_CALL"), *sc = getenv("SSBU_RB_SM_SCOST");
        if (cc && *cc) SM_CALL_COST = strtoull(cc, NULL, 0);
        if (sc && *sc) SM_STEADY_COST = strtoull(sc, NULL, 0);
        if (st && *st) SM_STEADY = atoi(st);
        if (id && *id) SM_IDLE = atoi(id);
        const char *g = getenv("SSBU_RB_SM_GROUP");
        if (g && *g) { int v = atoi(g); sm_group = v >= 1 && v <= 512 && !(v & (v - 1)) ? v : SM_GROUP_DEF; }
        const char *nr = getenv("SSBU_RB_SM_COLD_NEAR");
        sm_cold_near = !nr || !*nr ? SM_NEAR_DEF : atoi(nr) > 0 ? atoi(nr) : 0;   /* (test/os-opt: 2 by default, Linux 30; =0 off) */
        if (sm_cold_near > 250) sm_cold_near = 250;
        if (sm_cold_near) sm_near = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    }
#ifdef __APPLE__
    rt_cold_fault = sm_cold_fault;
#else
    if (!sm_veh) sm_veh = AddVectoredExceptionHandler(1, sm_fault);
#endif
    return 1;
}
static void sm_begin(u64 before) {
    double t0 = now_ms();
    fight_saves = 0;
    ph_forget_all();
    if (!sm_alloc()) return;
    u64 cold = 0, hot = 0, stale = 0;
    AcquireSRWLockExclusive(&sm_lock);
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base), end = H2G(c->base) + (1ull << CH_SHIFT);
        /* (hot marks from between the fights - shared pages opened by a write or the system - say nothing now: hot is
         * what the write watch found written since the save before. Kept, fight 2 began with 114,000 hot pages, 445 MB
         * the shadow did not share) */
        for (u32 w = 0; w < CH_PAGES / 64; w++) sm_hot[(b >> 6) + w] = 0;
        for (u64 p = watch_rb_next(H2G(c->base), end, before); p < end; p = watch_rb_next(p + 0x1000, end, before)) {
            u64 k = sm_ap(G2H(p));
            sm_hot[k >> 6] |= 1ull << (k & 63);
        }
        if (skip_gpu == 2 && sm_gpu)   /* (the GPU's memory read-only whole, the semaphores' pages but: a CPU write to it faults - SSBU_RB_SKIP_GPU=2) */
            for (u32 w = 0; w < CH_PAGES / 64; w++) sm_hot[(b >> 6) + w] &= ~(sm_gpu[(b >> 6) + w] & ~(sm_gpuw ? sm_gpuw[(b >> 6) + w] : 0));
        /* (a cold mark left on a hot page or an absent one - from before this fight - goes: a hot page written since a
         * lazy one is opened, its copy made first; never seen once lazy_fill_locked clears them between fights) */
        for (u32 k = 0; k < CH_PAGES; k++)
            if (sm_bit(sm_cold, b + k) && (!is_present(c, k) || sm_bit(sm_hot, b + k))) {
                stale++;
                if (is_present(c, k)) sm_open_locked(b + k, b + k + 1);
                else { sm_cold[(b + k) >> 6] &= ~(1ull << ((b + k) & 63)); sm_opening(b + k); }
            }
        /* (SSBU_RB_LAZY_FIRST: a page still cold here is a lazy one, read-only already - not protected again; the first
         * save made every page lazy, and protecting ~2.2 GB again cost this ~100 ms at the fight's entrances) */
#define SM_KEEP(x) (lazy1_want > 0 && sm_bit(sm_cold, b + (x)))
        for (u32 k = 0; k < CH_PAGES;) {
            if (!is_present(c, k) || sm_bit(sm_hot, b + k)) { hot += is_present(c, k); k++; continue; }
            if (SM_KEEP(k)) { cold++; k++; continue; }
            u32 e = k;
            while (e < CH_PAGES && is_present(c, e) && !sm_bit(sm_hot, b + e) && !SM_KEEP(e)) e++;
            DWORD old;
            if (VirtualProtect(c->base + ((u64)k << 12), (u64)(e - k) << 12, PAGE_READONLY, &old)) {
                for (u32 j = k; j < e; j++) sm_cold[(b + j) >> 6] |= 1ull << ((b + j) & 63);
                cold += e - k;
            }
            k = e;
        }
#undef SM_KEEP
    }
    sm_on = 1;
    ReleaseSRWLockExclusive(&sm_lock);
    /* (the whole area once more, for writers not held: their pages become hot) */
    u64 lo = 0, hi = 0, late = 0;
    for (u32 i = 0; i < nchunks; i++)
        if (chunk_map[chunk_ids[i]]->kind == K_ALIAS) { if (!lo) lo = (u64)chunk_ids[i] << CH_SHIFT; hi = ((u64)chunk_ids[i] + 1) << CH_SHIFT; }
    if (lo) {
        u64 seen = shadow_seen;
        watch_rb_take(lo, hi);
        for (u64 p = watch_rb_next(lo, hi, seen); p < hi; p = watch_rb_next(p + 0x1000, hi, seen)) {
            u64 k = sm_ap(G2H(p));
            AcquireSRWLockExclusive(&sm_lock);
            if (sm_bit(sm_cold, k)) { sm_open_locked(k, k + 1); late++; }
            ReleaseSRWLockExclusive(&sm_lock);
        }
    }
    /* the cold pages' shadow copies given back (see sm_lazy): every guest thread held, the GPU drained, the pages
     * read-only and the same bytes as their copies; a write from here on faults and makes the copy again first */
    u64 lazied = 0;
    if (sm_lazy) {
        AcquireSRWLockExclusive(&sm_lock);
        for (u32 i = 0; i < nchunks; i++) {
            Chunk *c = chunk_map[chunk_ids[i]];
            if (c->kind != K_ALIAS) continue;
            u64 b = sm_ap(c->base);
            /* (and the copies of pages not there at all: nothing to keep; committed again when one is) */
#define SM_SHARES(j) (!sm_bit(sm_unc, b + (j)) && !sm_bit(sm_hot, b + (j)) && (is_present(c, j) ? sm_bit(sm_cold, b + (j)) : 1))
            for (u32 k = 0; k < CH_PAGES;) {
                if (!SM_SHARES(k)) { k++; continue; }
                u32 e = k;
                while (e < CH_PAGES && SM_SHARES(e)) e++;
                if (copy_give(c->copy + ((u64)k << 12), (u64)(e - k) << 12))
                    for (u32 j = k; j < e; j++) {
                        sm_unc[(b + j) >> 6] |= 1ull << ((b + j) & 63);
                        if (is_present(c, j)) { sm_lazy[(b + j) >> 6] |= 1ull << ((b + j) & 63); lazied++; }
                    }
                k = e;
            }
#undef SM_SHARES
        }
        InterlockedExchangeAdd64(&lazy_pages, (LONG64)lazied);
        ReleaseSRWLockExclusive(&sm_lock);
    }
    sm_cold_pages = (long long)cold;
    sm_fights++;
    sm_on_ms = now_ms() - t0;
    fprintf(stderr, "[rb] state map: on for this fight: %llu alias pages cold (read-only, %llu MB), %llu hot, %llu written meanwhile, in %.1f ms; "
            "the shadow shares %llu MB with memory (%llu MB more this fight); since the last fight %lld shared pages got their copy back, %llu cold marks were left over\n",
            cold, cold >> 8, hot, late, sm_on_ms, (unsigned long long)lazy_pages >> 8, lazied >> 8, lazy_between, stale);
    lazy_between = 0;
}
/* Every cold page writable again (any time: nothing is written while it is cold). */
static void sm_end(void) {
    gdef_settle();
    if (!sm_on) return;
    if (sm_hash_want > 0) fprintf(stderr, "[rb] state map: the steady pages by hash: %lld times by the hash alone, %lld compared (no hash yet, or a load since)\n", sm_hash_used, sm_hash_cmp);
    sm_hash_used = sm_hash_cmp = 0;
    sm_hash_forget_all();
    double t0 = now_ms();
    AcquireSRWLockExclusive(&sm_lock);
    sm_on = 0;
#ifdef __linux__
    InterlockedIncrement(&sm_opens_all);
#endif
    u64 hot = 0;
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base);
        /* (the lazy pages stay read-only and cold: a write faults and their shadow copy is made first, as in the fight) */
        /* (macOS: a host page with a lazy page in it stays read-only) */
#if SM_HP > 1
#define SM_OPENS(x) (sm_bit(sm_cold, x) && !(sm_lazy && sm_lazy[(x) >> 6] >> ((x) & 60) & 0xF))
#else
#define SM_OPENS(x) (sm_bit(sm_cold, x) && !(sm_lazy && sm_bit(sm_lazy, x)))
#endif
        for (u32 k = 0; k < CH_PAGES;) {
            if (!SM_OPENS(b + k)) { k++; continue; }
            u32 e = k;
            while (e < CH_PAGES && SM_OPENS(b + e)) e++;
            sm_protect(c->base + ((u64)k << 12), (u64)(e - k) << 12, PAGE_READWRITE);
            k = e;
        }
#undef SM_OPENS
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            hot += (u64)__popcnt64(sm_hot[(b >> 6) + w]);
            sm_cold[(b >> 6) + w] = sm_lazy ? sm_cold[(b >> 6) + w] & sm_lazy[(b >> 6) + w] : 0;
            sm_hot[(b >> 6) + w] = sm_steady[(b >> 6) + w] = sm_wr[(b >> 6) + w] = 0;
        }
        memset(sm_streak + b, 0, CH_PAGES * 2); memset(sm_same + b, 0, CH_PAGES);
        if (sm_idle) memset(sm_idle + b, 0, CH_PAGES);
    }
    ReleaseSRWLockExclusive(&sm_lock);
    sm_off_ms = now_ms() - t0;
    fprintf(stderr, "[rb] state map: off (the fight is over): %llu pages were hot at the end (%llu MB), %lld faults opened %lld pages, %lld opened for the system; "
            "%lld pages became steady, %lld steady again asked about; on in %.1f ms, off in %.1f ms\n", hot, hot >> 8, (long long)sm_faults, (long long)sm_opened, (long long)sm_sys_opened, sm_promoted, sm_demoted, sm_on_ms, sm_off_ms);
    if (SM_COOL > 0) fprintf(stderr, "[rb] state map: cooling after %d saves unwritten: %lld pages made cold again, %lld of them opened again at once (written meanwhile)\n", SM_COOL, sm_cooled_wr, sm_cool_back);
#ifdef SSBU_STORE_MARKS
    mk_report();
#endif
    rb_copy_wait_report();
#ifdef COPY_GATE
    memset(jobs_waits, 0, sizeof jobs_waits); memset(jobs_waits_long, 0, sizeof jobs_waits_long);
    memset(jobs_wait_sum, 0, sizeof jobs_wait_sum); memset(jobs_wait_max, 0, sizeof jobs_wait_max);
#endif
    if (cool_checks) fprintf(stderr, "[rb] state map: cooling check: %lld checks, %lld cold pages compared, %lld differed from the shadow\n", cool_checks, cool_checked, cool_bad);
    if (sm_cmap) memset(sm_cmap, 0, SM_PAGES / 8);
    sm_faults = sm_opened = sm_sys_opened = 0; sm_promoted = sm_demoted = 0; sm_cooled_wr = sm_cool_back = 0;
    rb_map_report();
}
/* (hle_rb_core.c) A fight's savestates begin (1: the next save turns the state map on) or end (0: off now). */
void rb_state_map_fight(int on) {
#ifdef SSBU_STORE_MARKS
    rb_look_end();
#endif
#if !defined(_WIN32) && !defined(__APPLE__)
    /* (Linux: the faults reach sm_fault through host.c's signal handler, rt_veh_fault. Never with the write watch that
     * protects pages itself: a page opened here would be written without that watch seeing it) */
    if (sm_want < 0) { const char *e = getenv("SSBU_RB_SM"); sm_want = !(e && *e == '0') && !strncmp(rt_ww_mode(), "kernel", 6); }
#else
    if (sm_want < 0) { const char *e = getenv("SSBU_RB_SM"); sm_want = !(e && *e == '0'); }
#endif
    sm_wanted_fight = on && sm_want;
    if (!on) sm_end();
}

/* (SSBU_RB_LAZY_FIRST, the first save, every guest thread held and the GPU's queue drained: see lazy1_want) Every
 * present page of the alias area made read-only and lazy - present in the shadow, its copy there not committed, memory's
 * bytes standing for it until a write faults (sm_fault) or the system writes there (rb_guest_writing) and the copy is
 * made first. A run that cannot be made read-only is left as it is: settle_all copies it, as before. 1 if done, with
 * *clock the stamp clock taken before any page was made read-only: the next sync asks the alias area from there, so a
 * page a thread not held wrote after its copy was made (a fault) is copied again, never missed. */
static double lazy1_vp_ms, lazy1_ch_ms, lazy1_take_ms;   /* (the first save's lazy pass by part, for its log line) */
static int lazy1_vp_calls;
static int lazy_first(u64 *clock) {
    if (!lazy1_on()) return 0;
    lazy1_vp_ms = lazy1_ch_ms = 0; lazy1_vp_calls = 0;
    if (sm_want < 0) { const char *e = getenv("SSBU_RB_SM"); sm_want = !(e && *e == '0'); }
    if (!sm_want || !lazy_on() || !sm_alloc() || !sm_lazy || !sm_unc) { lazy1_want = 0; fprintf(stderr, "[rb] SSBU_RB_LAZY_FIRST: off (needs the state map and the lazy shadow)\n"); return 0; }
    double t0 = now_ms();
    static u64 guest[16384][2];
    u32 ng;
    kmap(guest, &ng);
    qsort(guest, ng, sizeof *guest, base_cmp);
    u64 lo = 0, hi = 0;   /* (the alias area's part the regions reach: the stamps taken over it before anything is protected) */
    for (u32 g = 0; g < ng; g++) {
        u64 a = guest[g][0], b = guest[g][0] + guest[g][1];
        if (b <= ALIAS_BASE || a >= ALIAS_BASE + ALIAS_SIZE) continue;
        if (a < ALIAS_BASE) a = ALIAS_BASE;
        if (b > ALIAS_BASE + ALIAS_SIZE) b = ALIAS_BASE + ALIAS_SIZE;
        if (!lo || a < lo) lo = a;
        if (b > hi) hi = b;
    }
    if (!lo) return 0;
    double tw = now_ms();
    *clock = watch_rb_take(lo, hi);
    lazy1_take_ms = now_ms() - tw;
    u64 made = 0, left = 0, kept = 0;
    AcquireSRWLockExclusive(&sm_lock);
    sdrop_nocopy = 0;   /* (from here on, under the lock that shares the pages, a write makes the copy first again) */
    for (u32 g = 0; g < ng; g++) {
        u64 a = guest[g][0], b = guest[g][0] + guest[g][1];
        if (b <= ALIAS_BASE || a >= ALIAS_BASE + ALIAS_SIZE) continue;
        if (a < ALIAS_BASE) a = ALIAS_BASE;
        if (b > ALIAS_BASE + ALIAS_SIZE) b = ALIAS_BASE + ALIAS_SIZE;
        u8 *p = G2V(a), *end = G2V(b);
        MEMORY_BASIC_INFORMATION m;
        while (p < end && VirtualQuery(p, &m, sizeof m)) {
            u8 *re = (u8 *)m.BaseAddress + m.RegionSize;
            if (re > end) re = end;
            if (!rw_committed(&m)) {
                /* (after a match whose copy was given up: a page nothing has written since is still shared, read-only and as it
                 * is now, so it is this state's as it stands. macOS: with the others of its host page) */
                if (lazy_pages && m.State == MEM_COMMIT && m.Protect == PAGE_READONLY)
                    for (u8 *q = p; q < re; q += 0x1000) {
                        u64 i = sm_ap(q);
                        if (!(sm_lazy[i >> 6] >> (i & 63 & ~(u64)(SM_HP - 1)) & ((1u << SM_HP) - 1)) || !sm_bit(sm_unc, i)) continue;
                        Chunk *c = chunk_of(q, 1);
                        set_present(c, (u32)((q - c->base) >> 12), 1);
                        if (!sm_bit(sm_lazy, i)) { sm_cold[i >> 6] |= 1ull << (i & 63); sm_lazy[i >> 6] |= 1ull << (i & 63); made++; } else kept++;
                    }
                p = re;
                continue;
            }
            while (p < re) {   /* (a chunk's part at a time) */
                u8 *ce = (u8 *)(uintptr_t)((((u64)(uintptr_t)p >> CH_SHIFT) + 1) << CH_SHIFT);
                if (ce > re) ce = re;
                double tc = now_ms();
                Chunk *c = chunk_of(p, 1);
                lazy1_ch_ms += now_ms() - tc;
                DWORD old;
                int ro = 0;
                if (c && c->kind == K_ALIAS) {
                    double tv = now_ms();
                    ro = VirtualProtect(p, (SIZE_T)(ce - p), PAGE_READONLY, &old);
                    lazy1_vp_ms += now_ms() - tv; lazy1_vp_calls++;
                }
                if (ro) {
                    for (u8 *q = p; q < ce; q += 0x1000) {
                        u64 i = sm_ap(q);
                        set_present(c, (u32)((q - c->base) >> 12), 1);
                        if (!sm_bit(sm_unc, i)) {   /* (a copy committed already - never on a first save: copied now, not shared) */
                            memcpy(c->copy + (q - c->base), q, 0x1000);
                            continue;
                        }
                        sm_cold[i >> 6] |= 1ull << (i & 63);
                        sm_lazy[i >> 6] |= 1ull << (i & 63);
                        made++;
                    }
                } else left += (u64)(ce - p) >> 12;
                p = ce;
            }
        }
    }
    InterlockedExchangeAdd64(&lazy_pages, (LONG64)made);
    ReleaseSRWLockExclusive(&sm_lock);
    lazy1_pages += (long long)made; lazy1_copied += (long long)left;
    lazy1_ms = now_ms() - t0;
    fprintf(stderr, "[rb] SAVE 1 lazy (SSBU_RB_LAZY_FIRST): %llu alias pages (%llu MB) shared with memory, read-only, in %.1f ms (write watch taken "
            "%.1f ms, %d protect calls %.1f ms, chunks found or made %.1f ms); %llu pages left to be copied; %llu MB more shared still since the last match\n", made, made >> 8, lazy1_ms, lazy1_take_ms,
            lazy1_vp_calls, lazy1_vp_ms, lazy1_ch_ms, left, kept >> 8);
    return 1;
}

/* *lost: the older states can't be rebuilt from this save on (memory ran out for the undo record). */
/* ---- (OpenSmash runtime round 5) EVERY save's and load's parts, timed and summed: rb_prof_report (SSBU_RB_REPORT_AT and
 * the fight's end) prints their means and the totals' percentiles. Only the fight's saves and loads with the state map
 * on count (the first save's 0.2-0.7 s and the one that starts the map are not a fight's cost); rb_prof_reset starts over.
 * A few clock reads a save (~25 ns each). */
enum { PS_HOLD, PS_GPU, PS_RING, PS_PRE, PS_ASK, PS_SETTLE, PS_CMP, PS_LIST, PS_WPEND, PS_COPY, PS_CENSUS, PS_COOLSCAN, PS_COOLPROT, PS_COOLCMP,
       PS_MEMREST, PS_AFTER, PS_KERNEL, PS_FIBERS, PS_HOSTO, PS_STACKS, PS_RELEASE, PS_ALL, PS_N };
static const char *const ps_name[PS_N] = {"hold", "gpu_mark", "ring_free", "m_pre", "m_ask", "m_settle", "m_cmp", "m_list", "m_wpend", "m_copy", "m_census",
    "m_cool_scan", "m_cool_prot", "m_cool_cmp", "m_rest", "after_mem", "h_kernel", "h_fibers", "h_other", "h_stacks", "release", "all"};
enum { PL_HOLD, PL_CHECK, PL_SCRATCH, PL_DRAIN, PL_PRE, PL_ASK, PL_SETTLE, PL_LIST, PL_COPY, PL_MEMREST, PL_UNDO, PL_FREE, PL_KERNEL, PL_FS, PL_FIBERS,
       PL_HOSTO, PL_BACK, PL_ALL, PL_N };
static const char *const pl_name[PL_N] = {"hold", "check", "scratch", "drain", "m_pre", "m_ask", "m_settle", "m_list", "m_copy", "m_rest", "undo", "ring_free",
    "h_kernel", "h_fs_map", "h_fibers", "h_other", "stacks_back", "all"};
enum { PC_HOT, PC_COPIED, PC_UNDO, PC_COOLED, PC_COOLCMP, PC_COOLPROT, PC_UOPEN, PC_N };   /* (a save's pages: hot (compared), copied, undo entries, cooled...) */
static struct { double ms[PS_N > PL_N ? PS_N : PL_N]; long long n, skipped, untouched; u64 cnt[PC_N]; u32 hist[512]; } psv, pld, psv_side[2], pld_side[2];   /* (.._side: with a switch at 2, put_flags, by side) */
static long long prof_faults0, prof_ticks0, prof_opened0, prof_uopen;
static double psx[7];   /* (h_other by part: setjmp records, display queue, audio, sockets, IPC, owner map, files) */   /* (sm_fault's count, time, pages opened at rb_prof_reset) */
static double ps_t[PS_N], pl_t[PL_N];   /* (the save / load under way) */
static void prof_hist(u32 *h, double ms) { int b = (int)(ms * 10.0); h[b < 0 ? 0 : b > 511 ? 511 : b]++; }
static double prof_pct(const u32 *h, long long n, double q) {
    long long want = (long long)(q * (double)n), seen = 0;
    for (int b = 0; b < 512; b++) { seen += h[b]; if (seen > want) return (b + 0.5) / 10.0; }
    return 51.2;
}
/* (sync's parts into the profile under way: the alias listing is t[2] less the copy jobs, plus the watched and the compared kinds) */
static void prof_sync_parts(double *t, int save) {
    t[save ? PS_PRE : PL_PRE] = mstat.tx[0];
    t[save ? PS_ASK : PL_ASK] = mstat.t[1] - mstat.tx[0];
    t[save ? PS_SETTLE : PL_SETTLE] = mstat.t[4];
    t[save ? PS_LIST : PL_LIST] = mstat.t[2] - mstat.tx[1] + mstat.t[3] + mstat.t[5];
    t[save ? PS_COPY : PL_COPY] = mstat.tx[1];
    if (save) {
        t[PS_CMP] = mstat.t[6]; t[PS_WPEND] = mstat.tx[2]; t[PS_CENSUS] = mstat.tx[5];
        t[PS_COOLPROT] = mstat.tx[3]; t[PS_COOLCMP] = mstat.tx[4];
        t[PS_COOLSCAN] = mstat.t[7] - mstat.tx[5] - mstat.tx[3] - mstat.tx[4];
    }
}
#ifdef __linux__
/* (the GPU thread's part, which a load waits for: its busy time, and the renderer's questions to the write watch in it) */
static void prof_gpu_line(int report) {
    extern double gpu_q_busy_ms[2], watch_prof_ms[2][2]; extern long long watch_prof_n[2][3]; extern u64 gfx_stat_presented;
    static double b0[2], w0[2]; static long long n0[3]; static u64 f0;
    if (report) {
        double f = gfx_stat_presented > f0 ? (double)(gfx_stat_presented - f0) : 1;
        extern long long watch_cold_left, watch_cold_missed; static long long l0;
        fprintf(stderr, "[rb] PROF the write watch: %.1f questions a picture left out (cold pages), %lld news missed\n", (double)(watch_cold_left - l0) / f, watch_cold_missed);
        l0 = watch_cold_left;
        fprintf(stderr, "[rb] PROF the GPU thread, a picture shown: busy %.3f ms (hidden frames %.3f); in it the write watch asked %.1f times %.3f ms, reset %.1f times %.3f ms (%.0f pages)\n",
                (gpu_q_busy_ms[0] - b0[0] + gpu_q_busy_ms[1] - b0[1]) / f, (gpu_q_busy_ms[1] - b0[1]) / f, (double)(watch_prof_n[0][0] - n0[0]) / f,
                (watch_prof_ms[0][0] - w0[0]) / f, (double)(watch_prof_n[0][1] - n0[1]) / f, (watch_prof_ms[0][1] - w0[1]) / f, (double)(watch_prof_n[0][2] - n0[2]) / f);
    }
    memcpy(b0, gpu_q_busy_ms, sizeof b0); memcpy(w0, watch_prof_ms[0], sizeof w0); memcpy(n0, watch_prof_n[0], sizeof n0); f0 = gfx_stat_presented;
}
#endif
void rb_prof_reset(void) {
#ifdef __linux__
    prof_gpu_line(0);
#endif
    memset(psx, 0, sizeof psx); memset(&psv, 0, sizeof psv); memset(&pld, 0, sizeof pld); memset(psv_side, 0, sizeof psv_side); memset(pld_side, 0, sizeof pld_side); prof_faults0 = sm_faults; prof_ticks0 = sm_fault_ticks; prof_opened0 = sm_opened; prof_uopen = undo_opened; }
void rb_prof_report(const char *when) {
#ifdef __linux__
    prof_gpu_line(1);
#endif
    char b[1600]; size_t k;
    if (psv.n) {
        double n = (double)psv.n, sum = 0;
        k = (size_t)snprintf(b, sizeof b, "[rb] PROF saves %s: n %lld (left out %lld) mean %.3f p50 %.2f p90 %.2f p99 %.2f |", when, psv.n, psv.skipped,
                             psv.ms[PS_ALL] / n, prof_pct(psv.hist, psv.n, .5), prof_pct(psv.hist, psv.n, .9), prof_pct(psv.hist, psv.n, .99));
        for (int i = 0; i < PS_ALL && k < sizeof b - 40; i++) { k += (size_t)snprintf(b + k, sizeof b - k, " %s %.3f", ps_name[i], psv.ms[i] / n); sum += psv.ms[i]; }
        snprintf(b + k, sizeof b - k, " | unaccounted %.3f | pages a save: hot %.0f copied %.0f undo %.0f cooled %.1f cool_cmp %.1f cool_protects %.1f\n", (psv.ms[PS_ALL] - sum) / n,
                 psv.cnt[PC_HOT] / n, psv.cnt[PC_COPIED] / n, psv.cnt[PC_UNDO] / n, psv.cnt[PC_COOLED] / n, psv.cnt[PC_COOLCMP] / n, psv.cnt[PC_COOLPROT] / n);
        fputs(b, stderr);
        fprintf(stderr, "[rb] PROF saves' other host state %s: setjmp %.3f display %.3f audio %.3f sockets %.3f ipc %.3f map %.3f files %.3f\n", when,
                psx[0] / n, psx[1] / n, psx[2] / n, psx[3] / n, psx[4] / n, psx[5] / n, psx[6] / n);
        LARGE_INTEGER f; QueryPerformanceFrequency(&f);
        fprintf(stderr, "[rb] PROF faults %s: %.2f a save (%.1f pages opened a save), %.3f ms a save inside the handler (%.2f us each; the system's dispatch not counted); cold-near %d\n", when,
                (sm_faults - prof_faults0) / n, (sm_opened - prof_opened0) / n, (sm_fault_ticks - prof_ticks0) * 1000.0 / (double)f.QuadPart / n,
                sm_faults > prof_faults0 ? (sm_fault_ticks - prof_ticks0) * 1e6 / (double)f.QuadPart / (double)(sm_faults - prof_faults0) : 0.0, sm_cold_near);
    }
    if (pld.n) {
        double n = (double)pld.n, sum = 0;
        k = (size_t)snprintf(b, sizeof b, "[rb] PROF loads %s: n %lld (straight after their save %lld) mean %.3f p50 %.2f p90 %.2f p99 %.2f |", when, pld.n, pld.untouched,
                             pld.ms[PL_ALL] / n, prof_pct(pld.hist, pld.n, .5), prof_pct(pld.hist, pld.n, .9), prof_pct(pld.hist, pld.n, .99));
        for (int i = 0; i < PL_ALL && k < sizeof b - 40; i++) { k += (size_t)snprintf(b + k, sizeof b - k, " %s %.3f", pl_name[i], pld.ms[i] / n); sum += pld.ms[i]; }
        snprintf(b + k, sizeof b - k, " | unaccounted %.3f | pages a load: hot %.0f copied %.0f undo %.0f (cold ones opened alone %.1f)\n", (pld.ms[PL_ALL] - sum) / n,
                 pld.cnt[PC_HOT] / n, pld.cnt[PC_COPIED] / n, pld.cnt[PC_UNDO] / n, pld.cnt[PC_UOPEN] / n);
        fputs(b, stderr);
    }
    for (int w = 0; w < 4; w++) {
        int side = w & 1, load = w >> 1, all = load ? PL_ALL : PS_ALL; double n = (double)(load ? pld_side : psv_side)[side].n;
        if (n < 1) continue;
        const double *ms = (load ? pld_side : psv_side)[side].ms;
        k = (size_t)snprintf(b, sizeof b, "[rb] PROF %s, side %s (SSBU_RB_UNDO_ONCE=%d SSBU_RB_COPY_EARLY=%d SSBU_RB_LOAD_MERGE=%d): n %.0f mean %.3f |", load ? "loads" : "saves", side ? "on" : "off", undo_once, copy_early, load_merge, n, ms[all] / n);
        for (int i = 0; i < all && k < sizeof b - 40; i++) if (ms[i] / n >= 0.01) k += (size_t)snprintf(b + k, sizeof b - k, " %s %.3f", (load ? pl_name : ps_name)[i], ms[i] / n);
        if (load) snprintf(b + k, sizeof b - k, " | undo entries a load %.0f, pages put back once each %.0f\n", pld_side[side].cnt[PC_UNDO] / n, pld_side[side].cnt[PC_COPIED] / n);
        else snprintf(b + k, sizeof b - k, "\n");
        fputs(b, stderr);
    }
}

static void sdrop_rest(void);   /* (SSBU_RB_SHADOW_DROP, below) */
static int memory_save(int *lost) {
    double t0 = now_ms();
    flags_once();
    memset(mstat.t, 0, sizeof mstat.t);
    undo_lost = 0;
    if (!shadow_ok) {   /* the first save: every page of the guest's regions, then the write watches from here */
        Undo *keep = undo_to;
        undo_to = NULL;
        sdrop_rest();
        mstat.whole_pages = 0;
        ph_forget_all();
        u64 lazy_clock = 0;
        int lazy_done = lazy_first(&lazy_clock);   /* (SSBU_RB_LAZY_FIRST: the alias area's pages shared, not copied) */
        settle_all(1);
        undo_to = keep;
        watches_reset();
        if (lazy_done) shadow_seen = lazy_clock;   /* (the alias area asked from before its pages were made read-only) */
        mem_changes_clear();
        mstat.t[0] = now_ms() - t0;
        mstat.whole = 1; mstat.pages = mstat.whole_pages;
        undo_lost = 1;
        shadow_ok = 1;
    } else {
        sync(1);
        if (sm_wanted_fight && !sm_on && sm_want > 0) sm_begin(sm_seen_before);
    }
    mstat.ms = now_ms() - t0;
    *lost = undo_lost;
    return 1;
}
/* (rb_save, the GPU let run during the copies) The pages the GPU thread wrote since run `from` of its log
 * (gpu_rb_wrote), its work queued before the save now done: copied again into the shadow, each with its undo
 * entry if this save made none for it yet - the state then holds every write of the work queued before it, as when
 * the queue was drained first. 0: the log ran over (the pages were left as copied: the next save takes them). */
static int gpu_pages_again(u64 from, u64 *npages) {
    u64 to = gpu_rb_written_count();
    *npages = 0;
    for (u64 i = from; i < to; i++) {
        u64 lo, hi;
        if (!gpu_rb_written_at(i, &lo, &hi)) return 0;
        for (u64 g = lo; g < hi; g += 0x1000) {
            u8 *p = (u8 *)G2V(g);
            if (is_skip_page(p)) continue;
            Chunk *c = chunk_of(p, 0);
            if (!c) continue;
            u32 k = (u32)((p - c->base) >> 12);
            if (!is_present(c, k)) continue;   /* (not in the state: a page committed since is settled by the next save) */
            undo_push(c, k, p, U_CONTENT);
            memcpy(shadow_page(c, p), p, 0x1000);
            ph_forget(p);
            if (sm_alias(p)) sm_hash_forget(sm_ap(p));
            (*npages)++;
        }
    }
    return 1;
}
/* (the GPU log ran over: which pages it wrote during the copies is not known) Every present page compared with the
 * shadow, and those that differ copied with an undo entry (one a page a save: the first, made by the sync, stays). Some
 * hundreds of ms, and only then. */
/* A SAVE THAT DOES NOT WAIT FOR THE GPU. The state is memory with the work queued before the save done; that work
 * still runs when the copies are over (the frame before's drawing: 2-5.6 ms a save in fights, the largest part of a
 * save). So the save goes on without it: its copies hold memory as the CPU left it, and the GPU thread, once the work
 * queued before the save has run and before it starts the next submission (gpu_queue_after), puts every byte that
 * work wrote since the save began (gpu_rb_bytes_*: its semaphores, reports, inline and copy-engine uploads,
 * write-backs) into the shadow, with the undo entry of the state before. Bytes, not pages: the CPU may have written
 * other bytes of those pages since the save, which belong to the next state. Anything that reads or frees the states
 * (a hold, a load, a slot freed, the fight's end) first waits for it (gdef_settle): mostly done by then. The next
 * submission cannot start before it, so the bytes are those of the work before the save alone.
 * SSBU_RB_SAVE_GPU=wait: the save waits for that work and copies its pages again, as before. */
static struct { volatile int on; u64 from; Undo *undo; u64 bytes, pages; int lost, overrun; } gdef;
static int gdef_want = -1;
long long rb_gdef_saves, rb_gdef_inline, rb_gdef_pages, rb_gdef_lost;
double rb_gdef_wait_ms;
static u32 undo_reserve_in(Undo *u, Chunk *ch, u32 k, u8 *cur, u32 want) {   /* (undo_reserve_part, for record u: the GPU thread's) */
    want = u ? (undo_parts() ? want : UNDO_ALL) & undo_left(ch, k) : 0;
    if (!want) return NO_SLOT;
    undo_note(ch, k, want);
    u32 slot = undo_new(u, cur, U_CONTENT, want);
    return slot == NO_SLOT ? NO_SLOT - 1 : slot;
}
static void gdef_apply(void) {
    u64 to = gpu_rb_bytes_count(), pages = 0, bytes = 0, last = 0;
    for (u64 i = gdef.from; i < to; i++) {
        u64 g, len;
        if (!gpu_rb_bytes_at(i, &g, &len)) { gdef.overrun = 1; break; }
        for (u64 a = g, end = g + len; a < end;) {
            u64 pg = a & ~0xFFFull, e = end < pg + 0x1000 ? end : pg + 0x1000;
            u8 *p = (u8 *)G2V(pg);
            Chunk *c = is_skip_page(p) ? NULL : chunk_of(p, 0);
            u32 k = c ? (u32)((p - c->base) >> 12) : 0;
            if (c && is_present(c, k)) {
                u32 first = (u32)(a - pg) >> 8, last_b = (u32)(e - 1 - pg) >> 8;
                u32 slot = undo_reserve_in(gdef.undo, c, k, p, (UNDO_ALL >> (15 - last_b)) & (UNDO_ALL << first));
                if (slot == NO_SLOT - 1) gdef.lost = 1;
                else if (slot != NO_SLOT) blocks_pack(undo_page(gdef.undo, slot), shadow_page(c, p), gdef.undo->part[slot], 0);
                memcpy(shadow_page(c, p) + (a - pg), (const u8 *)G2H(a), (size_t)(e - a));
                if (sm_alias(p)) sm_hash_forget(sm_ap(p));   /* (the shadow's page changed: its hash no longer stands for it) */
                ph_forget(p);   /* (merged: SSBU_RB_PHASH's too - the GPU's bytes reach the shadow after the save that confirmed the hash) */
                bytes += e - a;
                if (pg != last) { pages++; last = pg; }
            }
            a = e;
        }
    }
    gdef.bytes = bytes; gdef.pages = pages;
}
static u64 gpu_pages_all(void) {
    u64 n = 0;
    ph_forget_all();
    sm_hash_forget_all();
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        for (u32 k = 0; k < CH_PAGES; k++) {
            if (!is_present(c, k)) continue;
            u8 *p = c->base + ((u64)k << 12);
            if (sm_lazy && sm_alias(p) && sm_bit(sm_lazy, sm_ap(p))) continue;   /* (read-only: not written) */
            u8 *sh = shadow_page(c, p);
            if (!memcmp(p, sh, 0x1000)) continue;
            undo_push(c, k, p, U_CONTENT);
            memcpy(sh, p, 0x1000);
            n++;
        }
    }
    return n;
}
static void memory_check_after_save(void) {
#ifdef __linux__
    /* SSBU_RB_CHECKLOAD=3 (Linux, a test): the check after a save, twice. The save does not wait for the GPU's thread: what
     * that writes meanwhile goes into the shadow later (gdef_settle, before anything reads the state). So pages of the GPU
     * may differ right after the copies; with those bytes put in, none may. */
    if (check_after == 3) {
        int late = gdef.on;
        u64 first, lay, first2 = 0, lay2 = 0, g, bad2;
        mism_gpu = 0;
        u64 bad = shadow_mismatches(&first, &lay);
        g = mism_gpu;
        gdef_settle();
        mism_gpu = 0;
        bad2 = shadow_mismatches(&first2, &lay2);
        fprintf(stderr, "[rb] check after the save, GPU bytes %s: before them %llu pages differ (%llu the GPU's; first %#llx, presence %llu), with them %llu (%llu the GPU's; first %#llx, presence %llu)\n",
                late ? "later" : "not later", (unsigned long long)bad, (unsigned long long)g, (unsigned long long)first, (unsigned long long)lay,
                (unsigned long long)bad2, (unsigned long long)mism_gpu, (unsigned long long)first2, (unsigned long long)lay2);
        return;
    }
#endif
    if (check_after == 1) {
        u64 first, lay, bad = shadow_mismatches(&first, &lay);
        fprintf(stderr, "[rb] check after the save: %llu pages differ from the shadow (first %#llx), %llu pages' presence differs\n", bad, first, lay);
    }
}

/* (a load straight after a save that kept the threads held: memory is the shadow, nothing ran) */
static int memory_untouched;
/* A LOAD BESIDE THE GPU'S QUEUE. A load drained the queue first (the frame before's drawing, still running: 3 ms on
 * average, 5-12 at worst, r27), then copied memory back (6 ms). The GPU reads and writes only its own memory (the
 * nvmap allocations, is_gpu_page), and every write of its thread is in its log (gpu_rb_wrote). So the copies of every
 * other page run beside it: the GPU's own pages are listed (djob_add) and copied once it is done, and then so is every
 * page its log says it wrote since the load began - written after the questions, or between them and the copies.
 * Not beside it (drained first, as before): a page committed or decommitted since the save (the layout's changes run
 * the GPU's unmapping), the nvmap allocations changed since the last save (its set of pages is then old), the GPU's
 * memory left out (SSBU_RB_SKIP_GPU). SSBU_RB_LOAD_BESIDE_GPU=0: never. */
static long long ld_beside, ld_beside_overrun, ld_beside_again;
static double ld_gpu_wait_ms;   /* (the last load beside the queue: how long it still waited for it) */
static int load_beside_gpu_ok(void) {
    static int want = -1;
    if (want < 0) { const char *e = getenv("SSBU_RB_LOAD_BESIDE_GPU"); want = !(e && *e == '0'); }
    if (!want || memory_untouched || !gpu_threaded() || skip_gpu > 0 || !sm_on || !sm_gpu || !gpu_rng || gpu_gen_seen != nv_rb_gen || rb_mem_nchanged) return 0;
    static u64 guest[16384][2];
    u32 ng;
    return kmap(guest, &ng) == kmap_sig;
}
/* (the GPU's log ran over during a load beside it: which pages it wrote is not known) every present page compared with
 * the shadow, and those that differ copied back. Some hundreds of ms, and only then. */
static u64 load_compare_all(void) {
    u64 n = 0;
    ph_forget_all();
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        for (u32 k = 0; k < CH_PAGES; k++) {
            if (!is_present(c, k)) continue;
            u8 *p = c->base + ((u64)k << 12);
            if (is_skip_page(p) || (sm_on && sm_is_cold(p)) || (sm_lazy && sm_alias(p) && sm_bit(sm_lazy, sm_ap(p)))) continue;
            u8 *sh = shadow_page(c, p);
            if (!memcmp(p, sh, 0x1000)) continue;
            job_add(NULL, NULL, p, sh, NO_SLOT);
            n++;
        }
    }
    jobs_run();
    return n;
}
#ifdef __linux__
int rb_apart_in_state(u64 g) {   /* (linux/gpu_apart.inc: a page the frame drawn apart writes) */
    const u8 *p = G2H(g);
    Chunk *c = is_skip_page(p) ? NULL : chunk_of(p, 0);
    return c && is_present(c, (u32)((p - c->base) >> 12));
}
const u8 *rb_apart_shadow(u64 page) {
    const u8 *p = G2H(page);
    Chunk *c = is_skip_page(p) ? NULL : chunk_of(p, 0);
    if (!c || !is_present(c, (u32)((p - c->base) >> 12)) || !c->copy) return NULL;
    if (sm_alias(p) && ((sm_lazy && sm_bit(sm_lazy, sm_ap(p))) || (sm_unc && sm_bit(sm_unc, sm_ap(p))))) return NULL;
    return c->copy + (p - c->base);
}
static u64 rb_apart_saved;
u64 rb_apart_saves(void) { return __atomic_load_n(&rb_apart_saved, __ATOMIC_RELAXED); }
static void rb_apart_keep_page(u8 *p) {
    u8 *d = gpu_apart_page(H2G(p));
    if (d) job_add(NULL, NULL, d, p, NO_SLOT);
}
/* The pages a load puts back once the GPU thread has stopped - its own (djobs), the older states' (ujobs), those written since the
 * load began - copied by the copy threads for the frame that goes on apart. */
static void rb_apart_keep(u64 glog) {
    for (u32 i = 0; i < ndjobs; i++) rb_apart_keep_page(djobs[i].d2);
    for (u32 i = 0; i < nujobs; i++) rb_apart_keep_page(ujobs[i].d1 ? ujobs[i].d1 : ujobs[i].d2);
    u64 to = gpu_rb_written_count(), lo, hi;
    for (u64 i = glog; i < to; i++)
        if (gpu_rb_written_at(i, &lo, &hi))
            for (u64 g = lo; g < hi; g += 0x1000) if (rb_apart_in_state(g)) rb_apart_keep_page(G2V(g));
    jobs_run();
}
#endif
static u64 undo_beside(int age, int phase);   /* (below the ring) */
static int undo_content_only(int age);
static u64 undo_entries(int age);
static void undo_uskip_marks(int age, int on);   /* (below the ring: SSBU_RB_LOAD_UNDO_SKIP) */
static double ld_undo_ms;
static void memory_load(int beside, u64 gmark, u64 glog, int age) {
    sm_hash_forget_all();   /* (the undo records write the shadow) */
    if (memory_untouched) {
        memset(mstat.t, 0, sizeof mstat.t);
        mstat.pages = mstat.whole_pages = 0; mstat.whole = 0; mstat.ms = 0;
        memory_untouched = 0;
        if (check_after) {
            u64 first, lay, bad = shadow_mismatches(&first, &lay);
            fprintf(stderr, "[rb] check after the load (straight after its save): %llu pages differ from the shadow (first %#llx), %llu pages' presence differs\n", bad, first, lay);
        }
        return;
    }
    double t0 = now_ms();
    flags_once();
    memset(mstat.t, 0, sizeof mstat.t);
    ld_defer = beside;
#ifdef SSBU_STORE_MARKS
    /* (SSBU_RB_LOAD_GPU_DONE; 0: as before) The GPU's queue has run all that was given to it, and nothing more comes, every guest thread held:
     * its pages need no list of their own after it. What its thread wrote since glog, all of it before this look, is copied again below */
    static int gpu_done_on = -1;
    if (gpu_done_on < 0) { const char *e = getenv("SSBU_RB_LOAD_GPU_DONE"); gpu_done_on = !(e && *e == '0'); }
    if (beside && gpu_done_on && mk_use() && gpu_queue_done_count() >= gmark) { ld_defer = 0; ld_gpu_done++; }
#endif
    put_flags(1);
    /* (merged: only with the pages the records open each opened alone, here - none by a copy thread's fault while the list is made) */
    ld_marks = beside && merge_now && once_now && sm_on && sm_near && undo_content_only(age) ? age : 0;
#ifdef SSBU_STORE_MARKS
    static int host_on = -1;
    if (host_on < 0) { const char *e = getenv("SSBU_RB_LOAD_HOST"); host_on = !(e && *e == '0'); }
    ld_host = host_on && beside && !ld_defer && (!age || ld_marks);
#endif
    if (load_uskip < 0) { const char *e = getenv("SSBU_RB_LOAD_UNDO_SKIP"); load_uskip = !(e && *e == '0'); }   /* (test/os-opt: on by default) */
    if (load_uskip > 0 && age > 0 && sm_on && sm_cmp > 0 && !sm_uskip) sm_uskip = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    uskip_now = load_uskip > 0 && age > 0 && sm_on && sm_cmp > 0 && sm_uskip;
    if (ld_marks) uskip_now = 0;   /* (the records' own marks) */
    if (uskip_now) undo_uskip_marks(age, 1);
    sync(0);
    if (uskip_now) { undo_uskip_marks(age, 0); uskip_now = 0; }
    ld_defer = 0;
    ld_gpu_wait_ms = 0; ld_undo_ms = 0;
    if (beside) {
        double tu = now_ms();
        if (!ld_marks) undo_beside(age, 1);
        ld_undo_ms = now_ms() - tu;
#ifdef __linux__
        /* (the GPU's steady pages compared while its queue still runs - read only; those that differ are copied after it, and
         * what its thread writes meanwhile is in its log, copied again below. SSBU_RB_LOAD_GPU_EARLY=0: compared after it) */
        static int early = -1;
        if (early < 0) { const char *e = getenv("SSBU_RB_LOAD_GPU_EARLY"); early = !(e && *e == '0'); }
        if (early && gpu_queue_done_count() < gmark) {
            for (u32 i = 0; i < ndjobs; i++) {
                if (!djobs[i].same) continue;
                job_add(NULL, NULL, NULL, NULL, NO_SLOT);
                jobs[njobs - 1] = djobs[i];
                jobs[njobs - 1].cmp_only = 1;
                if (djobs[i].mk) jobs[njobs - 1].hpage = sm_ap(djobs[i].d2);   /* (hle_rb_marks.h: where the blocks that differ are noted) */
            }
            jobs_run();
            u32 k = 0;
            for (u32 i = 0; i < ndjobs; i++) {
                if (djobs[i].same && *djobs[i].same) continue;
                djobs[k] = djobs[i];
                djobs[k++].same = NULL;
            }
            ndjobs = k;
        }
#endif
        double tw = now_ms();
#ifdef __linux__
        /* (the frame just drawn goes on apart, with copies of its own: linux/gpu_apart.inc. The newest state too, which has no undo
         * records: what was queued before its save has run by now, gdef_settle) */
        int apart = (ld_marks || (!age && sm_on)) && gpu_apart_hold(gmark);
        if (apart && gpu_rb_written_count() - glog > 16000) { gpu_apart_go(0); apart = 0; }   /* (more written than its log is sure to hold) */
        if (!apart)
#endif
        gpu_queue_wait(gmark);   /* (nothing more is queued: every guest thread is held) */
        ld_gpu_wait_ms = now_ms() - tw;
#ifdef __linux__
        if (apart) rb_apart_keep(glog);   /* (what is about to be put back, copied first: that frame's own) */
#endif
        for (u32 i = 0; i < ndjobs; i++) {   /* the GPU's own pages */
            if (njobs == jobs_cap) jobs = realloc(jobs, sizeof *jobs * (jobs_cap = jobs_cap ? jobs_cap * 2 : 8192));
            jobs[njobs++] = djobs[i];
        }
        ndjobs = 0;
        if (ld_marks) {   /* (and the older states' GPU pages; the pages written meanwhile, below, in the same list: a page listed twice is
                           * written twice with the shadow's same bytes, and one of an older state is left to that) */
            for (u32 i = 0; i < nujobs; i++) {
                if (njobs == jobs_cap) jobs = realloc(jobs, sizeof *jobs * (jobs_cap = jobs_cap ? jobs_cap * 2 : 8192));
                jobs[njobs++] = ujobs[i];
            }
            nujobs = 0;
        } else jobs_run();
        /* then every page its thread wrote since the load began (a batch of its own: a page may be in both) */
        u64 to = gpu_rb_written_count(), again = 0;
        int over = 0;
        for (u64 i = glog; i < to && !over; i++) {
            u64 lo, hi;
            if (!gpu_rb_written_at(i, &lo, &hi)) { over = 1; break; }
            for (u64 g = lo; g < hi; g += 0x1000) {
                u8 *p = (u8 *)G2V(g);
                if (is_skip_page(p)) continue;
                Chunk *c = chunk_of(p, 0);
                if (!c || !is_present(c, (u32)((p - c->base) >> 12))) continue;
                u32 got = ld_marks && is_gpu_page(p) ? put_got(c, (u32)((p - c->base) >> 12)) : 0;
                if (got == UNDO_ALL) continue;
                job_add(NULL, NULL, p, shadow_page(c, p), NO_SLOT);
                if (got) job_rest(&jobs[njobs - 1], got);
                again++;
            }
        }
        if (over) { if (ld_marks) jobs_run(); njobs = 0; ld_beside_overrun++; again = load_compare_all(); }
        else jobs_run();
#ifdef __linux__
        if (apart) gpu_apart_go(1);
#endif
        ld_beside++; ld_beside_again += again;
        tu = now_ms();
        if (ld_marks) { undo_marks_off(); ld_marks = 0; mstat.undo_pages = undo_entries(age); }
        else mstat.undo_pages = undo_beside(age, 2);
        ld_undo_ms += now_ms() - tu;
    }
    mstat.ms = now_ms() - t0 - ld_gpu_wait_ms - ld_undo_ms;
    if (check_after && ld_host != 2) {   /* (2: the kernel's map is the state's already; rb_load_age checks) */
        u64 first, lay, bad = shadow_mismatches(&first, &lay);
        fprintf(stderr, "[rb] check after the load%s: %llu pages differ from the shadow (first %#llx), %llu pages' presence differs\n",
                beside ? " (beside the GPU's queue)" : "", bad, first, lay);
    }
}

/* ---------------------------------------------------------------- save / load: the ring (M3)
 * The last N states (rb_ring_size, default 1). Guest memory has one copy, the shadow, which is the
 * newest state; each older state keeps, as its undo record, the pages a later save overwrote in
 * the shadow (their content in that state). A load of the state `age` saves back: memory goes back
 * to the newest state (memory_load), then each undo record from the newest older state to that one
 * is put back, in memory and in the shadow; the newer states are dropped. The host state (kernel,
 * fibers, setjmp records, display and audio queues, every thread's stack and registers) is kept
 * whole per state. A save that finds memory runs the shadow did not have (new mappings) cannot
 * record their old content: the older states are dropped there (a barrier). */
typedef struct Slot {
    int have, freed;
    long long seq;                   /* the save's number */
    u32 tag;                         /* the caller's name for it (hle_rb_core.c: the logic frame) */
    void *kernel, *fibers, *setjmps, *vi, *audio, *ipc, *net, *map;
    u64 nv_files[8];                 /* (hle_nv.c) the device files open, and those the game had closed (late ends) */
    RbMovie movie;                   /* (hle_rb_movie.c) when the last movie was prepared and started */
    u64 fs_mark;                     /* (hle_fs.c) its count of file opens and closes at the save */
    void *fs;                        /* (hle_fs.c fs_rb_save) the RomFS handles open at the save, NULL: none */
    u32 threads;                     /* other threads in the save */
    CONTEXT main;                    /* the main thread's registers in rb_save */
    u64 main_base, main_frame;
    void *main_fiber;
    u8 *main_stack; u64 main_n;
    u8 *stk; u64 stk_cap;   /* (stk_keep: every stack of this state and its thread records in one buffer that stays with the slot) */
    ThrSave *thr; u32 nthr;          /* the threads' records, those of ended ones left out */
    u32 nrec; u16 thr_at[KERNEL_THREADS];   /* recs[] at the save: each one's index in thr + 1, 0: ended by then (thr_of) */
    Undo undo;                       /* this state's pages the next save overwrote in the shadow */
} Slot;
#define RING_MAX 64
static Slot ring[RING_MAX];
static int ring_size = 1, ring_count, ring_head;   /* ring_head: the newest */
static Slot *loading;                /* the state a load is putting back */
static u32 loading_n;                /* ... and the threads held for it, which copy their stacks back */
static u8 *main_scratch;
static long long saves, loads, refused, barriers;
static volatile int rb_resumed;
static double load_t0;
static int quiet;
double rb_save_ms[3];   /* the last save: hold and GPU drain, memory, in all (ms) */
double rb_save_parts[4]; long long rb_save_count;
long long rb_save_gpu_pages, rb_save_gpu_overrun;   /* (pages the GPU wrote during saves' copies, copied again; saves whose GPU log ran over) */
double rb_load_parts[6]; long long rb_load_count;   /* (run-ahead's profile: every load's hold, check and scratch stacks, GPU drain, memory, host state, in all (ms), summed) */   /* (M6: every save's parking, GPU drain, memory, in all (ms), summed; hle_rb_core.c reads and clears them) */

static ThrSave *thr_of(const Slot *s, LONG i) { return (u32)i < s->nrec && s->thr_at[i] ? &s->thr[s->thr_at[i] - 1] : NULL; }
static Slot *slot_at(int age) { return &ring[(ring_head - age + ring_size * 2) % ring_size]; }
static const Undo *undo_at(int age) { return &slot_at(age)->undo; }

/* (a load beside the GPU's queue, memory_load) The undo records of states 1..age, in that order. Phase 1, before the
 * queue is done: the content of every page not the GPU's, when the records hold nothing but content (a page committed
 * or decommitted in one of them: all of it after the queue, as before). Phase 2, after the queue and the GPU's pages:
 * the rest, in the same order (an entry of an older state still comes after a newer one's for the same page). */
static int undo_content_only(int age) {
    for (int a = 1; a <= age; a++) { const Undo *u = undo_at(a); for (u32 i = 0; i < u->n; i++) if (u->how[i] != U_CONTENT) return 0; }
    return age > 0;
}
static u64 undo_entries(int age) { u64 n = 0; for (int a = 1; a <= age; a++) n += undo_at(a)->n; return n; }
static u64 undo_beside(int age, int phase) {
    static int split;
    u64 n = 0;
    if (phase == 1) {
        split = undo_content_only(age);
        once_seen = 0;
        if (split && once_now) once_seen = undo_put_list(age, 0);
        else if (split) for (int a = 1; a <= age; a++) undo_apply(&slot_at(a)->undo, 1);
        return 0;
    }
    if (split && once_now) {
        once_seen += undo_put_list(age, 1);
        for (int a = 1; a <= age; a++) n += slot_at(a)->undo.n;
    } else for (int a = 1; a <= age; a++) { undo_apply(&slot_at(a)->undo, split ? 2 : 0); n += slot_at(a)->undo.n; }
    split = 0;
    return n;
}

/* (SSBU_RB_LOAD_UNDO_SKIP) The alias pages of the undo records of states 1..age marked in sm_uskip (on), or their marks cleared. */
static void undo_uskip_marks(int age, int on) {
    for (int a = 1; a <= age; a++) {
        const Undo *u = &slot_at(a)->undo;
        for (u32 i = 0; i < u->n; i++) {
            const u8 *p = u->cur[i];
            if (!sm_alias(p)) continue;
            u64 x = sm_ap(p);
            if (on) { if (u->part[i] == UNDO_ALL) sm_uskip[x >> 6] |= 1ull << (x & 63); } else sm_uskip[x >> 6] &= ~(1ull << (x & 63));
        }
    }
}

/* SSBU_RB_STACK_KEEP (on; 0: as before): a state's thread records and host stacks (32 KB, and some 100 KB of 25 threads' and the
 * main one's) go into one buffer the slot keeps, as the undo records' do and the kernel's snapshots (SSBU_RB_KPOOL). Before,
 * each was its own block, made at every save and freed when the state went, and the two of over 16 KB (the records, the main
 * stack) took 0.16 to 0.29 ms a save between them, by how the process's heap was left by then. */
static int stk_keep(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_STACK_KEEP"); v = !(e && *e == '0'); }
    return v;
}

/* The parked threads as a save's stack buffer was sized for them. A thread's in_park can be out of date: release() wakes it, it clears
 * the flag itself once it runs, and a hold begun before that counts it. Such a thread runs during the save and may leave its park
 * or park again between the sizing and the copies, which then went past the buffer's end. So only a thread that was counted,
 * and is parked at the same place still, is copied; another is taken as not parked: it is not in the state, whose load is then refused
 * and an older one tried (check()), as for any thread that was not in a save. */
typedef struct StkSeen { u64 rsp, base; } StkSeen;
static StkSeen stk_seen[sizeof recs / sizeof *recs];   /* (rsp 0: not counted) */
static long long stk_moved, stk_full;   /* (threads left out: moved since they were counted; no room left - never, by the sizing) */
static void stk_left_out(long long *n, u32 i, const char *why) {
    if (++*n <= 10 || !(*n % 100)) fprintf(stderr, "[rb] save %lld: thread %u left out of the state: %s (%lld times so far)\n", saves + 1, i, why, *n);
}

static void slot_free(Slot *s) {
#ifdef SSBU_STORE_MARKS
    rb_look_end();
    if (lk_undo == &s->undo) lk_undo = NULL;
#endif
    if (s->freed) fprintf(stderr, "[rb] DOUBLE slot_free: slot %d, have %d, head %d, count %d, size %d, net %p\n",
                          (int)(s - ring), s->have, ring_head, ring_count, ring_size, s->net);
    s->freed = 1;
    gdef_settle();
    if (!s->stk) { for (u32 i = 0; i < s->nthr; i++) free(s->thr[i].stack); free(s->thr); }
    s->thr = NULL; s->nthr = s->nrec = 0;
    free(s->fs); s->fs = NULL;
    kernel_rb_free(s->kernel); fiber_rb_free(s->fibers); setjmp_rb_free(s->setjmps); free(s->vi); free(s->audio); free(s->net); ipc_rb_free(s->ipc); if (!s->stk) free(s->main_stack); rb_map_free(s->map);
    s->kernel = s->fibers = s->setjmps = s->vi = s->audio = s->ipc = s->map = NULL; s->main_stack = NULL; s->net = NULL;
    undo_empty(&s->undo);
    s->have = 0;
}

/* Blocks given back above what the last saves needed: every UNDO_WINDOW saves twice the most that all records held at once in that
 * window and the one before it is kept. A few frames that needed far more (a stage's load, a burst of effects) give their
 * memory back some seconds later, not never. (SSBU_RB_UNDO_POOL=0: each record twice the largest one.) */
#define UNDO_WINDOW 300
static u32 undo_hw[2];
static int undo_seen;
static long long undo_trims;
static void undo_window(u32 n) {
    if (undo_pool()) n = undo_out * UNDO_STEP;
    if (n > undo_hw[0]) undo_hw[0] = n;
    if (++undo_seen < UNDO_WINDOW) return;
    u32 hw = undo_hw[0] > undo_hw[1] ? undo_hw[0] : undo_hw[1];
    u32 keep = hw * 2 > hw ? hw * 2 : hw;
    if (!undo_pool()) for (int i = 0; i < ring_size; i++) undo_back(&ring[i].undo, keep);
    long long over = undo_pool() ? undo_committed - keep : (long long)undo_nfree * UNDO_STEP;
    if (over > 0) { undo_give((u32)(over / UNDO_STEP)); undo_trims++; }
    undo_hw[1] = undo_hw[0]; undo_hw[0] = 0; undo_seen = 0;
}

/* (hle_rb_core.c: a line now and then) What the states hold: the shadow (one copy of guest memory: the newest state),
 * the older states' undo records, and their host state (thread stacks). */
unsigned rb_ring_memory(char *buf, size_t size) {   /* (returns: MB committed in all) */
    u64 present = 0, stacks = 0, entries = 0, used = 0, unc = 0;
    for (u32 i = 0; i < nchunks; i++) {
        const Chunk *c = chunk_map[chunk_ids[i]];
        for (u32 w = 0; w < CH_PAGES / 64; w++) present += (u64)__popcnt64(c->present[w]);
        if (sm_unc && c->kind == K_ALIAS) for (u32 w = 0; w < CH_PAGES / 64; w++) unc += (u64)__popcnt64(sm_unc[(sm_ap(c->base) >> 6) + w]);
    }
    for (int a = 0; a < ring_count; a++) {
        const Slot *t = slot_at(a);
        used += undo_used(&t->undo);
        stacks += t->main_n;
        for (u32 i = 0; i < t->nthr; i++) stacks += t->thr[i].n;
    }
    for (int i = 0; i < RING_MAX; i++) entries += (u64)ring[i].undo.acap * (sizeof(u8 *) + 1 + 2 + 4);
    long long wr = wr_same + wr_diff;
    snprintf(buf, size, "shadow %llu MB committed (%u chunks of 2 MB; %llu MB of pages present, %llu MB of them shared with memory: %lld copies made "
             "again, %lld lost); %d states: undo records %llu MB in use, %llu MB committed (%llu MB of entry lists, %lld trims), host stacks %llu MB; "
             "written pages found unchanged at a save %lld of %lld (%.1f%%: no undo entry); "
             "more memory changes than the list's %d: %lld times settled by their pages (%lld pages), %lld times by walking everything",
             ((unsigned long long)nchunks * CH_PAGES - unc) >> 8, nchunks, present >> 8, (unsigned long long)lazy_pages >> 8, lazy_filled, lazy_lost, ring_count,
             used >> 8, (unsigned long long)undo_committed >> 8, entries >> 20, undo_trims, stacks >> 20, wr_same, wr, wr ? 100.0 * (double)wr_same / (double)wr : 0.0,
             RB_CHANGES, ovf_by_bits, ovf_pages, ovf_walks);
    return (unsigned)(((((u64)nchunks * CH_PAGES - unc + (u64)undo_committed) << 12) + entries + stacks) >> 20);
}

/* Keeps the newest `keep` states (the rest dropped). */
static void ring_keep(int keep) {
    while (ring_count > keep) { slot_free(slot_at(ring_count - 1)); ring_count--; }
}

/* The stack buffers of the slots that hold no state given back: a fight is over (hle_rb_core.c), or the ring changes size. */
void rb_stacks_release(void) {
    for (int i = 0; i < RING_MAX; i++)
        if (!ring[i].have) { free(ring[i].stk); ring[i].stk = NULL; ring[i].stk_cap = 0; }
}

/* N states (1..64), before the first save. */
void rb_ring_size(int n) {
#ifdef SSBU_STORE_MARKS
    rb_look_end();
#endif
    if (n < 1) n = 1;
    if (n > RING_MAX) n = RING_MAX;
    ring_keep(0);
    rb_stacks_release();
    ring_size = n; ring_head = 0;
}
int rb_ring_count(void) { return ring_count; }
/* (set before rb_save: the tag the state gets) */
u32 rb_save_tag;
/* The newest state tagged at or before `target` (tags rise with age going down): its age, and its
 * tag in *tag; -1 if none. */
int rb_ring_find(u32 target, u32 *tag) {
    for (int a = 0; a < ring_count; a++)
        if (slot_at(a)->tag <= target) { *tag = slot_at(a)->tag; return a; }
    return -1;
}
/* Why the state `age` saves ago can never be loaded again, NULL when it can or may (nobody is held for the question). */
const char *kernel_rb_never(const void *p);
const char *rb_ring_never(int age) {
    if (age < 0 || age >= ring_count) return "no such state";
    const Slot *s = slot_at(age);
    const char *why = kernel_rb_never(s->kernel), *e = why ? NULL : getenv("SSBU_RB_FS_LOAD");
    if (!why && !(e && *e == '1') && fs_rb_closed_since(s->fs_mark, s->fs)) why = "a game file open at the save was closed since";
    return why;
}
/* (the main thread, at its safe points) The guest threads that ended and that no state kept has alive any more: their host threads go
 * (kernel.c, "late ends"). Not while a save keeps the threads held for the load that follows. */
static int held;   /* (below) */
void rb_ring_let_go(void) {
    if (!kernel_rb_leaving() || held) return;
    void *states[RING_MAX];
    int n = 0;
    for (int a = 0; a < ring_count; a++) if (slot_at(a)->kernel) states[n++] = slot_at(a)->kernel;
    kernel_rb_let_go(states, n);
}
/* (the GO! freeze) every saved state let go; the copy of memory (the shadow) stays as at the last save, so the next save
 * copies only what changed since. A fight's states are of no use once it is over, and a state kept from before the
 * fight made the first save of the next one copy undo pages for all of memory (twopc14: 546 395 of them, 935 ms). */
void rb_ring_drop(void) { while (ring_count) { slot_free(slot_at(ring_count - 1)); ring_count--; } rb_ring_let_go(); nv_rb_closed_drop(); }
/* (guest threads held, or nothing of the states touched yet) The deferred part of the last save done. */
static void gdef_settle(void) {
    if (!gdef.on) return;
    double t = now_ms();
    gpu_queue_after_wait();
    rb_gdef_wait_ms += now_ms() - t;
    gdef.on = 0;
    rb_gdef_pages += gdef.pages;
    if (gdef.lost || gdef.overrun) {
        /* (an undo entry it could not make, or its log ran over: the newest state may lack some of the GPU's bytes and
         * the older ones their undo entries - all dropped, as when memory runs out for an undo record) */
        rb_gdef_lost++;
        if (rb_gdef_lost <= 5) fprintf(stderr, "[rb] save: the GPU's bytes after the save %s: the states kept are dropped\n", gdef.overrun ? "ran over their log" : "lacked undo room");
        while (ring_count) { Slot *z = slot_at(ring_count - 1); ring_count--; slot_free(z); }
    }
}
#ifdef SSBU_STORE_MARKS
#include "hle_rb_look.h"
#endif
/* ---- THE COPY GIVEN BACK ONCE AN ONLINE MATCH IS OVER ---- (SSBU_RB_SHADOW_DROP, on unless 0: as before)
 * The states go at the match's end (rb_ring_drop), but the copy of memory they were built on stayed, for the next match to
 * refresh: nearly all of it shared with memory then (sm_lazy), and each page the menus and the next loading wrote first got
 * its own copy again (a fault, 4 KB more of memory in use), page after page until the next match with rollback - measured,
 * one online match and then fights without rollback: 254 MB of copies at the match's end, 802 to 822 MB later, and 232 MB of
 * undo records that nothing uses. Now, with no state kept and the state map off, the alias area's copy is given up whole: its
 * copies and the undo records given back, a little at every safe point outside a fight (rb_shadow_drop_step), and the next save
 * is a first save again (memory_save, lazy_first). That is the next match's set-up, under its loading screen, which took a
 * refresh there before. The other areas' copies (heap, stacks, modules: some 50 MB) stay, the next first save copies over them.
 * The shared pages stay read-only and marked, as after any fight; one that is written is opened with no copy made
 * (sdrop_nocopy), and the first save takes those nothing has written as they are. Opened all at once, as the first version did
 * (=2), they cost some 100 ms, and with 2 GB writable the search for the results' countdown (hle_rb_core.c), which looks through
 * writable memory, read all of the heap: 0.5 GB never used before came into memory, and each search took 210 ms, not 70.
 * Between two steps a chunk has its copies or not, which nothing looks at until the next save; that one does what is left
 * first. Only at a match's end (hle_rb_core.c), never because no state is alive: the copies taken before a fight keep none
 * either, and are what the next one refreshes. */
#define SDROP_STEP 48   /* (chunks of 2 MB a step) */
static int sdrop_want = -1, sdrop_run;
static u32 sdrop_chunk;
static struct { u64 opened, copies; long long undo; int steps; double ms, worst; } sdrop;
int rb_shadow_drop_on(void) {
    if (sdrop_want < 0) { const char *e = getenv("SSBU_RB_SHADOW_DROP"); sdrop_want = !e || !*e ? 1 : *e == '0' ? 0 : *e == '2' ? 2 : 1; }
    return sdrop_want;
}
/* One alias chunk: no page of it present, every copy of it given back; =2: none cold or shared either. (sm_lock: a thread that
 * writes a cold page meanwhile waits in sm_fault, finds it not cold any more and writable, and goes on.) */
static void sdrop_one(Chunk *c) {
    u64 b = sm_ap(c->base), cold[CH_PAGES / 64], lazy = 0;
    AcquireSRWLockExclusive(&sm_lock);
    if (sdrop_nocopy) {
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            u64 i = (b >> 6) + w;
            sdrop.copies += 64 - (u64)__popcnt64(sm_unc[i]);
            sm_hot[i] = 0;
            if (sm_near) sm_near[i] = 0;
            sm_unc[i] = ~0ull;
            c->present[w] = c->pushed[w] = 0;
        }
        copy_give(c->copy, 1ull << CH_SHIFT);
        ReleaseSRWLockExclusive(&sm_lock);
        return;
    }
    for (u32 w = 0; w < CH_PAGES / 64; w++) {
        u64 i = (b >> 6) + w;
        cold[w] = sm_cold[i];
        lazy += (u64)__popcnt64(sm_lazy[i]);
        sdrop.copies += 64 - (u64)__popcnt64(sm_unc[i]);
        sm_cold[i] = sm_lazy[i] = sm_hot[i] = 0;
        if (sm_near) sm_near[i] = 0;
        sm_unc[i] = ~0ull;
        c->present[w] = c->pushed[w] = 0;
    }
    sm_opening(b);   /* (the marks first, then the count, then writable: see sm_opens) */
    for (u32 k = 0; k < CH_PAGES;) {
        if (!sm_bit(cold, k)) { k++; continue; }
        u32 e = k;
        while (e < CH_PAGES && sm_bit(cold, e)) e++;
        sm_protect(c->base + ((u64)k << 12), (u64)(e - k) << 12, PAGE_READWRITE);
        sdrop.opened += e - k;
        k = e;
    }
    copy_give(c->copy, 1ull << CH_SHIFT);
    InterlockedExchangeAdd64(&lazy_pages, -(LONG64)lazy);
    ReleaseSRWLockExclusive(&sm_lock);
}
static void sdrop_chunks(u32 n) {
    for (; n && sdrop_chunk < nchunks; sdrop_chunk++) {
        Chunk *c = chunk_map[chunk_ids[sdrop_chunk]];
        if (c->kind == K_ALIAS) { sdrop_one(c); n--; }
    }
}
static void sdrop_over(const char *how) {
    sdrop_run = 0;
    fprintf(stderr, "[rb] the match is over, its copy of memory given up%s: %llu MB of copies and %lld MB of undo records given back, %llu MB writable again, in %d steps: %.1f ms, the longest %.1f ms\n",
            how, sdrop.copies >> 8, sdrop.undo >> 8, sdrop.opened >> 8, sdrop.steps, sdrop.ms, sdrop.worst);
}
/* (hle_rb_core.c, each safe point outside a fight) The undo records' blocks, then chunks, 2 MB at a time until 1.5 ms are gone: some
 * 100 safe points in all. The results are loaded some 110 after the fight's end, and both are the system's again by then: with them
 * still there that loading was a match's highest memory in use (a Mac: 5.13 GB, 0.41 of copies and 0.26 of empty records). */
void rb_shadow_drop_step(void) {
    if (!sdrop_run) return;
#ifdef __linux__
    if (__atomic_load_n(&gpu_apart_on, __ATOMIC_ACQUIRE)) return;   /* (a frame drawn apart asks which pages are in the states: its writes would go into memory) */
#endif
    static double most = -1;   /* (SSBU_RB_SHADOW_DROP_MS: ms a step, 1.5; 0: 16 MB of blocks and SDROP_STEP chunks whatever they take, up to 30 ms) */
    if (most < 0) { const char *e = getenv("SSBU_RB_SHADOW_DROP_MS"); most = e && *e ? atof(e) : 1.5; if (!(most >= 0)) most = 1.5; }
    double t = now_ms();
    long long had = undo_committed;
    if (most > 0) {   /* (2 MB at a time: two blocks, or a chunk) */
        do {
            if (undo_nfree) undo_give(2); else sdrop_chunks(1);
        } while ((undo_nfree || sdrop_chunk < nchunks) && now_ms() - t < most);
    } else undo_give(16);
    sdrop.undo += had - undo_committed;
    if (most <= 0) sdrop_chunks(SDROP_STEP);
    t = now_ms() - t;
    sdrop.ms += t; sdrop.steps++;
    if (t > sdrop.worst) sdrop.worst = t;
    if (!undo_nfree && sdrop_chunk >= nchunks) sdrop_over("");
}
/* (memory_save, before a first save) What is left of it, at once; the undo records' blocks not reached yet are kept, for that
 * save's states. */
static void sdrop_rest(void) {
    if (!sdrop_run) return;
#ifdef __linux__
    while (__atomic_load_n(&gpu_apart_on, __ATOMIC_ACQUIRE)) YieldProcessor();   /* (as in the step; long over by then) */
#endif
    double t = now_ms();
    sdrop_chunks(nchunks);
    sdrop.ms += now_ms() - t;
    sdrop_over(" (the end of it at the next first save)");
}
/* (hle_rb_core.c, an online match is over) 1: begun. Not with a state kept, a hold or the state map on; not without the shared
 * first save either (SSBU_RB_LAZY_FIRST=0): the next one would copy all of memory, 2 GB. */
int rb_shadow_drop(void) {
    if (!rb_shadow_drop_on() || !shadow_ok || sm_on || held || !lazy1_on() || !sm_cold || !sm_lazy || !sm_unc) return 0;
    gdef_settle();
    if (ring_count) return 0;
    shadow_ok = 0;
    undo_hw[0] = undo_hw[1] = 0; undo_seen = 0;
    for (int i = 0; i < RING_MAX; i++) {   /* (no state is kept: every block is free, and the lists go) */
        Undo *u = &ring[i].undo;
        undo_back(u, 0);
        free(u->cur); free(u->how); free(u->part); free(u->at); u->cur = NULL; u->how = NULL; u->part = NULL; u->at = NULL; u->acap = 0;
    }
    memset(&sdrop, 0, sizeof sdrop);
    sdrop_run = 1; sdrop_chunk = 0;
    AcquireSRWLockExclusive(&sm_lock);
    sdrop_nocopy = sdrop_want != 2;
    ReleaseSRWLockExclusive(&sm_lock);
    return 1;
}
/* (M7) the logic frame of the state `age` saves back; 0: none */
u32 rb_ring_tag(int age) { return age >= 0 && age < ring_count ? slot_at(age)->tag : 0; }
/* (hle_rb_core.c) The guest threads held in that state but the saving one: a load needs as many (check) */
u32 rb_ring_threads(int age) { return age >= 0 && age < ring_count ? slot_at(age)->threads : 0; }
void rb_quiet(int q) { quiet = q; }

static void finish_load(void);

/* M4: a rollback saves the frame it is in and loads an older one at once. rb_keep_hold_next():
 * the next save leaves every guest thread held, and the load that follows takes them as they
 * are: no second hold, and no memory sync (nothing ran between). rb_release_held(): no load after
 * all. */
static int keep_hold, held;
static u32 held_n;
void rb_keep_hold_next(void) { keep_hold = 1; }
void rb_release_held(void) { memory_untouched = 0; if (held) { held = 0; release(); } }   /* (memory_untouched: also after a refused load) */

/* The stack pointers in use now: this thread's and every parked thread's (where it parked). */
static u32 live_stacks(void *self, u64 *live) {
    volatile u64 here = (u64)(uintptr_t)&here;
    u32 n = 0;
    live[n++] = here;
    for (LONG i = 0, nr = rec_count(); i < nr; i++)
        if (!rec_gone[i] && recs[i]->kthread != self && parked(recs[i])) live[n++] = ctx_of(recs[i])->Rsp;
    return n;
}

static void step(const char *what) {   /* (a load's progress, for a crash in the middle of one) */
    if (quiet) return;
    fprintf(stderr, "[rb] load: %s (%.0f ms)\n", what, now_ms() - load_t0);
    fflush(stderr);
}

/* A save at the safe point: 1 saved, 0 not (no hold), 2 a load came back here (to the state this
 * call saved). (noinline: its frame is the one a load returns into) */
/* (run-ahead: rb_save_home_only) A parked thread on a job's fiber, not its own. */
static int away_from_home(void *self) {
    for (LONG i = 0, nr = rec_count(); i < nr; i++)
        if (!rec_gone[i] && recs[i]->kthread != self && parked(recs[i]) && recs[i]->fiber != recs[i]->home) return 1;
    return 0;
}
/* Run-ahead sets it: a save only with every guest thread on its own fiber. A state saved with a thread
 * in the middle of a job could not be loaded once the job was over ("on another fiber than at the
 * save"), and run-ahead then kept its predicted frames as real ones: the game a logic frame off (2 in
 * 1,700 frames with run-ahead 2, and with 1 too once the savestates got faster). The threads are let go
 * and held again until the job is done, up to SSBU_RB_SAVE_RETRY_MS (default 4); else no save (run-ahead
 * makes that frame a normal one, which changes nothing). */
int rb_save_home_only;
long long rb_save_away_waits, rb_save_away_refused;
int (*rb_save_gate)(void);         /* (run-ahead sets it for its saves: 0 = not now, the save refused) */
long long rb_save_gate_refused;
static double load_last[5];
static int load_prof;   /* (the load under way is profiled: rb_prof) */   /* (the last load: hold, check and scratch stacks, GPU drain, host state, when the stacks went back) */
__declspec(noinline) int rb_save(Cpu *c, u64 frame) {
    u32 n;
    double t0 = now_ms();
    { extern volatile int dcd_held_flag; if (!dcd_held_flag) { void kernel_dcd_hold(int on); kernel_dcd_hold(1); } }   /* (kernel.c SSBU_DCDEFER_ALL: what was kept outside a fight, let go before a state sees it) */
    /* (r16_3: a guest thread that would not park cost the full limit, 500 ms, at every save: 70 frames of a fight at a
     * frame a second, and the other player gave this one up. After a save the threads didn't stop for, the next ones
     * wait SAVE_AGAIN_MS at most until one holds them. Loads keep the full limit.) */
#define SAVE_AGAIN_MS 30.0
    static u32 save_fails;
    double quick = rb_park_quick_ms;
    if (save_fails && quick <= 0) rb_park_quick_ms = SAVE_AGAIN_MS;
#ifdef __linux__
    hold_asleep = !keep_hold;   /* (a load straight after it needs them awake) */
#endif
    int held = hold(c->thread, &n);
#ifdef __linux__
    hold_asleep = 0;
#endif
    rb_park_quick_ms = quick;
    if (!held) {
        if (quick <= 0 && ++save_fails % 60 == 0) fprintf(stderr, "[rb] hold: %u saves in a row the threads didn't stop for\n", save_fails);
        refused++;
        return 0;
    }
    if (quick <= 0) save_fails = 0;
    /* (net rollback too, SSBU_RB_SAVE_HOME=0: not. A state saved with a thread in a job could not be loaded once the job
     * was over - "thread 2 was on a job's fiber at the save" - and at a fight's start (link-pikachu, logic frame 11)
     * every state kept was such a one: 10 loads refused, then a wrong guess with no state before it, a desync.) */
    static int save_home = -1;
    if (save_home < 0) { const char *e = getenv("SSBU_RB_SAVE_HOME"); save_home = !(e && *e == '0'); }
    if ((rb_save_home_only || save_home) && away_from_home(c->thread)) {
        static double retry_ms = -1;
        if (retry_ms < 0) { const char *e = getenv("SSBU_RB_SAVE_RETRY_MS"); retry_ms = e && *e ? atof(e) : 4; }
        rb_save_away_waits++;
        double tr = now_ms();
        int away = 1;
        while (away && now_ms() - tr < retry_ms) {
            release();
            SwitchToThread();
            /* (the hold itself bounded by what is left of the retry: a hold may wait up to SSBU_RB_PARK_MS, 500) */
            double q = rb_park_quick_ms, left = retry_ms - (now_ms() - tr);
            rb_park_quick_ms = left > 0.5 ? left : 0.5;
            int ok = hold(c->thread, &n);
            rb_park_quick_ms = q;
            if (!ok) { refused++; rb_save_away_refused++; return 0; }
            away = away_from_home(c->thread);
        }
        if (away) { refused++; rb_save_away_refused++; release(); return 0; }
    }
    /* (run-ahead: the task workers' jobs, hle_rb_core.c ra_jobs_idle - checked with every thread held) */
    if (rb_save_gate && !rb_save_gate()) { refused++; rb_save_gate_refused++; release(); return 0; }
    /* The GPU's queue: what was submitted before the save writes guest memory (semaphores, uploads, copies) as it
     * runs, and the state is memory with all of it done. It was drained before the copies: 2.5 ms a save on
     * average (14 with the PC busy), the copies waiting for the frame before's drawing. Now the copies run beside it
     * and the pages it wrote meanwhile are copied again once it is done (gpu_pages_again). Drained first still: the
     * first save (the whole layout), the one that turns the state map on (pages made read-only under the GPU's
     * writes), and with SSBU_RB_SAVE_DRAIN=1. */
    static int drain_first = -1;
    if (drain_first < 0) { const char *e = getenv("SSBU_RB_SAVE_DRAIN"); drain_first = e && *e == '1'; }
    int drain_now = drain_first || !gpu_threaded() || !shadow_ok || (sm_wanted_fight && !sm_on && sm_want > 0);
    double tp = now_ms();
    u64 gpu_mark = gpu_queue_mark(), gpu_log = gpu_rb_written_count();   /* (nothing more is queued: every guest thread is held) */
    u64 gpu_bytes = gpu_rb_bytes_cut();   /* (the GPU's bytes from here on: what the save puts in later, gdef) */
    if (drain_now) gpu_queue_drain();
    double t1 = now_ms();
    rb_save_parts[0] += tp - t0; rb_save_parts[1] += t1 - tp;
    int prof_on = shadow_ok && sm_on;   /* (rb_prof: a fight's save, the state map on) */
    if (ring_count == ring_size) { slot_free(slot_at(ring_count - 1)); ring_count--; }   /* (the oldest) */
    double tm0 = now_ms();
    Slot *prev = ring_count ? slot_at(0) : NULL;
    Slot *s = &ring[ring_count ? (ring_head + 1) % ring_size : ring_head];
    s->freed = 0;
    RtlCaptureContext(&s->main);
    if (rb_resumed) { rb_resumed = 0; finish_load(); return 2; }
#ifdef SSBU_STORE_MARKS
    lk_stays = lk_take(prev ? &prev->undo : NULL);
    if (!lk_stays)
#endif
    if (prev) undo_empty(&prev->undo);
    undo_to = prev ? &prev->undo : NULL;
#ifdef __linux__
    __atomic_fetch_add(&rb_apart_saved, 1, __ATOMIC_RELAXED);
#endif
    int barrier = 0;
    if (!memory_save(&barrier)) { undo_to = NULL; release(); return 0; }
    double tw = now_ms();
    if (prof_on) {
        memset(ps_t, 0, sizeof ps_t);
        prof_sync_parts(ps_t, 1);
        ps_t[PS_HOLD] = tp - t0; ps_t[PS_GPU] = t1 - tp; ps_t[PS_RING] = tm0 - t1;
        double in = 0; for (int i = PS_PRE; i < PS_MEMREST; i++) in += ps_t[i];
        ps_t[PS_MEMREST] = tw - tm0 - in;
        psv.cnt[PC_HOT] += mstat.steady; psv.cnt[PC_COPIED] += mstat.pages; psv.cnt[PC_UNDO] += prev ? prev->undo.n : 0;
        psv.cnt[PC_COOLED] += mstat.cooled; psv.cnt[PC_COOLCMP] += mstat.cool_cmp; psv.cnt[PC_COOLPROT] += mstat.cool_prot;
    }
    /* (the fight's state map with the GPU's memory left out, SSBU_RB_SKIP_GPU: the GPU writes nothing the state holds,
     * so the save neither waits for it nor copies anything again) */
    int gpu_free = 0;   /* (the GPU's written pages are in the state: waited for, as when every page was in) */
    if (gdef_want < 0) { const char *e = getenv("SSBU_RB_SAVE_GPU"); gdef_want = !(e && !strcmp(e, "wait")); }
    if (prev) undo_window(undo_used(&prev->undo));   /* (before the GPU's bytes go in: their undo entries are the new state's) */
    int reprot_now = sm_on && gpu_reprotect > 0 && fight_saves > 0 && fight_saves % gpu_reprotect == 0 && !drain_now;
    if (!drain_now && !gpu_free && gdef_want && !reprot_now) {   /* (the GPU's bytes later, on its thread; not while the
                                                                  * GPU's pages are protected again below) */
        gdef.from = gpu_bytes; gdef.undo = undo_to; gdef.lost = gdef.overrun = 0; gdef.bytes = gdef.pages = 0;
        rb_gdef_saves++;
        if (gpu_queue_after(gpu_mark, gdef_apply)) gdef.on = 1;
        else { gdef_apply(); rb_gdef_inline++; gdef.on = 1; gdef_settle(); }   /* (that work had run already) */
    } else if (!drain_now && !gpu_free) {
        gpu_queue_wait(gpu_mark);
        double tg = now_ms();
        u64 again;
        if (!gpu_pages_again(gpu_log, &again)) { rb_save_gpu_overrun++; again += gpu_pages_all(); }
        rb_save_gpu_pages += again;
        if (undo_lost) barrier = 1;   /* (an undo entry it could not make: the older states go, as memory_save says) */
        rb_save_parts[1] += tg - tw;   /* (the GPU drain's part: what was left of it after the copies) */
        mstat.ms += now_ms() - tg;
    }
    memory_check_after_save();
    rb_map_census_end();
    if (reprot_now) gpu_reprotect_now();
    undo_to = NULL;
    if (barrier && ring_count) { ring_keep(0); barriers++; }   /* (s is not among them: it was free) */
    double th0 = now_ms();
    static u64 live[KERNEL_THREADS + 1];   /* (the main thread's alone) */
    u64 fib_bytes; u32 suspended, jmps, in_use;
    u32 nlive = live_stacks(c->thread, live);
    s->kernel = kernel_rb_save();
    double th1 = now_ms();
    s->fibers = fiber_rb_save(&fib_bytes, &suspended, live, nlive, &in_use);
    double th2 = now_ms(), tx[7];
    s->setjmps = setjmp_rb_save(&jmps); tx[0] = now_ms();
    s->vi = vi_rb_save(); tx[1] = now_ms();
    s->audio = audio_rb_save(); tx[2] = now_ms();
    s->net = net_rb_save(); tx[3] = now_ms();
    s->ipc = ipc_rb_save(); tx[4] = now_ms();
    s->map = rb_map_save(ring_count ? slot_at(ring_count - 1)->map : NULL);   /* (the oldest state kept besides this one) */
    tx[5] = now_ms();
    nv_rb_closed_save(s->nv_files);
    rb_movie_save(&s->movie);
    s->fs_mark = fs_rb_mark();
    s->fs = fs_rb_save(); tx[6] = now_ms();
    if (prof_on) for (int i = 0; i < 7; i++) psx[i] += tx[i] - (i ? tx[i - 1] : th2);
    double th3 = now_ms();
    u64 thread_bytes = 0;
    s->threads = 0;
    s->nrec = (u32)rec_count(); s->nthr = 0;
    for (u32 i = 0; i < s->nrec; i++) s->thr_at[i] = rec_gone[i] ? 0 : (u16)++s->nthr;
    s->main_base = stack_base();
    s->main_n = s->main_base - s->main.Rsp;
    u8 *at = NULL, *end = NULL;
    u64 stacks_n = 0;
    for (u32 i = 0; i < s->nrec; i++) {   /* (each thread's place read once, here: stk_seen) */
        if (!s->thr_at[i]) continue;
        stk_seen[i].rsp = 0;
        if (recs[i]->kthread == c->thread || !parked(recs[i])) continue;
        stk_seen[i].base = recs[i]->base; stk_seen[i].rsp = ctx_of(recs[i])->Rsp;
        stacks_n += (stk_seen[i].base - stk_seen[i].rsp + 15) & ~15ull;
    }
    if (stk_keep()) {
        u64 recs_n = (s->nthr * sizeof *s->thr + 15) & ~15ull, need = recs_n + stacks_n + s->main_n;
        if (need > s->stk_cap) {   /* (half as much again: the stacks differ by some KB from save to save) */
            free(s->stk);
            s->stk_cap = need + need / 2;
            s->stk = malloc(s->stk_cap);
        }
        at = s->stk;
        if (at) { end = at + s->stk_cap; s->thr = (ThrSave *)at; memset(at, 0, recs_n); at += recs_n; }
    }
    if (!at) s->thr = calloc(s->nthr ? s->nthr : 1, sizeof *s->thr);
    for (u32 i = 0; i < s->nrec; i++) {
        if (!s->thr_at[i]) continue;
        RbThread *t = recs[i];
        if (t->kthread == c->thread) continue;
        if (!stk_seen[i].rsp) { if (parked(t)) stk_left_out(&stk_moved, i, "it parked after the buffer was sized"); continue; }
        ThrSave *ts = thr_of(s, i);
        ts->saved = *ctx_of(t); ts->asleep = asleep_here(t); ts->saved_base = t->base; ts->saved_fiber = t->fiber;
        if (!parked(t) || ts->saved.Rsp != stk_seen[i].rsp || ts->saved_base != stk_seen[i].base) { stk_left_out(&stk_moved, i, "it ran on since it was counted"); continue; }
        ts->n = ts->saved_base - ts->saved.Rsp;
        if (at) {
            u64 room = (ts->n + 15) & ~15ull;
            if (room + s->main_n > (u64)(end - at)) { stk_left_out(&stk_full, i, "no room in the stack buffer"); continue; }
            ts->stack = at; at += room;
        } else ts->stack = malloc(ts->n);
        memcpy(ts->stack, (void *)(uintptr_t)ts->saved.Rsp, ts->n);
        ts->in_save = 1;
        thread_bytes += ts->n;
        s->threads++;
    }
    s->main_frame = frame; s->main_fiber = current_fiber();
    s->main_stack = at ? at : malloc(s->main_n);
    memcpy(s->main_stack, (void *)(uintptr_t)s->main.Rsp, s->main_n);
    if (!main_scratch) main_scratch = VirtualAlloc(NULL, SCRATCH, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    s->have = 1; s->seq = ++saves; s->tag = rb_save_tag;
    ring_head = (int)(s - ring); ring_count++;
    rb_keep_fibers = 1;
    double th4 = now_ms();
    if (keep_hold) { keep_hold = 0; held = 1; held_n = n; memory_untouched = 1; }   /* (a load follows at once: rb_load_age) */
    else release();
    double total = now_ms() - t0;
    if (prof_on) {
        ps_t[PS_AFTER] = th0 - tw; ps_t[PS_KERNEL] = th1 - th0; ps_t[PS_FIBERS] = th2 - th1; ps_t[PS_HOSTO] = th3 - th2; ps_t[PS_STACKS] = th4 - th3;
        ps_t[PS_RELEASE] = t0 + total - th4; ps_t[PS_ALL] = total;
        for (int i = 0; i < PS_N; i++) psv.ms[i] += ps_t[i];
        psv.n++; prof_hist(psv.hist, total);
        if (put_side >= 0) { for (int i = 0; i < PS_N; i++) psv_side[put_side].ms[i] += ps_t[i]; psv_side[put_side].n++; }
    } else psv.skipped++;
    rb_save_ms[0] = t1 - t0; rb_save_ms[1] = mstat.ms; rb_save_ms[2] = total;   /* (hle_rb_core.c's profile of re-run frames) */
    rb_save_parts[2] += mstat.ms; rb_save_parts[3] += total; rb_save_count++;
    /* (M6: a slow save logged at most once in 60. PC 2's saves were nearly all over 8 ms at delay 1, and each
     * logged one walked every page bit for the line (present_runs, ~500 000 pages) on top: twopc20, 3330 of
     * 5715 saves logged. The net work line has every save's parts, a second at a time.) */
    static long long slow_logged;
    int slow = total > 8 && (saves - slow_logged >= 60 || total > 100);   /* (over 100 ms, a stop the player sees: always) */
    if (slow) slow_logged = saves;
    if (!quiet || slow || barrier || !(saves % 600)) {
        present_runs();
        fprintf(stderr, "[rb] SAVE %lld: memory: %llu pages copied (%llu MB; layout walk %u, %llu pages committed or decommitted; undo %u pages) in %.1f ms "
                "[layout %.1f, alias stamps %.1f, alias pages %.1f, watched %.1f, (de)commits %.1f, compared %.1f, steady compared %.1f, streaks %.1f]%s; state map %llu hot pages (%llu steady; %lld became steady, %lld no longer), %llu calls; GPU memory: %llu hot asked, %llu steady, %llu copied%s; %lld pages made cold again (%lld changed meanwhile, left hot); GPU allocations %u, %lld found written by the CPU, %lld pages made read-only again, %lld left the left-out set\n", saves,
                mstat.pages, mstat.pages >> 8, mstat.whole, mstat.whole_pages, prev && !barrier ? prev->undo.n : 0, mstat.ms,
                mstat.t[0], mstat.t[1], mstat.t[2], mstat.t[3], mstat.t[4], mstat.t[5], mstat.t[6], mstat.t[7], barrier ? " (new memory runs: older states dropped)" : "", mstat.hot, mstat.steady, sm_promoted, sm_demoted, mstat.calls, mstat.g_hot, mstat.g_steady, mstat.g_copied, skip_gpu > 0 ? " (left out)" : "", sm_cooled, sm_cool_back, nal, al_found, gpu_reprotected, skip_left);
        if (ph_on > 0) fprintf(stderr, "[rb] SAVE %lld: steady pages by their hash so far: %lld equal, %lld different, %lld compared byte for byte, %lld hashes set\n", saves, (long long)ph_n[0], (long long)ph_n[1], (long long)ph_n[2], (long long)ph_n[3]);
        fprintf(stderr, "[rb] SAVE %lld: %.1f ms (hold %.1f ms): guest memory %llu MB in %u regions; %u other threads (%llu KB of host stack), "
                "main stack %llu KB (%#llx..%#llx, host thread %lu); %u switched-away fibers (%llu KB), %u more on stacks in use; %u setjmp records; "
                "%d of %d states kept\n",
                saves, total, t1 - t0, mem_bytes >> 20, nregions, s->threads, thread_bytes >> 10, s->main_n >> 10,
                s->main.Rsp, s->main_base, GetCurrentThreadId(), suspended, fib_bytes >> 10, in_use, jmps, ring_count, ring_size);
    }
    return 1;
}

static void main_on_scratch(void *unused) {
    (void)unused;
    memcpy((void *)(uintptr_t)loading->main.Rsp, loading->main_stack, loading->main_n);
    rb_resumed = 1;
    limits_own();
    RtlRestoreContext(&loading->main, NULL);
}

static const char FIBER_MISMATCH[] = "a guest thread is on another fiber than at the save";
static char fiber_why[200];   /* (M7: which thread, and where it was and is: its own fiber or a job's) */
static int fiber_now_in_job;  /* (that thread is in a job now: waiting may see it out; one in a job at the save is past) */
static long long rb_fs_closed_loads;   /* (loads made with a game file closed since their save) */
static const char *check(Cpu *c, u64 frame, u32 n, const Slot *s) {
    extern int rb_load_anyframe;   /* (hle_rb_core.c rb_wait_point: a load from the wait for the display) */
    if (frame != s->main_frame && !rb_load_anyframe) return "the safe point's stack pointer differs from the save";
    if (current_fiber() != s->main_fiber || stack_base() != s->main_base) return "the main thread is on another fiber than at the save";
    if (n + kernel_rb_left(s->kernel) != s->threads) return "another number of guest threads than at the save";   /* (kernel.c, "late ends": one parked at its end then is not needed) */
    const char *why = kernel_rb_check(s->kernel);
    if (why) return why;
    for (LONG i = 0, nr = rec_count(); i < nr; i++) {
        if (rec_gone[i]) continue;
        RbThread *t = recs[i];
        const ThrSave *ts = thr_of(s, i);
        if (t->kthread == c->thread || !parked(t)) continue;
        if (!ts || !ts->in_save) return "a guest thread that was not in the save";
        if (t->fiber != ts->saved_fiber || t->base != ts->saved_base) {
            snprintf(fiber_why, sizeof fiber_why, "thread %ld was on %s at the save, is on %s now", (long)i,
                     ts->saved_fiber == t->home ? "its own fiber" : "a job's fiber", t->fiber == t->home ? "its own fiber" : "a job's fiber");
            fiber_now_in_job = t->fiber != t->home;
            return FIBER_MISMATCH;
        }
    }
    static u64 live[KERNEL_THREADS + 1];   /* (the main thread's alone, here and in rb_load) */
    u32 nlive = live_stacks(c->thread, live);
    why = fiber_rb_check(s->fibers, live, nlive);
    if (why) return why;
    /* a game file open at the save and closed since (hle_fs.c): its handle is gone after the load. Refused (an older
     * state is tried, as for a fiber); SSBU_RB_FS_LOAD=1: loaded anyway, counted and logged, as before */
    if (fs_rb_closed_since(s->fs_mark, s->fs)) {
        static int loose = -1;
        if (loose < 0) { const char *e = getenv("SSBU_RB_FS_LOAD"); loose = e && *e == '1'; }
        ++rb_fs_closed_loads;
        if (kernel_rb_strict() || !loose) return "a game file open at the save was closed since";
        if (rb_fs_closed_loads <= 10) fprintf(stderr, "[rb] load: a game file open at the save was closed since; loading anyway (SSBU_RB_FS_LOAD=1)\n");
    }
    return NULL;
}
/* (M7) loads refused because a thread was on another fiber, and how many a retry saved; hle_rb_core.c reports them */
long long rb_fiber_refused, rb_fiber_retried_ok;

static void host_load(HostLoad *h) {   /* (this order: the signals of what comes after the kernel wait for the load's end, kernel_rb_load) */
    const Slot *s = h->s;
    step("kernel");
    double t0 = now_ms();
    kernel_rb_load(s->kernel);
    double t1 = now_ms();
    nv_rb_closed_load(s->nv_files);
    rb_movie_load(&s->movie);
    fs_rb_load(s->fs, s->fs_mark);   /* (the RomFS handles as at the save: SSBU_RB_FS_ROM) */
    kmap_refresh();
    double t2 = now_ms();
    step("fibers");
    fiber_rb_load(s->fibers, h->live, h->nlive, &h->skipped);
    h->t[0] = t1 - t0; h->t[1] = t2 - t1; h->t[2] = now_ms() - t2;
    step("setjmp records");
    setjmp_rb_load(s->setjmps);
    step("display buffer queue");
    vi_rb_load(s->vi);
    audio_rb_load(s->audio);
    net_rb_load(s->net);
    ipc_rb_load(s->ipc);
    rb_map_load(s->map);
}

/* Back to the state saved `age` saves ago (0: the newest). Returns only if refused; otherwise the
 * game goes on from that save's rb_save call. */
void rb_load_age(Cpu *c, u64 frame, int age) {
    if (age < 0 || age >= ring_count) { fprintf(stderr, "[rb] load: no state %d saves back (%d kept)\n", age, ring_count); return; }
    Slot *s = slot_at(age);
    u32 n;
    load_t0 = now_ms();
    CRASH_NOTE(load_on = 1);
    if (held) { held = 0; n = held_n; }   /* (straight after a save that kept them held) */
    else {   /* (a hold of its own: the threads ran since any save - memory_untouched no longer holds, e.g. after a load refused with them kept) */
        memory_untouched = 0;
        gdef_hold_keeps = 1; int ok = hold(c->thread, &n); gdef_hold_keeps = 0; if (!ok) { refused++; return; }
    }
    double lt_hold = now_ms();
    int prof_on = sm_on, prof_untouched = memory_untouched;
    const char *why = check(c, frame, n, s);
    double lt_check = now_ms();
    /* M7, 4 players (4P1: 29 loads refused on PC 2, every retry the next frame too, until the guess was past the
     * states kept: a desync): a thread on another fiber than at the save may be in the middle of a job that ends in a
     * moment. The threads are let go and held again, up to SSBU_RB_LOAD_RETRY_MS (20), the game not going on
     * meanwhile. (They ran: the memory is no longer the save's own, so the load syncs it.) Only while the thread is
     * in a job now: in 4P2 all 7 were the other way (in a job at the save, on its own fiber now), which no wait mends;
     * the core then takes an older state at once. */
    if (why == FIBER_MISMATCH && !fiber_now_in_job) {
        rb_fiber_refused++;
        if (rb_fiber_refused <= 10) fprintf(stderr, "[rb] LOAD refused: %s (%s: an older state is tried)\n", why, fiber_why);
        refused++; release(); return;
    }
    if (why == FIBER_MISMATCH) {
        static double retry_ms = -1;
        if (retry_ms < 0) { const char *e = getenv("SSBU_RB_LOAD_RETRY_MS"); retry_ms = e && *e ? atof(e) : 20; }
        double tr = now_ms();
        char first[200];
        snprintf(first, sizeof first, "%s", fiber_why);
        while (why == FIBER_MISMATCH && now_ms() - tr < retry_ms) {
            memory_untouched = 0;
            release();
            SwitchToThread();
            gdef_hold_keeps = 1; int ok = hold(c->thread, &n); gdef_hold_keeps = 0;
            if (!ok) { refused++; rb_fiber_refused++; return; }
            why = check(c, frame, n, s);
        }
        if (!why) {
            rb_fiber_retried_ok++;
            if (rb_fiber_retried_ok <= 5) fprintf(stderr, "[rb] load: %s; let go and held again, it went ahead after %.1f ms\n", first, now_ms() - tr);
        } else if (why == FIBER_MISMATCH) {
            rb_fiber_refused++;
            if (rb_fiber_refused <= 10) fprintf(stderr, "[rb] LOAD refused: %s (still after %.0f ms; %s)\n", why, retry_ms, fiber_why);
            refused++; release(); return;
        }
    }
    if (why) { refused++; fprintf(stderr, "[rb] LOAD refused: %s\n", why); release(); return; }
    /* (the load goes ahead: the newest save's part the GPU thread still owes is waited for now - the load waits for that
     * work anyway, see below. Not in its hold: a save that kept the threads held comes straight here.) */
    if (gdef.on) { gdef_settle(); if (age >= ring_count) { refused++; release(); return; } }   /* (settling may drop the states) */
#ifdef SSBU_STORE_MARKS
    rb_look_end(); lk_undo = NULL;   /* (what the looks put into the newest state's record goes with this load) */
#endif
    /* every other thread onto its scratch stack */
    park_reset(copy_ev);
    on_scratch = 0;
    for (LONG i = 0, nr = rec_count(); i < nr; i++) if (!rec_gone[i]) { recs[i]->abort = 0; recs[i]->ld = thr_of(s, i); }
    step("threads to their scratch stacks");
    park_set(load_ev);
    for (u32 looks = 0; (u32)on_scratch < n;) spin_look(&looks);
    for (LONG i = 0, nr = rec_count(); i < nr; i++)
        if (!rec_gone[i] && parked(recs[i]) && recs[i]->kthread != c->thread && !(recs[i]->ld && recs[i]->ld->in_save)) recs[i]->abort = 1;
    park_reset(load_ev);
    static u64 live[KERNEL_THREADS + 1];
    HostLoad host = {.s = s, .live = live, .nlive = live_stacks(c->thread, live)};
    ld_host_of = &host; ld_host = 0;
    double lt_scratch = now_ms();
    /* (the GPU's queue may read memory a load writes, and write memory it restores: drained first. With the GPU's
     * memory left out of the states, SSBU_RB_SKIP_GPU, a load writes none of what the GPU reads or writes: the
     * queue is drained after the memory, beside it, before the host state) */
    int drain_late = 0;   /* (the GPU's written pages are restored too: drained first) */
    /* (or the memory copied back beside it, its own pages after it: memory_load) */
    int beside = !drain_late && load_beside_gpu_ok();
    u64 gmark = 0, glog = 0;
    if (beside) { gmark = gpu_queue_mark(); glog = gpu_rb_written_count(); }
    else if (!drain_late) gpu_queue_drain();
    double lt_drain = now_ms();
    step("memory");
    rb_loading_mem = 1;
    jobs_nt = loadnt_on();
    memory_load(beside, gmark, glog, age);
    jobs_nt = 0;
    double lt_mem = now_ms();
    if (prof_on) { memset(pl_t, 0, sizeof pl_t); if (!prof_untouched) prof_sync_parts(pl_t, 0); }
    if (beside) {   /* (its wait counted as the GPU drain's part, its undo records as theirs, the rest as memory's) */
        lt_drain += ld_gpu_wait_ms; lt_mem -= ld_undo_ms; mstat.undo_ms = ld_undo_ms;
    } else {
        double tm = now_ms();
        u64 undone = 0;
        for (int a = 1; a <= age; a++) { undo_apply(&slot_at(a)->undo, 0); undone += slot_at(a)->undo.n; }
        mstat.undo_pages = undone; mstat.undo_ms = now_ms() - tm;
    }
    ld_ev_flush();
    rb_loading_mem = 0;
#ifdef SSBU_STORE_MARKS
    mk_after_load();   /* (after the undo records) */
#endif
    double late_drain = 0;
    if (drain_late) { double td = now_ms(); gpu_queue_drain(); late_drain = now_ms() - td; }
    double lt_f0 = now_ms();
    for (int a = 0; a < age; a++) slot_free(slot_at(a));   /* (the newer states) */
    ring_head = (int)(s - ring); ring_count -= age;
    undo_empty(&s->undo);
    double lt_k0 = now_ms();
    if (ld_host != 2) host_load(&host);
    else host.t[0] = host.t[1] = host.t[2] = 0;   /* (beside the memory: in its time) */
    if (check_after) {   /* (memory and the shadow, after the undo records: contents and presence; after the kernel's map is that state's: the check in
                            * memory_load is before that, and calls pages it committed again present in one of them only) */
        u64 first, lay, bad = shadow_mismatches(&first, &lay);
        fprintf(stderr, "[rb] check after the undo records: %llu pages differ from the shadow (first %#llx), %llu pages' presence differs\n", bad, first, lay);
    }
    step("threads' stacks, then this thread's");
    double lt_host = now_ms();
    rb_load_parts[0] += lt_hold - load_t0; rb_load_parts[1] += lt_scratch - lt_hold; rb_load_parts[2] += lt_drain - lt_scratch;
    rb_load_parts[3] += lt_mem - lt_drain; rb_load_parts[4] += lt_host - lt_mem - late_drain; rb_load_parts[2] += late_drain;
    load_last[0] = lt_hold - load_t0; load_last[1] = lt_scratch - lt_hold; load_last[2] = lt_drain - lt_scratch + late_drain; load_last[3] = lt_host - lt_mem - mstat.undo_ms - late_drain;
    load_last[4] = now_ms();
    if (prof_on) {
        pl_t[PL_HOLD] = lt_hold - load_t0; pl_t[PL_CHECK] = lt_check - lt_hold; pl_t[PL_SCRATCH] = lt_scratch - lt_check; pl_t[PL_DRAIN] = lt_drain - lt_scratch;
        double in = 0; for (int i = PL_PRE; i < PL_MEMREST; i++) in += pl_t[i];
        pl_t[PL_MEMREST] = lt_mem - lt_drain - in;
        pl_t[PL_UNDO] = lt_f0 - lt_mem; pl_t[PL_FREE] = lt_k0 - lt_f0; pl_t[PL_KERNEL] = host.t[0]; pl_t[PL_FS] = host.t[1];
        pl_t[PL_FIBERS] = host.t[2]; pl_t[PL_HOSTO] = load_last[4] - lt_k0 - host.t[0] - host.t[1] - host.t[2];
        pld.cnt[PC_HOT] += prof_untouched ? 0 : mstat.steady; pld.cnt[PC_COPIED] += prof_untouched ? 0 : mstat.pages; pld.cnt[PC_UNDO] += mstat.undo_pages;
        pld.untouched += prof_untouched;
        pld.cnt[PC_UOPEN] += (u64)(undo_opened - prof_uopen); prof_uopen = undo_opened;
    }
    load_prof = prof_on;
    copied = 0;
    loading = s; loading_n = n;
    CRASH_NOTE(load_seq = s->seq);
    mstat.age = age;
    park_set(copy_ev);   /* they copy their stacks back and park again, as at the save */
    run_on_scratch(&s->main, main_scratch, main_on_scratch, NULL);
}

void rb_load(Cpu *c, u64 frame) {
    if (!ring_count) { fprintf(stderr, "[rb] load: no savestate yet (F7 saves)\n"); return; }
    rb_load_age(c, frame, 0);
}

#ifndef __APPLE__
/* host.c's crash report: how the rollback stood, and this thread in it. Numbers only, read as they are: no lock. */
static void crash_state(char *b, size_t n, const void *kthread) {
    int k = snprintf(b, n, "rollback: %lld saves and %lld loads done, the last load of save %lld, begun %.1f ms ago; hold %ld %s%s; ", saves, loads,
                     load_seq, load_seq ? now_ms() - load_t0 : 0.0, (long)hold_no, rb_hold ? "under way" : "over", load_on ? ", a load under way" : "");
    if (k < 0 || (size_t)k >= n) return;
    for (LONG i = 0, m = rec_count(); i < m; i++) {
        const RbThread *t = recs[i];
        if (rec_gone[i] || t->kthread != kthread) continue;
#ifdef __linux__
        snprintf(b + k, n - (size_t)k, "this thread: in_park %d, in_sleep %d, resumed %d, last parked at sp %#llx, last slept at sp %#llx",
                 t->in_park, t->in_sleep, t->resumed, (unsigned long long)t->now.Rsp, (unsigned long long)t->pre.Rsp);
#else
        snprintf(b + k, n - (size_t)k, "this thread: in_park %d, last parked at sp %#llx", t->in_park, (unsigned long long)t->now.Rsp);
#endif
        return;
    }
    snprintf(b + k, n - (size_t)k, "this thread has no record (it never parked)");
}
#endif

/* In rb_save's frame as at the save, after a load. */
static void finish_load(void) {
    step("back in the save's frame");
    for (u32 looks = 0; (u32)copied < loading_n;) spin_look(&looks);
    park_reset(copy_ev);
    kernel_rb_load_done();   /* (every stack the save's again: the signals that came during the load wake their waiters now) */
    double lt_back = now_ms();
    loads++;
    release();
    double total = now_ms() - load_t0;
    rb_load_parts[5] += total; rb_load_count++;
    if (load_prof) {
        pl_t[PL_BACK] = lt_back - load_last[4]; pl_t[PL_ALL] = total;   /* (stacks back: from the main thread's restore to every thread's copy; the release in "all" only) */
        for (int i = 0; i < PL_N; i++) pld.ms[i] += pl_t[i];
        pld.n++; prof_hist(pld.hist, total);
        if (put_side >= 0) { for (int i = 0; i < PL_N; i++) pld_side[put_side].ms[i] += pl_t[i]; pld_side[put_side].n++; pld_side[put_side].cnt[PC_UNDO] += mstat.undo_pages; pld_side[put_side].cnt[PC_COPIED] += once_seen; }
        load_prof = 0;
    }
#ifdef __linux__
    if (!(loads % 100)) { char b[600]; gpu_apart_counts(b, sizeof b); fprintf(stderr, "[rb] apart: %s\n", b); }
#endif
    if (!quiet || total > 12 || !(loads % 100))
        fprintf(stderr, "[rb] LOAD %lld: %.1f ms (save %lld, %d back); memory: %llu pages copied back (%llu MB; layout walk %u, %llu pages committed or decommitted) in %.1f ms "
                "[layout %.1f, alias stamps %.1f, alias pages %.1f, watched %.1f, (de)commits %.1f, compared %.1f], undo %llu pages in %.1f ms; state map %llu hot pages (%llu steady), %llu calls over %llu pages; "
                "hold %.1f, scratch stacks %.1f, GPU drain %.1f, host state %.1f, stacks back %.1f ms; %lld loads beside the GPU's queue (%lld pages it wrote copied again, %lld log overruns)\n",
                loads, total, loading->seq, mstat.age, mstat.pages, mstat.pages >> 8, mstat.whole, mstat.whole_pages, mstat.ms,
                mstat.t[0], mstat.t[1], mstat.t[2], mstat.t[3], mstat.t[4], mstat.t[5], mstat.undo_pages, mstat.undo_ms, mstat.hot, mstat.steady, mstat.calls, mstat.span,
                load_last[0], load_last[1], load_last[2], load_last[3], now_ms() - load_last[4], ld_beside, ld_beside_again, ld_beside_overrun);
}

/* ---------------------------------------------------------------- the replay check (M2: determinism)
 * rb_ref_capture keeps a copy of the saved regions as they are now (some frames after the save);
 * after a load and the same number of frames, rb_ref_compare says which pages differ, by area. With
 * the same pads, a deterministic game differs nowhere that is simulation. Both hold the threads, so
 * nothing changes memory while it is read. */
static u8 **ref;
static u8 **ref_absent;   /* per region, per page: 1 = not committed when the reference was taken */
static u32 nref;

/* Whether the page at p is committed and readable now (the game decommits GPU memory as it goes:
 * the saved region list is the save's, not today's). */
static const u8 *pt_lo, *pt_hi;   /* (the last committed run found: most pages fall in it; reset per pass) */
static int page_there(const u8 *p) {
    if (p >= pt_lo && p < pt_hi) return 1;
    MEMORY_BASIC_INFORMATION m;
    if (!VirtualQuery(p, &m, sizeof m) || m.State != MEM_COMMIT || (m.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return 0;
    pt_lo = m.BaseAddress; pt_hi = (const u8 *)m.BaseAddress + m.RegionSize;
    return 1;
}

static const char *area(u64 a) {
    if (a >= ALIAS_BASE && a < ALIAS_BASE + ALIAS_SIZE) return "alias (GPU memory)";
    if (a >= HEAP_BASE && a < HEAP_BASE + HEAP_LIMIT) return "heap";
    if (a >= KERNEL_BASE && a < KERNEL_BASE + 0x1000000) return "thread-local";
    if (a >= STACK_BASE && a < STACK_BASE + STACK_SIZE) return "guest stacks";
    if (a >= 0x7100000000ull && a < 0x7300000000ull) return "module data";
    return "other";
}

void rb_ref_capture(Cpu *c) {
    u32 n;
    if (!ring_count || !hold(c->thread, &n)) return;
    gpu_queue_drain();
    present_runs();
    if (!ref || nref != nregions) {
        for (u32 i = 0; ref && i < nref; i++) { VirtualFree(ref[i], 0, MEM_RELEASE); free(ref_absent[i]); }
        free(ref); free(ref_absent);
        ref = calloc(nregions, sizeof *ref);
        ref_absent = calloc(nregions, sizeof *ref_absent);
        nref = nregions;
        for (u32 i = 0; i < nref; i++) {
            ref[i] = VirtualAlloc(NULL, regions[i].size, MEM_RESERVE | MEM_COMMIT | MEM_TOP_DOWN, PAGE_READWRITE);
            ref_absent[i] = calloc(regions[i].size >> 12, 1);
        }
    }
    u64 absent = 0;
    pt_lo = pt_hi = NULL;
    for (u32 i = 0; i < nref; i++) {
        if (!ref[i]) continue;
        for (u64 off = 0; off < regions[i].size; off += 0x1000) {
            ref_absent[i][off >> 12] = !page_there(regions[i].at + off);
            if (ref_absent[i][off >> 12]) absent++;
            else memcpy(ref[i] + off, regions[i].at + off, 0x1000);
        }
    }
    release();
    if (absent) fprintf(stderr, "[rb] verify: %llu pages of the save's regions are not committed now\n", absent);
    fprintf(stderr, "[rb] verify: reference taken (%llu MB)\n", mem_bytes >> 20);
}

void rb_ref_compare(Cpu *c, long long round) {
    u32 n;
    if (!ref || !hold(c->thread, &n)) return;
    gpu_queue_drain();
    static const char *names[] = {"module data", "heap", "alias (game heap + GPU)", "guest stacks", "thread-local", "other"};
    static const char *areas[] = {"module data", "heap", "alias (GPU memory)", "guest stacks", "thread-local", "other"};
    /* the previous replay, to tell "the replays differ from the first run" from "every run differs" */
    static u8 **prev;
    static int have_prev;
    if (!prev) {
        prev = calloc(nref, sizeof *prev);
        for (u32 i = 0; i < nref; i++) prev[i] = VirtualAlloc(NULL, regions[i].size, MEM_RESERVE | MEM_COMMIT | MEM_TOP_DOWN, PAGE_READWRITE);
    }
    /* every differing page, for reading: build\rb_verify_<round>.txt */
    char path[64];
    snprintf(path, sizeof path, "build/rb_verify_%lld.txt", round);
    FILE *f = fopen(path, "w");
    u64 pages[6] = {0}, diff[6] = {0}, diff_prev[6] = {0}, bytes[6] = {0}, left_out = 0, left_out_diff = 0;
    char first[6][160] = {{0}};
    pt_lo = pt_hi = NULL;
    for (u32 i = 0; i < nref; i++) {
        if (!ref[i]) continue;
        const char *a = area(H2G(regions[i].at));
        int k = 0;
        while (k < 5 && strcmp(areas[k], a)) k++;
        for (u64 off = 0; off < regions[i].size; off += 0x1000) {
            pages[k]++;
            const u8 *now = regions[i].at + off, *was_p = ref[i] + off;
            int there = page_there(now), was = !ref_absent[i][off >> 12];
            if (!there) { if (was) diff[k]++; continue; }
            if (have_prev && prev[i] && memcmp(now, prev[i] + off, 0x1000)) diff_prev[k]++;
            if (prev[i]) memcpy(prev[i] + off, now, 0x1000);
            int out_ = is_skip_page(now);   /* (left out of the states by the state map: counted apart) */
            left_out += out_;
            if (!was || !memcmp(now, was_p, 0x1000)) continue;
            if (out_) { left_out_diff++; continue; }
            u32 nb = 0, at = 0x1000;
            for (u32 b = 0; b < 0x1000; b++) if (now[b] != was_p[b]) { if (at == 0x1000) at = b; nb++; }
            bytes[k] += nb;
            if (diff[k]++ < 4) {
                size_t used = strlen(first[k]);
                snprintf(first[k] + used, sizeof first[k] - used, "%s%#llx", used ? " " : "", (unsigned long long)H2G(now));
            }
            if (f) {
                u32 q = at & ~7u;
                fprintf(f, "%#llx %-24s %4u bytes differ, first at +%#05x: was %016llx now %016llx\n", (unsigned long long)H2G(now), a, nb, at,
                        *(const unsigned long long *)(was_p + q), *(const unsigned long long *)(now + q));
            }
        }
    }
    release();
    if (f) fclose(f);
    u64 total = 0, total_prev = 0;
    for (int k = 0; k < 6; k++) { total += diff[k]; total_prev += diff_prev[k]; }
    fprintf(stderr, "[rb] verify round %lld: %llu pages differ from the reference", round, total);
    if (have_prev) fprintf(stderr, ", %llu from the previous replay", total_prev);
    fprintf(stderr, " (each page: %s)\n", path);
    for (int k = 0; k < 6; k++)
        if (pages[k]) fprintf(stderr, "[rb]   %-24s %7llu of %7llu pages differ (%llu bytes)%s%s%s\n", names[k], diff[k], pages[k], bytes[k],
                              have_prev ? "" : "", diff[k] ? ", first: " : "", first[k]);
    if (left_out) fprintf(stderr, "[rb]   left out of the states (the state map): %llu of %llu pages differ (not counted above)\n", left_out_diff, left_out);
    if (have_prev)
        for (int k = 0; k < 6; k++)
            if (diff_prev[k]) fprintf(stderr, "[rb]   vs the previous replay: %-24s %7llu pages\n", names[k], diff_prev[k]);
    have_prev = 1;
}

#endif
