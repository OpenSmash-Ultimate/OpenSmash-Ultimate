/* A native stand-in for the console's kernel, at the system-call boundary.
 *
 * The recompiled SDK reaches the kernel through a few dozen `svc` wrappers; implementing
 * those calls here lets the SDK's own threading, locking, timing and memory code run
 * unmodified on host threads. Register conventions follow the SDK's wrappers: arguments in
 * x0-x7, the result code in w0, further outputs in x1 onwards.
 *
 * One lock guards all kernel state. A blocked thread sleeps on its own condition variable, in
 * the wait queue of what it waits for: only a signal of that, a cancel of its WaitSynchronization
 * or its timeout wakes it (see "wait queues"). Host threads are not pinned to processors (see
 * "priorities and cores").
 *
 * Calls that would talk to a system service (IPC) are not implemented here: they stop the
 * run and say so, since services are replaced at the SDK function level instead. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>

#include "host.h"
#include "gpu.h"   /* (gpu_memory_unmapping) */
#include "fp_mode.h"   /* (fp_look) */
#include "kernel_watch.h"   /* (the write watch shared with the rollback ring) */
#include "fight_test.h"   /* (SSBU_FIXED_SEED) */
#include "sleep.h"   /* (svcSleepThread) */
#include "rb_dcdefer.h"   /* (SSBU_RB_DCDEFER's page bits) */

#ifdef __linux__
#include <sys/resource.h>   /* (RLIMIT_NICE: see "priorities and cores") */
#include <unistd.h>         /* (geteuid) */
#endif
#undef R_OK   /* (unistd.h's access() flag: here R_OK is the kernel's result code, below) */
void perf_session_clean_exit(void);   /* (debug_perf_session.c: svcExitProcess is a clean end) */

#ifdef __APPLE__
void rt_upnp_remove(void);   /* (linux/upnp.c: the netplay relay's port mapping, if it made one) */
#endif

enum { R_OK = 0, R_TIMEOUT = 0xEA01, R_CANCELLED = 0xEC01, R_INVALID_HANDLE = 0xE401, R_INVALID_STATE = 0xFA01,
       R_INVALID_ADDRESS = 0xCC01, R_INVALID_ENUM = 0xF001, R_OUT_OF_MEMORY = 0xD001, R_INVALID_PRIORITY = 0xE001,
       R_INVALID_CORE = 0xE201, R_INVALID_COMBINATION = 0xE801 };
enum { GM_FREE = 0, GM_CODE = 3, GM_CODE_DATA = 4, GM_HEAP = 5, GM_STACK = 0xB, GM_TLS = 0xC, GM_INACCESSIBLE = 0x10 };
enum { OBJ_FREE, OBJ_THREAD, OBJ_EVENT, OBJ_SESSION, OBJ_MEMORY };

#define WAITERS 0x40000000u          /* "has waiters" bit of a userspace mutex word */
#define CUR_THREAD 0xFFFF8000u
#define CUR_PROCESS 0xFFFF8001u
#define HOST_STACK (256ull << 20)    /* guest call depth is host call depth */
#define MAIN_STACK (1u << 20)     /* from the program's metadata */
#define CORES 0x7ull                        /* the cores an application may use (GetInfo 0) */
#define PRIORITIES 0x0FFFFFFFF0000000ull    /* ... and its priorities, 28 to 59 (GetInfo 1) */

/* what a thread waits for in the kernel (KThread.wait; see "wait queues") */
enum { WAIT_NONE, WAIT_OBJECTS, WAIT_MUTEX, WAIT_CONDITION, WAIT_ADDRESS };

typedef struct KWaitNode KWaitNode;

typedef struct KThread {
    u32 handle;
    HANDLE host;
    Cpu *cpu;
    u64 entry, arg, stack_top, tlr, id;
    i32 priority;       /* (written under the lock, read by the thread itself outside it: atomic) */
    i32 core;           /* its ideal core, -1 for none (see "priorities and cores") */
    u64 mask;           /* its core mask */
    i32 processor;      /* what GetCurrentProcessorNumber answers on it (atomic, as priority) */
    int band;           /* (SSBU_HOST_PRIORITIES) the host priority it has set itself */
    int started, exited, cancelled;
    int late;           /* (rollback, SSBU_RB_LATE_START) started for the game, its host thread not made yet: see "late starts" */
    volatile int leaving;   /* (rollback, SSBU_RB_LATE_END) ended for the game, its host thread still parked: see "late ends". 2: it may go */
    u32 place;                  /* its index in threads[] */
    int wait;                   /* WAIT_NONE, or what the thread waits for now */
    struct WaitQueue *queue;    /* (a mutex, a condition variable, an address) the queue it is in */
    struct KThread *qprev, *qnext;   /* its neighbours there */
    KWaitNode *nodes;           /* (WaitSynchronization) its place in each object's queue, one a handle */
    u32 wait_count;
    u32 mutex_tag;      /* value to store in the mutex word when it is handed over */
    u64 cv_mutex;       /* the mutex to re-acquire when a condition variable wait is signalled */
    u64 wakes;          /* how often it was woken (kwake): the tests check a signal wakes only its own waiters */
    CONDITION_VARIABLE woken;   /* what this thread sleeps on (kwait): wakes go to the threads concerned */
    struct KThread *next_dead;   /* (recycling) the next thread waiting for its host thread to end */
    volatile int rb_state;   /* (rollback, SSBU_RB) 1 while asleep in kwait: kernel_rb_census */
    u32 fp_odd;              /* (fp_look) (SSBU_FP_GUARD=0) its last floating point mode that was not the usual one */
} KThread;
void fp_look(void *kthread, const char *where, u32 n);   /* (below, before rt_svc) */

/* refs: handles open on it; waits: WaitSynchronization calls holding it; gen: how often its slot
 * was used, in the handle's upper bits (these three for recycling: see new_handle); first, last:
 * its queue of WaitSynchronization waiters */
typedef struct KObject { int type, signaled; KThread *thread; void *session; u32 gen, refs, waits; KWaitNode *first, *last; } KObject;
/* a WaitSynchronization's place in one object's queue (on the waiting thread's stack) */
struct KWaitNode { KThread *thread; KObject *object; KWaitNode *prev, *next; u32 index; };
typedef struct Region { u64 base, size; u32 state, perm; } Region;

static CRITICAL_SECTION klock;
/* The threads running or named by a handle (an exited one stays while its handle is open: it may
 * still be waited on), or without recycling every thread the kernel made. */
static KThread *threads[KERNEL_THREADS];
static u32 nthreads;
/* 1 once the thread there has ended (KThread.exited, set with it): the loops over all threads, those of a rollback's hold, save
 * and load above all, pass by it without touching the thread. Hours of play leave hundreds. */
static volatile u8 ended[KERNEL_THREADS];
static u32 thread_limit = sizeof threads / sizeof *threads;   /* (SSBU_THREAD_LIMIT, a test aid: fewer, to reach the end of the table soon) */
static u32 threads_most;                     /* the most of the table ever in use at once */
#define HANDLES 8192                         /* (a slot for every thread made, and as many again for what else is open at once) */
static KObject objects[HANDLES];
static u32 objects_top = 1;                  /* one past the highest slot ever used: above it all is zero */
#define REGIONS 16384
static Region regions[REGIONS];
static u32 region_count;
static struct { u64 dst, src, size; } maps[1024];
static u64 heap_size, tlr_next = KERNEL_BASE, next_thread_id = 1;
#define TLR_AREA 0x1000000ull                /* thread-local regions: a page each from KERNEL_BASE */
static int recycle;                          /* SSBU_THREAD_RECYCLING=1 (see "thread lifetime") */
static KThread *dead;                        /* (recycling) threads freed but for their host thread */
_Static_assert(KERNEL_THREADS <= TLR_AREA / 0x1000, "a thread-local region a thread");
_Static_assert(0xA000 + HANDLES <= 0x10000 && HANDLES <= 0x8000, "handles below the pseudo-handles, and slots within a recycled handle's bits");
static u64 spare_tlrs[TLR_AREA / 0x1000];    /* (recycling) regions of freed threads, for the next ones */
static u32 nspare_tlrs;
static int said_half_full;                   /* (recycling) see say_half_full */
static int priority_queues;                  /* SSBU_PRIORITY_QUEUES=1 (see "wait queues") */
static int host_priorities;                  /* SSBU_HOST_PRIORITIES=1 (see "priorities and cores") */
static int core_masks;                       /* SSBU_CORE_MASKS=1 (likewise) */

/* ---- time ------------------------------------------------------------------------ */
static u64 now_ns(void) { return rt_clock_ns(); }

u64 rt_ticks(void);   /* (at the end: the rollback build's fixed clock) */
extern volatile int rb_clock_fixed;
extern volatile u64 rb_vtick;
static volatile u64 rb_clock_gen = 1;
static i64 rb_clock_off;
static u64 rb_gpu_base, rb_vtick_base;   /* the GPU timer's fixed clock (rb_gpu_ns, at the end) */
static i64 rb_gpu_off;

static u64 deadline_of(i64 timeout_ns) { return timeout_ns < 0 ? ~0ull : now_ns() + (u64)timeout_ns; }

/* Sleep until something wakes this thread (kwake) or the deadline passes; returns 0 once it
 * has passed. Each thread sleeps on its own condition variable: a mutex handed over, a
 * condition variable signalled, an event set wakes just the threads waiting for it (one shared
 * one, woken in full, sent every sleeping thread round the kernel lock at every change). The
 * callers look at their wait again either way (the host can wake a thread for nothing). */
/* (rollback, SSBU_RB: hle_rb_state.c) A hold parks every guest thread here, at its next wait:
 * kwait's callers all loop on their own condition, so a wait that returns early is only a spurious
 * wake. The thread leaves the kernel's lock while parked. rb_hold is only ever set with SSBU_RB on,
 * after hle_rb_state.c has set kernel_rb_park. */
volatile int rb_hold;
void (*kernel_rb_park)(void *kthread);
static void rb_park(KThread *me) {
    LeaveCriticalSection(&klock);
    if (kernel_rb_park) kernel_rb_park(me);
    EnterCriticalSection(&klock);
}

/* (rollback) Frames still to run again after a load (hle_rb_core.c sets it; the vsync thread,
 * the profiler and the profile below read it), and the guest main thread's time asleep here
 * while they run: hle_rb_core.c sets rb_main_kthread and reads the sums. */
volatile LONG rb_fast;
void *rb_main_kthread;
volatile u64 rb_main_wait_ns, rb_main_waits;
/* (rollback, hle_rb_core.c's barrier) when the main guest thread went into its current kernel wait, 0: not in one */
static volatile u64 rb_main_wait_since;
#ifdef __linux__
/* (rollback, hle_rb_state.c rb_presleep) Where a thread notes its place before it sleeps, NULL: not noted; and whether it came
 * back to that place by a load. */
CONTEXT *(*kernel_rb_presleep)(void *kthread);
int (*kernel_rb_resumed)(void);
void RtlCaptureContext(CONTEXT *ctx) __attribute__((returns_twice));
#define KWAIT_FRAME __attribute__((noinline))   /* (its frame is the one a load returns into) */
#else
#define KWAIT_FRAME
#endif
/* (rollback, 2026-12-24) LATE STARTS: a guest thread the main thread starts in the middle of a frame that ran on guessed
 * buttons. Once it has run, no state from before it can be loaded any more, so a guess found wrong afterwards could not be
 * rolled back: two of three matches with Final Smash movies came apart that way. Its host thread is therefore made only at the next
 * safe point no rollback can go behind (hle_rb_core.c rb_io_gate). Until then it has run nothing: a load of an older state
 * drops it (kernel_rb_load), and the frames run again make it again, or not. The main thread may wait for that thread
 * before its frame is over: from 50 ms of one wait on (all of the system call's, however often it is woken), and at each call of a
 * loop that polls, hle_rb_core.c takes in the other players' pads and says when to start it: as soon as nothing is guessed
 * any more (kernel_rb_late_wait). */
static volatile u32 late_n;         /* (threads waiting for their start) */
static int late_now;                /* (the main thread's StartThread call under way is a late one) */
static volatile u64 late_call_ns;   /* (when the main thread's system call under way began, 0: none, or no late start) */
static u32 late_polls;              /* (its calls since the first late start that only look, or wait for a short time) */
enum { LATE_WAIT, LATE_WAIT_FOR_IT, LATE_POLL };
int (*kernel_rb_late_wait)(int how, double ms);   /* (hle_rb_core.c, on the main thread, without the kernel's lock) 1: start them now */
static u32 start_late(void);        /* (under the kernel's lock) */
u32 kernel_rb_late(void) { return late_n; }
double kernel_rb_main_wait_ms(void) { u64 t = rb_main_wait_since; return t ? (now_ns() - t) / 1e6 : 0; }
static KWAIT_FRAME int kwait(KThread *me, u64 deadline) {
    if (rb_hold) { rb_park(me); return 1; }
    DWORD ms = INFINITE;
    if (deadline != ~0ull) {
        u64 now = now_ns();
        if (now >= deadline) return 0;
        ms = (DWORD)((deadline - now + 999999) / 1000000);
    }
    int late = late_n && (void *)me == rb_main_kthread && kernel_rb_late_wait;
    if (late) {
        u64 now = now_ns(), t0 = late_call_ns ? late_call_ns : now;
        double waited = (now - t0) / 1e6;
        if (waited >= 50) {
            int it = 0;
            if (me->wait == WAIT_OBJECTS && me->nodes)
                for (u32 i = 0; i < me->wait_count && !it; i++) { KObject *o = me->nodes[i].object; it = o && o->type == OBJ_THREAD && o->thread && o->thread->late; }
            LeaveCriticalSection(&klock);
            int go = kernel_rb_late_wait(it ? LATE_WAIT_FOR_IT : LATE_WAIT, waited);
            EnterCriticalSection(&klock);
            if (go) start_late();
        }
        DWORD part = waited >= 50 ? 2 : (DWORD)(51 - waited);   /* (2: a wake while the lock was free is seen that much later) */
        if (part < ms) ms = part;
    }
#ifdef __linux__
    if (kernel_rb_presleep) {
        RtlCaptureContext(kernel_rb_presleep(me));
        if (kernel_rb_resumed()) { EnterCriticalSection(&klock); return 1; }   /* (a load, and its hold's end since: nothing of before the sleep is used) */
    }
#endif
    me->rb_state = 1;
    if ((void *)me == rb_main_kthread) rb_main_wait_since = late && late_call_ns ? late_call_ns : now_ns();
    u64 w0 = rb_fast > 0 && (void *)me == rb_main_kthread ? now_ns() : 0;
    SleepConditionVariableCS(&me->woken, &klock, ms);
    if (w0) { rb_main_wait_ns += now_ns() - w0; rb_main_waits++; }   /* (the profile of re-run frames: the main thread's waits) */
    me->rb_state = 0;
    if ((void *)me == rb_main_kthread) rb_main_wait_since = 0;
    if (rb_hold) rb_park(me);
    return 1;
}

static void kwake(KThread *t) { t->wakes++; WakeConditionVariable(&t->woken); }

/* ---- wait queues -------------------------------------------------------------------
 * A blocked thread is in the queue of what it waits for, and a signal wakes only the threads in
 * that queue: a userspace mutex, a condition variable and an arbiter address have one each (by
 * address, while a thread waits there), a kernel object has its own for WaitSynchronization (a
 * wait on several objects is in each of their queues). First come, first served, as on the
 * console among threads of one priority. Whoever wakes a thread takes it out of its queues first
 * and sets its wait back to WAIT_NONE, so a thread's wait - what it waits for and where in the
 * queue - is all in its KThread. (A woken WaitSynchronization looks at its objects again, as
 * before: one cleared before it runs is waited on again, where on the console the signal would
 * have ended the wait.)
 *
 * SSBU_PRIORITY_QUEUES=1 orders a mutex's, a condition variable's and an address's queue as the
 * console does, by priority and then arrival (mesosphere: a mutex owner's waiter list and the
 * condition variable and arbiter trees), and a thread whose priority changes while it waits moves
 * behind the threads of its new priority. (An object's queue stays as it is: a signal wakes all
 * of it.) Off by default: on the console the higher thread is also the one that runs, while here
 * every thread runs at once whatever its priority, and only first come first served is sure never
 * to leave a waiter behind for good. */
#define QUEUES 1024   /* (a waiting thread is in one at most) */
typedef struct WaitQueue { struct WaitQueue *next; KThread *first, *last; u64 key; u32 count; int kind; } WaitQueue;
static WaitQueue queue_pool[QUEUES], *spare_queues, *queues[QUEUES];
static u32 queues_made;

static WaitQueue **queue_slot(int kind, u64 key) {
    WaitQueue **p = &queues[((key ^ (u64)kind << 60) * 0x9E3779B97F4A7C15ull) >> 54];
    while (*p && ((*p)->kind != kind || (*p)->key != key)) p = &(*p)->next;
    return p;
}

/* The first thread waiting for (kind, key), and how many wait there; NULL if none. */
static KThread *first_waiting(int kind, u64 key, u32 *count) {
    WaitQueue *q = *queue_slot(kind, key);
    *count = q ? q->count : 0;
    return q ? q->first : NULL;
}

/* `t` into queue q: behind the threads there, or with SSBU_PRIORITY_QUEUES behind those of its
 * priority and higher only. */
static void place(WaitQueue *q, KThread *t) {
    KThread *ahead = q->last;
    if (priority_queues)
        while (ahead && ahead->priority > t->priority) ahead = ahead->qprev;
    t->qprev = ahead;
    t->qnext = ahead ? ahead->qnext : q->first;
    if (t->qnext) t->qnext->qprev = t; else q->last = t;
    if (ahead) ahead->qnext = t; else q->first = t;
}

static void unlink_thread(WaitQueue *q, KThread *t) {
    if (t->qprev) t->qprev->qnext = t->qnext; else q->first = t->qnext;
    if (t->qnext) t->qnext->qprev = t->qprev; else q->last = t->qprev;
}

/* `t` waits for (kind, key) from now on, behind the threads waiting there already. */
static void enqueue(KThread *t, int kind, u64 key) {
    WaitQueue **p = queue_slot(kind, key), *q = *p;
    if (!q) {
        if (spare_queues) { q = spare_queues; spare_queues = q->next; }
        else if (queues_made < QUEUES) q = &queue_pool[queues_made++];
        else rt_fatal("kernel: out of wait queues");
        *q = (WaitQueue){NULL, NULL, NULL, key, 0, kind};
        *p = q;
    }
    t->wait = kind;
    t->queue = q;
    place(q, t);
    q->count++;
}

/* `t`'s wait for a mutex, a condition variable or an address is over: out of its queue (a queue
 * left empty goes back to the spares). */
static void unqueue(KThread *t) {
    WaitQueue *q = t->queue;
    unlink_thread(q, t);
    t->wait = WAIT_NONE;
    t->queue = NULL;
    t->qprev = t->qnext = NULL;
    if (--q->count == 0) {
        *queue_slot(q->kind, q->key) = q->next;
        q->next = spare_queues;
        spare_queues = q;
    }
}

/* (SSBU_PRIORITY_QUEUES) `t`'s priority changed while it waits for a mutex, a condition variable
 * or an address: behind the threads of its new priority there. */
static void requeue(KThread *t) {
    if (!priority_queues || !t->queue) return;
    unlink_thread(t->queue, t);
    place(t->queue, t);
}

/* `t`, in WaitSynchronization, out of every object's queue. */
static void unqueue_objects(KThread *t) {
    for (u32 i = 0; i < t->wait_count; i++) {
        KWaitNode *n = &t->nodes[i];
        if (n->prev) n->prev->next = n->next; else n->object->first = n->next;
        if (n->next) n->next->prev = n->prev; else n->object->last = n->prev;
    }
    t->wait = WAIT_NONE;
    t->nodes = NULL;
    t->wait_count = 0;
}

/* (rollback, 2026-11-21: the crash of the #498 review's delay-3 runs, "reading address 0x88" in kernel_signal_event
 * under rb_load_age) A WaitSynchronization's queue nodes are on the waiting thread's host stack (wait_objects' local[]).
 * kernel_rb_load puts the objects' queues back as at the save - pointers into the threads' stacks as they were then -
 * but the stacks themselves are copied back only at the load's end (hle_rb_state.c: the other threads at copy_ev, the
 * main thread in run_on_scratch). In between, a signal - vi_rb_load's and audio_rb_load's own, or a host thread's (the
 * audio reaper, the vsync thread) - walked a queue into stack memory that holds whatever the thread has there now: a
 * waiter held at another place than at the save left a node naming no thread, and notify read t->wait_count of NULL
 * (shown with SSBU_RB_LOAD_SIGNALS=0: audio_rb_load's signal of audio.event, during the 2:00 resource load, more often
 * with the barrier keeping threads elsewhere for longer). Now, from kernel_rb_load to kernel_rb_load_done
 * (finish_load, every stack back), a signal only marks the object; its waiters are woken at the end, when the nodes are
 * the save's again. (Every guest thread is held meanwhile, and each looks at its wait again once let go: nothing is
 * lost.) SSBU_RB_LOAD_SIGNALS=0: as before. */
static int rb_sig_defer = -1;        /* (the switch, read at the first load) */
static int rb_sig_window;            /* (under the lock) from kernel_rb_load to kernel_rb_load_done */
static u32 rb_sig_k[32], rb_sig_n;   /* (the objects signalled meanwhile; more than 32: every object looked at) */
static long long rb_sig_deferred, rb_sig_stale, rb_sig_stale0, rb_sig_loads, rb_sig_bad_after;
static int rb_sig_queue_bad(const KObject *o);
static void notify_now(KObject *o);
static void notify(KObject *o) {
    if (rb_sig_window) {
        int bad = 0;
        if (o->first) {
            rb_sig_deferred++;
            if ((bad = rb_sig_queue_bad(o))) rb_sig_stale++;   /* (what the old code would have walked into) */
        }
        if (!rb_sig_defer) {   /* (SSBU_RB_LOAD_SIGNALS=0: walked at once, as before - said first when it will go wrong) */
            if (bad && rb_sig_stale <= 20) {
                fprintf(stderr, "[kernel] a signal in the middle of a load (object %u) walks a queue that disagrees with the stacks not yet put back (SSBU_RB_LOAD_SIGNALS=0)\n", (u32)(o - objects));
                fflush(stderr);
            }
            notify_now(o);
            return;
        }
        u32 k = (u32)(o - objects);
        if (rb_sig_n < 32) { int seen = 0; for (u32 i = 0; i < rb_sig_n; i++) seen |= rb_sig_k[i] == k; if (!seen) rb_sig_k[rb_sig_n++] = k; }
        else rb_sig_n = 33;
        return;
    }
    notify_now(o);
}
static void notify_now(KObject *o) {
    while (o->first) {
        KThread *t = o->first->thread;
        unqueue_objects(t);
        kwake(t);
    }
}

/* ---- handles ---------------------------------------------------------------------
 * Without recycling a handle is 0xA000 plus its object's slot, as before. With it, the console's
 * layout as Atmosphere's open-source kernel has it (mesosphere's kern_k_handle_table.hpp: index
 * in bits 0-14, a linear id 1 to 0x7FFF in bits 15-29, bits 30-31 zero) - the linear id here is
 * the slot's use count, so that a handle kept past CloseHandle names nothing rather than the
 * slot's next object. Never 0, and below bit 30: mutex words hold owner handles under their
 * WAITERS bit, and the pseudo-handles (0xFFFF800x) have the top bits set. */
static void say_half_full(void);

static u32 new_handle(int type, KThread *t) {
    for (u32 i = 1; i < HANDLES; i++)
        if (objects[i].type == OBJ_FREE) {
            u32 gen = objects[i].gen % 0x7FFF + 1;
            /* (the queue stays: without recycling a wait on a handle closed meanwhile waits on the
             * slot's next object, as when waits matched handle values) */
            objects[i] = (KObject){type, 0, t, NULL, gen, 1, 0, objects[i].first, objects[i].last};
            if (i >= objects_top) objects_top = i + 1;
            if (recycle && i >= HANDLES / 2 && !said_half_full) say_half_full();
            return recycle ? gen << 15 | i : 0xA000 + i;
        }
    rt_fatal("kernel: out of handles");
}

/* (recycling) Said once, when the first free slot is past half the table. A handle nothing
 * closes keeps its slot for good - one of svcCreateEvent's two values never closed, or one the
 * game moves to a native service (ipc.c keeps none) - and a slow leak ends at "out of handles"
 * (without recycling an event's first CloseHandle frees it). */
static void say_half_full(void) {
    u32 n[OBJ_MEMORY + 1] = {0};
    for (u32 i = 1; i < HANDLES; i++) n[objects[i].type]++;
    said_half_full = 1;
    fprintf(stderr, "[kernel] half the handle table in use: %u threads, %u events, %u sessions, %u transfer memories (%d stop the run)\n",
            n[OBJ_THREAD], n[OBJ_EVENT], n[OBJ_SESSION], n[OBJ_MEMORY], HANDLES - 1);
}

static u32 index_of(u32 handle) { return recycle ? handle & 0x7FFF : handle - 0xA000; }

/* The slot of the object an open handle names, or 0 (never a slot). With recycling a closed
 * handle names nothing, though its object may live on (a running thread, one a wait holds). */
static u32 slot_of(u32 handle) {
    u32 i = index_of(handle);
    if (i >= HANDLES || objects[i].type == OBJ_FREE) return 0;
    return !recycle || (objects[i].refs && handle >> 15 == objects[i].gen) ? i : 0;
}

static KObject *object_of(Cpu *c, u32 handle, int type) {
    u32 i = handle == CUR_THREAD && type == OBJ_THREAD ? index_of(((KThread *)c->thread)->handle) : slot_of(handle);
    return i && objects[i].type == type ? &objects[i] : NULL;
}

static void drop_thread(KThread *t);

/* Ended, and its host thread on its way out too (rollback: one parked at its end is not gone, see "late ends"). */
static int thread_gone(const KThread *t) { return t->exited && !t->leaving; }

/* (recycling) Free an object nothing names any more: no handle open, no wait holding it, and
 * for a thread, not running (exited, or never started). */
static void release(u32 i) {
    KObject *o = &objects[i];
    if (o->refs || o->waits) return;
    if (o->type == OBJ_THREAD) {
        if (o->thread->started && !thread_gone(o->thread)) return;
        drop_thread(o->thread);
    }
    o->type = OBJ_FREE;   /* (gen stays: the slot's next object gets the next one) */
}

/* (recycling) CloseHandle. svcCreateEvent's object counts its two handles, one value here: the
 * SDK closes both when it destroys a system event (inferred, not seen in the game: Atmosphere's
 * libstratosphere, an open reimplementation of nn::os, does so in DestroyInterProcessEvent, and
 * aborts if a CloseHandle fails - so the second close must succeed too). A handle native code
 * hands out again counts once more each time (kernel_copy_handle: on the console each copy is a
 * handle of its own). */
static u32 close_handle(u32 handle) {
    u32 k = slot_of(handle);
    if (!k) return R_INVALID_HANDLE;
    if (--objects[k].refs == 0 && objects[k].type == OBJ_SESSION) ipc_close(objects[k].session);
    release(k);
    return R_OK;
}

/* ---- memory map ------------------------------------------------------------------ */
/* The regions are sorted and apart. Memory the game maps and unmaps as it goes (heap, alias
 * memory, stacks, thread-local regions) is merged with a neighbour of the same kind, as the
 * console's kernel does: the game grows its pools a piece at a time, and with one region per
 * piece a long session of matches ran out of them ("too many memory regions", ten minutes and
 * ~90 fighters in). */
static int merges(u32 state) { return state == GM_HEAP || state == GM_STACK || state == GM_TLS; }

static u32 insert_region(u64 base, u64 size, u32 state, u32 perm) {
    if (region_count == REGIONS) rt_fatal("kernel: too many memory regions");
    u32 i = region_count++;
    for (; i > 0 && regions[i - 1].base > base; i--) regions[i] = regions[i - 1];
    regions[i] = (Region){base, size, state, perm};
    return i;
}

static void erase_region(u32 i) { memmove(&regions[i], &regions[i + 1], (--region_count - i) * sizeof *regions); }

/* Forget [base, base + size): regions inside it go, regions straddling its ends are trimmed. */
static void unmap_range(u64 base, u64 size) {
    u64 end = base + size;
    for (u32 i = 0; i < region_count;) {
        Region r = regions[i];
        u64 rend = r.base + r.size;
        if (rend <= base || r.base >= end || !merges(r.state)) { i++; continue; }
        erase_region(i);
        if (r.base < base) insert_region(r.base, base - r.base, r.state, r.perm);
        if (rend > end) insert_region(end, rend - end, r.state, r.perm);
        i = 0;
    }
}

/* (also from the loader, outside system calls: the lock keeps QueryMemory's search off a
 * half-moved table) */
void kernel_add_region(u64 base, u64 size, u32 state, u32 perm) {
    if (!size) return;
    EnterCriticalSection(&klock);
    if (!merges(state)) insert_region(base, size, state, perm);
    else {
        unmap_range(base, size);   /* (mapped again over itself: the new mapping is the one there) */
        u32 i = insert_region(base, size, state, perm);
        if (i + 1 < region_count && regions[i + 1].base == base + size && regions[i + 1].state == state && regions[i + 1].perm == perm) {
            regions[i].size += regions[i + 1].size;
            erase_region(i + 1);
        }
        if (i > 0 && regions[i - 1].base + regions[i - 1].size == base && regions[i - 1].state == state && regions[i - 1].perm == perm) {
            regions[i - 1].size += regions[i].size;
            erase_region(i);
        }
    }
    LeaveCriticalSection(&klock);
}

static void query_memory(u64 info, u64 addr) {
    Region r = {0, 0, GM_FREE, 0};
    u64 end = ASPACE_BASE + ASPACE_SIZE, prev = 0;
    if (addr >= end) r = (Region){end, 0 - end, GM_INACCESSIBLE, 0};
    else {
        /* the first region ending above addr: the regions are sorted and apart, so their ends
         * are in order too (thousands of them, and C++ exceptions ask tens of thousands of
         * times a second - libunwind finds each frame's module through QueryMemory) */
        u32 i = 0, hi = region_count;
        while (i < hi) {
            u32 mid = (i + hi) / 2;
            if (regions[mid].base + regions[mid].size <= addr) i = mid + 1;
            else hi = mid;
        }
        if (i) prev = regions[i - 1].base + regions[i - 1].size;
        if (i < region_count && regions[i].base <= addr) r = regions[i];
        else r = (Region){prev, (i < region_count ? regions[i].base : end) - prev, GM_FREE, 0};
    }
    st64(info, r.base);
    st64(info + 8, r.size);
    st32(info + 16, r.state);
    st32(info + 20, 0);
    st32(info + 24, r.perm);
    st32(info + 28, 0);
    st64(info + 32, 0);
}

static int map_guarded(u64 addr, u64 size);   /* (see "memory mappings") */

/* 8 bytes of guest memory at addr if a region holds them: 0 if that memory is not mapped (hle_fiber.c
 * looks into fiber objects the game may have freed), or is a mapping's source SSBU_MAP_GUARD made
 * inaccessible. Under the lock, so it cannot be unmapped between the look and the read. */
int kernel_read64(u64 addr, u64 *out) {
    int ok = 0;
    EnterCriticalSection(&klock);
    u32 i = 0, hi = region_count;
    while (i < hi) {
        u32 mid = (i + hi) / 2;
        if (regions[mid].base + regions[mid].size <= addr) i = mid + 1;
        else hi = mid;
    }
    if (i < region_count && regions[i].base <= addr && addr + 8 <= regions[i].base + regions[i].size && (regions[i].perm & 1) && !map_guarded(addr, 8)) {
        *out = ld64(addr);
        ok = 1;
    }
    LeaveCriticalSection(&klock);
    return ok;
}

/* ---- the write watch, shared (kernel_watch.h) --------------------------------------
 * With SSBU_ROLLBACK_RING on, the heap, stack and thread-local areas are reserved with the write
 * watch as the alias area is, and every question goes through kernel_watch_query: the system's
 * bits are taken (and reset) here, into a bit a page for each user of the area, and each user is
 * answered from its own. The renderer has the alias area, as it had the system's bits there
 * before; the ring has all four. A page decommitted is news to the ring, which saw its contents
 * go. The renderer's bits are left as they are: the system may forget a decommitted page's bit
 * (the Linux and macOS layers do), so the renderer can hear of a page it would not have alone,
 * which costs an upload, but never misses one.
 *
 * What sharing costs, only with the switch on: a renderer's question takes the system's bits
 * whenever any are set, where its first, cheap one only looked before; and the ring takes all
 * four areas' bits at each frame end, so where the watch is page protection (macOS, and Linux
 * before 6.7) the first write to each page after a frame end faults. On Windows and newer Linux
 * the system notes the writes itself. */
#define WATCH_PAGE 0x1000ull
#define WATCH_BRIDGE (32 * WATCH_PAGE)   /* written pages closer than this are reset in one call */
typedef struct KWatch { u64 base, size; u32 users; u64 *pending[WATCH_USERS]; } KWatch;
int kernel_watch_shared;
static KWatch watch_areas[4];
static u32 nwatch_areas;
static SRWLOCK watch_lock = SRWLOCK_INIT;
static void **watch_asked, **watch_taken;   /* (65536 each, under watch_lock; made with the first area) */

static void watch_add(u64 base, u64 size, u32 users) {
    if (!watch_asked && (!(watch_asked = malloc(65536 * sizeof *watch_asked)) || !(watch_taken = malloc(65536 * sizeof *watch_taken))))
        rt_fatal("kernel: no memory for the write watch's answers");
    KWatch *a = &watch_areas[nwatch_areas++];
    a->base = base;
    a->size = size;
    a->users = users;
    for (int u = 0; u < WATCH_USERS; u++)
        if ((users >> u & 1) && !(a->pending[u] = calloc(size / WATCH_PAGE / 64 + 1, 8)))
            rt_fatal("kernel: no memory for the write watch's bits");
}

static KWatch *watch_area(u64 lo, u64 hi) {
    for (u32 i = 0; i < nwatch_areas; i++)
        if (watch_areas[i].base <= lo && hi <= watch_areas[i].base + watch_areas[i].size) return &watch_areas[i];
    return NULL;
}

static void watch_mark(KWatch *a, u64 addr) {
    u64 i = (addr - a->base) / WATCH_PAGE;
    for (int u = 0; u < WATCH_USERS; u++)
        if (a->users >> u & 1) a->pending[u][i >> 6] |= 1ull << (i & 63);
}

/* The system's bits for [lo, hi) of an area into its users' (under watch_lock). Asking is cheap
 * and resetting is not (on macOS it protects every host page it touches again): so ask first,
 * then reset only around the pages found written. A write landing after its page's reset is
 * news the next time. */
static void watch_drain(KWatch *a, u64 lo, u64 hi) {
    for (u64 at = lo; at < hi;) {
        ULONG_PTR n = 65536;
        ULONG granularity;
        if (GetWriteWatch(0, G2H(at), hi - at, watch_asked, &n, &granularity) != 0 || !n) return;
        for (ULONG_PTR k = 0; k < n;) {
            u64 from = H2G(watch_asked[k]), to = from + WATCH_PAGE;
            for (k++; k < n && H2G(watch_asked[k]) <= to + WATCH_BRIDGE; k++) to = H2G(watch_asked[k]) + WATCH_PAGE;
            for (u64 t = from; t < to;) {
                ULONG_PTR m = 65536;
                if (GetWriteWatch(WRITE_WATCH_FLAG_RESET, G2H(t), to - t, watch_taken, &m, &granularity) != 0 || !m) break;
                for (ULONG_PTR j = 0; j < m; j++) watch_mark(a, H2G(watch_taken[j]));
                if (m < 65536) break;
                t = H2G(watch_taken[m - 1]) + WATCH_PAGE;
            }
        }
        if (n < 65536) return;
        at = H2G(watch_asked[n - 1]) + WATCH_PAGE;
    }
}

UINT kernel_watch_query(int who, DWORD flags, PVOID base, SIZE_T size, PVOID *addresses, ULONG_PTR *count, ULONG *granularity) {
    u64 lo = H2G(base) & ~(WATCH_PAGE - 1), hi = (H2G(base) + size + WATCH_PAGE - 1) & ~(WATCH_PAGE - 1);
    KWatch *a = watch_area(lo, hi);
    if (!a || who < 0 || who >= WATCH_USERS || !(a->users >> who & 1) || !count || hi <= lo) {   /* (as the system: not a watched area of its) */
        SetLastError(ERROR_INVALID_PARAMETER);
        return 1;
    }
    AcquireSRWLockExclusive(&watch_lock);
    watch_drain(a, lo, hi);
    u64 *bits = a->pending[who];
    ULONG_PTR cap = *count, n = 0;
    for (u64 i = (lo - a->base) / WATCH_PAGE, end = (hi - a->base) / WATCH_PAGE; i < end && n < cap;) {
        u64 w = bits[i >> 6] >> (i & 63);
        if (!w) { i = (i | 63) + 1; continue; }
        i += (u64)__builtin_ctzll(w);
        if (i >= end) break;
        addresses[n++] = G2H(a->base + i * WATCH_PAGE);
        if (flags & WRITE_WATCH_FLAG_RESET) bits[i >> 6] &= ~(1ull << (i & 63));
        i++;
    }
    ReleaseSRWLockExclusive(&watch_lock);
    *count = n;
    if (granularity) *granularity = (ULONG)WATCH_PAGE;
    return 0;
}

/* (svcUnmapMemory, svcUnmapPhysicalMemory: before the decommit) */
static void watch_decommitting(u64 base, u64 size) {
    if (!kernel_watch_shared) return;
    u64 lo = base & ~(WATCH_PAGE - 1), hi = (base + size + WATCH_PAGE - 1) & ~(WATCH_PAGE - 1);
    KWatch *a = watch_area(lo, hi);
    if (!a || !(a->users >> WATCH_RING & 1)) return;
    AcquireSRWLockExclusive(&watch_lock);
    for (u64 i = (lo - a->base) / WATCH_PAGE; i < (hi - a->base) / WATCH_PAGE; i++) a->pending[WATCH_RING][i >> 6] |= 1ull << (i & 63);
    ReleaseSRWLockExclusive(&watch_lock);
}

int kernel_rb_wanted;   /* (hle_rb_core.c, before its first kernel_rb_switch: display.ini's runahead) */
/* (hle_rb_core.c, before its first kernel_rb_switch: rollback netplay on by default, the game started online - --online
 * with a lobby or a room, net.h's net_rollback_default - and SSBU_RB not set; SSBU_RB=0 or online_rollback.txt "off"
 * leave it off. Offline nothing changes: no write watch, no savestates) */
int kernel_rb_online;
/* Whether this system's game may turn rollback netplay on by itself (the Online setting, --online's default, run-ahead):
 * Windows yes; Linux too since 0.6.4, SSBU_RB_LINUX=0 the way back to the game's own netcode there. 0.6.0 had it on (PR #737),
 * and the first rollback of a Linux player's first online fight crashed - a guest thread in thread_on_scratch's wait
 * (CRASH_060_START_1412.md): a load put back the stack's end, where glibc keeps what the kernel watches (rseq); 0.6.1 turned
 * it off, and win32.c's StackBase now ends below it (tests/test_thread_stack.py). Off by itself where the kernel has no write
 * watch of its own (before Linux 6.7, win32.c's page protection: rollback was never played on it); SSBU_RB_LINUX=1 turns it on
 * there too. SSBU_RB=1 turns it on anywhere, as before. The settings menu's Online > Rollback netcode says so (gpu_menu.c).
 * macOS: yes since 0.6.4 (up to 0.6.3 with SSBU_RB=1 only); the way back is Windows': that row, or SSBU_RB=0. */
int kernel_rb_auto_allowed(void) {
#if defined(_WIN32) || defined(__APPLE__)
    return 1;
#elif defined(__linux__)
    const char *l = getenv("SSBU_RB_LINUX");
    if (l && *l) return *l != '0';
    const char *rt_ww_mode(void);   /* (linux/win32.c: "kernel (...)", or "page protection (fallback)") */
    return rt_ww_mode()[0] == 'k';
#else
    return 0;
#endif
}
int kernel_rb_switch(void) {
    const char *v = getenv("SSBU_RB");
    if (v && *v && *v != '0') return 1;
#if defined(_WIN32) || defined(__linux__)
    if (!kernel_rb_auto_allowed()) return 0;   /* (Linux with SSBU_RB_LINUX=0, or a kernel before 6.7: the game's own netcode) */
    /* (Linux too: the launcher/Online setting and --online's rollback-by-default need the savestates and
     * the write watch, as run-ahead does) */
    if (kernel_rb_wanted || kernel_rb_online) return 1;
    v = getenv("SSBU_FRAME_PREVIEW");   /* (frame preview: run-ahead's savestates) */
    if (v && *v == '1') return 1;
    v = getenv("SSBU_RUNAHEAD");   /* (run-ahead needs the savestates) */
    return v && atoi(v) > 0;
#else
    return kernel_rb_online;   /* (macOS: run-ahead, which nobody's settings turn on, was never tried there) */
#endif
}

int kernel_ring_frames(void) {
    const char *v = getenv("SSBU_ROLLBACK_RING");
    if (!v || !*v || kernel_rb_switch()) return 0;   /* (SSBU_RB has the write watch to itself: kernel_watch.h) */
    if (!strcmp(v, "1")) return 8;
    for (const char *d = v; *d; d++)
        if (*d < '0' || *d > '9') return 0;
    long n = strtol(v, NULL, 10);
    return n >= 2 && n <= 64 ? (int)n : 0;
}

void kernel_memory_hold(void) { EnterCriticalSection(&klock); }
void kernel_memory_release(void) { LeaveCriticalSection(&klock); }

/* (merged only inside one watched area, or outside them all: the stack area ends where the
 * thread-local one starts, and a question of the write watch is about one area) */
u32 kernel_writable_ranges(KernelRange *out, u32 max) {
    EnterCriticalSection(&klock);
    u32 n = 0;
    KernelRange last = {0, 0, 0};
    KWatch *last_area = NULL;
    for (u32 i = 0; i < region_count; i++) {
        if ((regions[i].perm & 3) != 3) continue;
        KWatch *a = watch_area(regions[i].base, regions[i].base + regions[i].size);
        KernelRange k = {regions[i].base, regions[i].base + regions[i].size, a != NULL};
        if (n && last.hi == k.lo && last_area == a) {
            last.hi = k.hi;
            if (n <= max) out[n - 1].hi = k.hi;
            continue;
        }
        if (n < max) out[n] = k;
        last = k;
        last_area = a;
        n++;
    }
    LeaveCriticalSection(&klock);
    return n;
}

/* ---- memory mappings (svcMapMemory) ------------------------------------------------
 * On the console a mapping's pages appear at its destination, and its source is locked (no
 * access at all) until the unmap. Here the destination is a copy, written back over the source
 * at the unmap: the same to a game that keeps to the console's rules, for two copies and the
 * destination's memory. (An alias needs the source in memory that can be mapped twice: a
 * section on Windows, whose views cannot be decommitted with VirtualFree or write-watched; a
 * shared mapping on Linux; on macOS anonymous memory will do, but in 16 KiB pages, not the
 * guest's 4 KiB. The heap and the alias area would have to be allocated that way.) The status
 * line says what the copies cost.
 *
 * SSBU_MAP_GUARD=1 makes the source inaccessible while it is mapped, as on the console, so that
 * a stray access to it faults - and the crash report names the guest function - rather than
 * read what the copy left there or write what the unmap overwrites. Guarded: a source that is
 * read-write memory in the memory map, outside the alias area (where the write watch sets the
 * pages' protection itself, on macOS and on Linux before 6.7); on macOS only the 16 KiB host
 * pages wholly inside it (a host page it shares with other memory stays as it is). svcQueryMemory
 * reports the source as without the switch; kernel_read64 treats the guarded pages as not mapped
 * (it would fault on them). A system call writing into them (a file read, say) fails with an
 * error rather than faulting. */
#ifdef __APPLE__
#define HOST_PAGE 0x4000ull
#else
#define HOST_PAGE 0x1000ull
#endif
static struct { u64 lo, hi; } guarded[1024];   /* (a slot of maps each) the source's pages made inaccessible */
static int map_guard;
static u64 maps_made, maps_guarded, map_bytes, map_copy_ns;
static u32 maps_live, maps_peak;

/* Whether the memory map has all of [base, base + size) as read-write memory. */
static int read_write(u64 base, u64 size) {
    u32 i = 0, hi = region_count;
    while (i < hi) {
        u32 mid = (i + hi) / 2;
        if (regions[mid].base + regions[mid].size <= base) i = mid + 1;
        else hi = mid;
    }
    for (u64 at = base; at < base + size; i++) {
        if (i == region_count || regions[i].base > at || (regions[i].perm & 3) != 3) return 0;
        at = regions[i].base + regions[i].size;
    }
    return 1;
}

static void guard_source(u32 i) {
    u64 lo = (maps[i].src + HOST_PAGE - 1) & ~(HOST_PAGE - 1), hi = (maps[i].src + maps[i].size) & ~(HOST_PAGE - 1);
    DWORD old;
    if (lo >= hi || !read_write(maps[i].src, maps[i].size) || (maps[i].src < ALIAS_BASE + ALIAS_SIZE && ALIAS_BASE < maps[i].src + maps[i].size) ||
        !VirtualProtect(G2H(lo), hi - lo, PAGE_NOACCESS, &old))
        return;
    guarded[i].lo = lo; guarded[i].hi = hi;
    maps_guarded++;
}

/* Whether a guarded source has any of [addr, addr + size) (kernel_read64 must not read there). */
static int map_guarded(u64 addr, u64 size) {
    for (u32 i = 0; map_guard && i < 1024; i++)
        if (guarded[i].hi && addr < guarded[i].hi && guarded[i].lo < addr + size) return 1;
    return 0;
}

static void unguard_source(u32 i) {
    DWORD old;
    if (guarded[i].hi && !VirtualProtect(G2H(guarded[i].lo), guarded[i].hi - guarded[i].lo, PAGE_READWRITE, &old))
        rt_fatal("kernel: cannot make the source of the mapping at %#llx accessible again (error %lu)", maps[i].dst, (unsigned long)GetLastError());
    guarded[i].lo = guarded[i].hi = 0;
}

/* For the status lines: the mappings made and what their copies took. */
void kernel_map_status(void) {
    EnterCriticalSection(&klock);
    fprintf(stderr, "[status] memory mappings: %llu made (%.1f MiB in all), %u mapped now (at most %u at once, of 1024); %.1f ms copying",
            maps_made, (double)map_bytes / (1 << 20), maps_live, maps_peak, (double)map_copy_ns / 1e6);
    if (map_guard) fprintf(stderr, "; %llu sources made inaccessible while mapped (SSBU_MAP_GUARD)", maps_guarded);
    fprintf(stderr, "\n");
    LeaveCriticalSection(&klock);
    void kernel_dcd_status(void);
    kernel_dcd_status();
}

/* (rollback build, M3) The guest ranges committed or decommitted since hle_rb_state.c last
 * cleared the list (rb_mem_nchanged = 0, while every guest thread is held): a savestate copies
 * those whole, as their pages may have changed without a write (a decommitted page comes back
 * as zeros). More than RB_CHANGES of them: rb_mem_nchanged says so (see rb_mem_ovf). */
#ifndef RB_CHANGES   /* (a test build's: -D RB_CHANGES=8, here and in hle_rb_state.c) */
#define RB_CHANGES 256
#endif
u64 rb_mem_changed[RB_CHANGES][2];
volatile LONG rb_mem_nchanged;
/* (PR #875, qjoly) Past RB_CHANGES, the alias area's changes go on as page bits: online, saves can be a minute apart while
 * nothing is guessed, and the game maps and gives back memory all along. rb_mem_ovf: a bit a page; rb_mem_ovf_chunks: a bit
 * for each 2 MB with any. Only a change elsewhere past the list (rb_mem_wide) still has the next save walk everything. */
volatile LONG64 rb_mem_ovf[(ALIAS_SIZE >> 12) / 64], rb_mem_ovf_chunks[(ALIAS_SIZE >> 21) / 64];
volatile LONG rb_mem_wide;
static void rb_mem_ovf_mark(u64 at, u64 size) {
    if (!size) return;
    if (at < ALIAS_BASE || at + size > ALIAS_BASE + ALIAS_SIZE) { rb_mem_wide = 1; return; }
    u64 p0 = (at - ALIAS_BASE) >> 12, p1 = (at - ALIAS_BASE + size + 0xFFF) >> 12;
    for (u64 p = p0; p < p1;) {
        u64 e = ((p >> 6) + 1) << 6;
        if (e > p1) e = p1;
        InterlockedOr64(&rb_mem_ovf[p >> 6], (LONG64)(e - p == 64 ? ~0ull : ((1ull << (e - p)) - 1) << (p & 63)));
        p = e;
    }
    for (u64 c = p0 >> 9; c <= (p1 - 1) >> 9; c++) InterlockedOr64(&rb_mem_ovf_chunks[c >> 6], (LONG64)(1ull << (c & 63)));
}
static int rb_switch = -1;   /* kernel_rb_switch(), once */
#if defined(_WIN32) || defined(__linux__) || defined(__APPLE__)
void rb_shadow_note(u64 at, u64 size);   /* (hle_rb_state.c: the shadow's copies of pages it shares with memory, made now) */
#endif
void rb_mem_note(u64 at, u64 size) {   /* (host.c too: modules loaded) */
    if (rb_switch < 0) rb_switch = kernel_rb_switch();
    if (!rb_switch) return;
#if defined(_WIN32) || defined(__linux__) || defined(__APPLE__)
    rb_shadow_note(at, size);
#endif
    LONG i = InterlockedIncrement(&rb_mem_nchanged) - 1;
    if (i < RB_CHANGES) { rb_mem_changed[i][0] = at; rb_mem_changed[i][1] = size; }
    else rb_mem_ovf_mark(at, size);
}
/* ---- the memory map's recent changes, for a crash report (kernel_fault_report) ----
 * Every commit and decommit of guest memory the kernel makes (and a rollback load's, hle_rb_state.c), the last 1024,
 * with when and on which host thread: a fault on an address that is not mapped then says what last happened there.
 * Always on: an entry is a few stores. */
typedef struct MemEvent { u64 ns, addr, size; u32 tid; char kind; } MemEvent;
static MemEvent mem_events[1024];
static volatile LONG64 mem_event_n;
void kernel_mem_event(char kind, u64 addr, u64 size) {
    LONG64 i = InterlockedIncrement64(&mem_event_n) - 1;
    MemEvent *e = &mem_events[i & 1023];
    e->ns = now_ns(); e->addr = addr; e->size = size; e->tid = GetCurrentThreadId(); e->kind = kind;
}
static const char *mem_event_name(char k) {
    return k == 'C' ? "committed" : k == 'D' ? "decommitted (UnmapPhysicalMemory)" : k == 'U' ? "unmapped (UnmapMemory)" :
           k == 'L' ? "pages decommitted by a rollback load, within" : k == 'R' ? "pages recommitted by a rollback load, within" :
           k == 'K' ? "given back (UnmapPhysicalMemory), KEPT COMMITTED (SSBU_RB_DCDEFER in a rollback fight, SSBU_DCDEFER_ALL outside)" :
           k == 'M' ? "pages a rollback load gave back, KEPT COMMITTED (SSBU_RB_DCDEFER), within" : "?";
}
/* (host.c, a crash's report) What the kernel's map and Windows say about guest address g, and the recent changes near it.
 * 0, nothing said: g is in none of the guest's reservations (a host pointer, 0xffff...: the report says so). */
static const struct { u64 base, size; } guest_areas[] = {{HEAP_BASE, HEAP_LIMIT}, {ALIAS_BASE, ALIAS_SIZE}, {STACK_BASE, STACK_SIZE}, {KERNEL_BASE, TLR_AREA}};
int kernel_fault_report(void (*line)(const char *), u64 g) {
    char t[320];
    MEMORY_BASIC_INFORMATION m;
    int have = VirtualQuery(G2H(g), &m, sizeof m) != 0, guest = 0;
    for (u32 i = 0; have && i < sizeof guest_areas / sizeof *guest_areas; i++)   /* (the kernel's own reservations) */
        if (m.AllocationBase == G2H(guest_areas[i].base)) guest = 1;
    if (have && m.AllocationBase && g >= 0x7100000000ull && g < NATIVE_BASE) guest = 1;   /* (a module's reservation, host.c) */
    if (!guest) return 0;
    int locked = TryEnterCriticalSection(&klock), found = 0;
    for (u32 i = 0; i < region_count; i++)
        if (g >= regions[i].base && g < regions[i].base + regions[i].size) {
            snprintf(t, sizeof t, "  kernel map: %#llx in the region %#llx..%#llx (state %#x, permission %u)%s\n", g, regions[i].base,
                     regions[i].base + regions[i].size, regions[i].state, regions[i].perm, locked ? "" : " (read without the kernel's lock)");
            line(t); found = 1;
        }
    if (locked) LeaveCriticalSection(&klock);
    if (!found) { snprintf(t, sizeof t, "  kernel map: %#llx is in no region of the guest's%s\n", g, locked ? "" : " (read without the kernel's lock)"); line(t); }
    {
        snprintf(t, sizeof t, "  Windows: the page is %s, protection %#lx, in the run %p..%p of the reservation at %p\n",
                 m.State == MEM_COMMIT ? "committed" : m.State == MEM_RESERVE ? "reserved, not committed" : "free",
                 (unsigned long)m.Protect, m.BaseAddress, (u8 *)m.BaseAddress + m.RegionSize, m.AllocationBase);
        line(t);
    }
    LONG64 n = mem_event_n, from = n > 1024 ? n - 1024 : 0;
    u64 now = now_ns();
    int shown = 0;
    line("  the memory map's changes within 16 MB of it, newest first (of the last 1024 changes):\n");
    for (LONG64 i = n - 1; i >= from && shown < 24; i--) {
        MemEvent *e = &mem_events[i & 1023];
        if (e->addr + e->size + (16ull << 20) < g || e->addr > g + (16ull << 20)) continue;
        snprintf(t, sizeof t, "    %.3f s ago, host thread %lu: %#llx..%#llx %s%s\n", (double)(now - e->ns) / 1e9, (unsigned long)e->tid,
                 e->addr, e->addr + e->size, mem_event_name(e->kind), g >= e->addr && g < e->addr + e->size ? "  <- holds the address" : "");
        line(t); shown++;
    }
    if (!shown) line("    (none)\n");
    line("  the last 6 changes anywhere:\n");
    for (LONG64 i = n - 1; i >= from && i >= n - 6; i--) {
        MemEvent *e = &mem_events[i & 1023];
        snprintf(t, sizeof t, "    %.3f s ago, host thread %lu: %#llx..%#llx %s\n", (double)(now - e->ns) / 1e9, (unsigned long)e->tid,
                 e->addr, e->addr + e->size, mem_event_name(e->kind));
        line(t);
    }
    return 1;
}
static void *commit(u64 at, u64 size, const char *what) {
    kernel_mem_event('C', at, size);
    rb_mem_note(at, size);
    void *p = VirtualAlloc(G2H(at), size, MEM_COMMIT, PAGE_READWRITE);
    if (!p) rt_fatal("kernel: cannot commit %llu KiB at %#llx for %s (error %lu)", size >> 10, at, what, (unsigned long)GetLastError());
    return p;
}

/* ---- (0.5.4) SSBU_RB_DCDEFER: memory the game gives back, kept committed during a rollback fight ----
 * Crash reports of 0.5.1 and 0.5.2 (online matches): a thread that a rollback load does not put back - the gpu
 * thread copying a binding, a task worker - read guest memory that was "reserved, not committed": given back
 * with svc UnmapPhysicalMemory by the game (jemalloc's purge, from whatever thread frees), or decommitted by a
 * rollback load because the loaded state had not committed it yet. SSBU Arena 0.2.77 (SSBU_RB_DCDEFER) keeps
 * such pages committed for the length of a rollback match; this is the same idea on this kernel and its ring.
 * While a rollback fight is on (kernel_rb_defer_fight, hle_rb_core.c), an UnmapPhysicalMemory of the alias area
 * does all it did (the GPU's queue and the renderer told, the ring told, the region gone from the memory map) but
 * leaves the pages committed with their bytes; a rollback load that would decommit a page the loaded state did
 * not have (hle_rb_state.c) keeps it the same way. Two bits a page: KEPT (given back, still committed) and ZERO
 * (given back in this fight). A MapPhysicalMemory clears the ZERO pages it maps anew (not in a region of the
 * memory map before it), as a fresh commit is zero pages - also after a load brought back a frame from before an
 * earlier clear, which is why ZERO stays for the whole fight. At the fight's end the KEPT pages the game has not
 * taken again are decommitted for real (SSBU_RB_DCDEFER=2: kept until the game takes them again). The guest sees
 * what it saw before: the region gone from its map, zeros when it maps the range again. Outside a rollback fight,
 * outside the alias area or unaligned: decommitted at once, as before. SSBU_RB_DCDEFER=0: off (as 0.5.3). */
static int dcd_mode = -1;
static volatile int dcd_fight;
static DcDefer dcd = {.lo = ~0ull};   /* (the bits: rb_dcdefer.h) */
static SRWLOCK dcd_lock = SRWLOCK_INIT;
#define DCD_PAGES (ALIAS_SIZE >> 12)
static int dcd_mode_now(void) {
    if (dcd_mode < 0) { const char *e = getenv("SSBU_RB_DCDEFER"); dcd_mode = e && *e ? atoi(e) : 1; if (dcd_mode < 0 || dcd_mode > 2) dcd_mode = 1; }
    return dcd_mode;
}
/* The alias pages [*i0, *i1) of [at, at + size), whole pages of the alias area only. */
static int dcd_pages_of(u64 at, u64 size, u64 *i0, u64 *i1) {
    if (!size || (at & 0xFFF) || (size & 0xFFF) || at < ALIAS_BASE || at >= ALIAS_BASE + ALIAS_SIZE || size > ALIAS_BASE + ALIAS_SIZE - at) return 0;
    *i0 = (at - ALIAS_BASE) >> 12; *i1 = *i0 + (size >> 12);
    return 1;
}
static int dcd_maps(void) {   /* (made on the first page kept: 2 MiB of address space each, pages committed as touched) */
    if (!dcd.kept) dcd.kept = VirtualAlloc(NULL, DCD_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!dcd.zero) dcd.zero = VirtualAlloc(NULL, DCD_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    return dcd.kept && dcd.zero;
}
/* ---- (0.5.5) SSBU_DCDEFER_ALL: memory the game gives back, kept committed outside rollback fights too ----
 * The top crash family of 0.5.3 / 0.5.4 (28-30/11: 21 reports, 14 PCs, all offline: training, local matches): the
 * plugin ml_combo_fx calls the game's WorkModule set_int (main+0x4e4620) with an index far past the array
 * (0xcc01), so the game writes 0x66008 bytes past it - into heap pages it had given back (UnmapPhysicalMemory)
 * 6-145 s before: "reserved, not committed", a crash. On the console the stray write most likely lands in memory
 * still mapped and goes unnoticed. 6 more reports of other families read or wrote such pages. With this on (default
 * 1), a give-back outside a rollback fight keeps the pages committed with their bytes, as SSBU_RB_DCDEFER does in a
 * fight: the guest's view is the same (the region gone from its map, zeros when it maps the range again: the ZERO
 * bit, cleared by dcd_taken), only a stray access no longer faults. At most SSBU_DCDEFER_ALL_MB (default 256) are kept
 * this way; past that, decommitted at once as before. The rollback's savestates see committed pages as the game's:
 * the first save of a fight or of its set-up (rb_save -> kernel_dcd_hold(1)) first decommits for real what was kept
 * outside, and nothing more is kept that way until the fight ends (kernel_dcd_hold(0)) - in a fight with savestates
 * only SSBU_RB_DCDEFER's own rules apply, as in 0.5.4. SSBU_DCDEFER_ALL=0: off (as 0.5.4); SSBU_RB_DCDEFER=0: all off. */
static int dcd_all = -1;
static long long dcd_all_cap;   /* (pages) */
volatile int dcd_held_flag;   /* (savestates in use: a fight or its set-up, kernel_dcd_hold; read by rb_save) */
#define dcd_held dcd_held_flag
static long long dcd_out_calls, dcd_out_pages, dcd_out_capped, dcd_out_released;
/* (the status lines, never reset; dcd_lock) give-backs kept outside a fight and their pages, past the cap; pages cleared
 * when mapped again, in how many runs, and the time it took (under the kernel's lock) */
static long long dcd_st_maps, dcd_st_map_pages, dcd_st_unmaps, dcd_st_unmap_pages;   /* (klock) */
static long long dcd_st_kept, dcd_st_kept_pages, dcd_st_capped, dcd_st_cleared, dcd_st_clear_runs, dcd_st_clear_ns;
static int dcd_all_now(void) {
    if (dcd_all < 0) {
        const char *e = getenv("SSBU_DCDEFER_ALL"), *m = getenv("SSBU_DCDEFER_ALL_MB");
        long long mb = m && *m ? atoll(m) : 256;
        if (mb < 0) mb = 0;
        dcd_all_cap = mb << 8;
        dcd_all = !(e && *e == '0');
    }
    return dcd_all;
}
/* (svc UnmapPhysicalMemory, klock held) 1: [at, at + size) is kept committed (the caller does not decommit it) */
static int dcd_keep(u64 at, u64 size) {
    u64 i0, i1;
    int fight = dcd_fight;
    if ((!fight && (dcd_held || !dcd_all_now())) || dcd_mode_now() <= 0 || !dcd_pages_of(at, size, &i0, &i1)) return 0;
    AcquireSRWLockExclusive(&dcd_lock);
    fight = dcd_fight;
    int ok = dcd_keep_policy(dcd_mode, fight, dcd_all, dcd_held, dcd.now, (long long)(i1 - i0), dcd_all_cap) && dcd_maps();
    if (ok) {
        dcd_mark(&dcd, i0, i1);
        if (fight) { dcd.calls++; dcd.pages += (long long)(i1 - i0); }
        else { dcd_out_calls++; dcd_out_pages += (long long)(i1 - i0); dcd_st_kept++; dcd_st_kept_pages += (long long)(i1 - i0); }
    } else if (!fight && !dcd_held) { dcd_out_capped++; dcd_st_capped++; }
    ReleaseSRWLockExclusive(&dcd_lock);
    if (ok && !fight) {
        static volatile LONG said;
        if (!InterlockedExchange(&said, 1))
            fprintf(stderr, "[kernel] memory the game gives back is kept committed outside rollback fights too (SSBU_DCDEFER_ALL=1, "
                            "at most %lld MB; 0: decommitted at once as 0.5.4): a stray access to it no longer crashes\n", dcd_all_cap >> 8);
    }
    return ok;
}
/* (the status lines) what SSBU_RB_DCDEFER / SSBU_DCDEFER_ALL kept and cleared so far */
void kernel_dcd_status(void) {
    AcquireSRWLockShared(&dcd_lock);
    long long kept = dcd_st_kept, kp = dcd_st_kept_pages, capped = dcd_st_capped, cl = dcd_st_cleared, runs = dcd_st_clear_runs, ns = dcd_st_clear_ns, now = dcd.now;
    ReleaseSRWLockShared(&dcd_lock);
    fprintf(stderr, "[status] physical memory: %lld maps (%.1f MB), %lld give-backs (%.1f MB)\n", dcd_st_maps, dcd_st_map_pages / 256.0, dcd_st_unmaps, dcd_st_unmap_pages / 256.0);
    if (!kept && !capped && !cl) return;
    fprintf(stderr, "[status] memory given back: %lld give-backs kept committed outside fights (%.1f MB), %lld past the cap; "
                    "%lld pages cleared when mapped again (%lld runs, %.1f ms); %.1f MB kept now\n",
            kept, kp * 4096.0 / 1048576.0, capped, cl, runs, ns / 1e6, now * 4096.0 / 1048576.0);
}
/* (svc UnmapPhysicalMemory, decommitted for real) its pages are not kept any more */
static void dcd_forget(u64 at, u64 size) {
    u64 i0, i1;
    if (!dcd.kept || !dcd_pages_of(at, size, &i0, &i1)) return;
    AcquireSRWLockExclusive(&dcd_lock);
    dcd_unmark(&dcd, i0, i1);
    ReleaseSRWLockExclusive(&dcd_lock);
}
/* (klock held) Is alias page i in a region of the memory map? */
static int dcd_mapped(uint64_t i, void *ctx) {
    (void)ctx;
    u64 a = ALIAS_BASE + (i << 12);
    u32 lo = 0, hi = region_count;
    while (lo < hi) { u32 m = (lo + hi) / 2; if (regions[m].base <= a) lo = m + 1; else hi = m; }
    return lo && a < regions[lo - 1].base + regions[lo - 1].size;
}
static void dcd_clear(uint64_t i, uint64_t j, void *ctx) { (void)ctx; memset(G2H(ALIAS_BASE + (i << 12)), 0, (size_t)((j - i) << 12)); }
/* (svc MapPhysicalMemory, after the commit and before the region is added; klock held) The pages given back in
 * this fight that it maps anew are cleared: zeros, as a fresh commit. A plain write, which the write watch and
 * the state map see as any other (the commit's rb_mem_note has the ring take the range whole anyway). */
static void dcd_taken(u64 at, u64 size) {
    u64 i0, i1;
    if (!dcd.zero || !dcd_pages_of(at, size, &i0, &i1)) return;
    AcquireSRWLockExclusive(&dcd_lock);
    long long z = dcd.zeroed, r = dcd.zero_calls;
    u64 t0 = now_ns();
    dcd_take(&dcd, i0, i1, dcd_fight, dcd_mapped, dcd_clear, NULL);
    if (dcd.zeroed != z) { dcd_st_cleared += dcd.zeroed - z; dcd_st_clear_runs += dcd.zero_calls - r; dcd_st_clear_ns += (long long)(now_ns() - t0); }
    ReleaseSRWLockExclusive(&dcd_lock);
}
/* (hle_rb_state.c: a rollback load is about to decommit page p, which the loaded state did not have) 1: kept
 * committed instead (the caller leaves it as it is). The guest threads are held: no system call runs meanwhile. */
int kernel_rb_keep_page(void *p) {
    u64 i0, i1;
    if (!dcd_fight || dcd_mode_now() <= 0 || !dcd_pages_of(H2G(p), 0x1000, &i0, &i1)) return 0;
    AcquireSRWLockExclusive(&dcd_lock);
    int ok = dcd_fight && dcd_maps();
    if (ok) { dcd_mark(&dcd, i0, i1); dcd.load_pages++; }
    ReleaseSRWLockExclusive(&dcd_lock);
    return ok;
}
static void dcd_release(uint64_t i, uint64_t j, void *ctx) {   /* (the fight's end: as UnmapPhysicalMemory would have) */
    (void)ctx;
    u64 at = ALIAS_BASE + (i << 12), size = (j - i) << 12;
    gpu_memory_unmapping(at, size);
    watch_decommitting(at, size);
    rb_mem_note(at, size);
    kernel_mem_event('D', at, size);
    VirtualFree(G2H(at), size, MEM_DECOMMIT);
}
/* (hle_rb_state.c rb_save, a save while not held: a fight's or its set-up's first; hle_rb_core.c, a fight's end) on: the
 * pages SSBU_DCDEFER_ALL kept outside a fight that the game has not taken again are decommitted for real now, as
 * UnmapPhysicalMemory would have, before the savestate sees them; and no more are kept outside a fight until off. */
void kernel_dcd_hold(int on) {
    if (!on) { dcd_held = 0; return; }
    if (dcd_held) return;
    dcd_held = 1;
    if (!dcd.kept || dcd_fight) return;   /* (in a rollback fight: its own rules, kernel_rb_defer_fight) */
    u64 t0 = now_ns();
    EnterCriticalSection(&klock);   /* (no MapPhysicalMemory / UnmapPhysicalMemory meanwhile) */
    AcquireSRWLockExclusive(&dcd_lock);
    long long freed = dcd_fight ? 0 : dcd_end(&dcd, 1, dcd_mapped, dcd_release, NULL);
    long long calls = dcd_out_calls, pages = dcd_out_pages, capped = dcd_out_capped;
    dcd_out_released += freed;
    dcd_out_calls = dcd_out_pages = dcd_out_capped = 0;
    ReleaseSRWLockExclusive(&dcd_lock);
    LeaveCriticalSection(&klock);
    if (calls || freed || capped)
        fprintf(stderr, "[kernel] savestates in use: memory kept committed outside a fight (SSBU_DCDEFER_ALL) decommitted now: %.1f MB in %.1f ms "
                        "(since the last time: %lld give-backs kept, %.1f MB; %lld past the cap, decommitted at once)\n",
                freed * 4096.0 / 1048576.0, (now_ns() - t0) / 1e6, calls, pages * 4096.0 / 1048576.0, capped);
}
/* (hle_rb_core.c, at a rollback fight's start (1) and end (0), on the main thread) At the end the kept pages the
 * game has not taken again are decommitted for real, as UnmapPhysicalMemory would have (=2: left for the game). */
void kernel_rb_defer_fight(int on) {
    if (dcd_mode_now() <= 0) return;
    if (on) { if (!dcd_fight) kernel_dcd_hold(1); dcd_fight = 1; return; }   /* (what SSBU_DCDEFER_ALL kept before: let go first) */
    if (!dcd_fight) return;
    EnterCriticalSection(&klock);   /* (no MapPhysicalMemory / UnmapPhysicalMemory meanwhile) */
    AcquireSRWLockExclusive(&dcd_lock);
    dcd_fight = 0;
    long long freed = dcd.kept ? dcd_end(&dcd, dcd_mode, dcd_mapped, dcd_release, NULL) : 0;
    DcDefer s = dcd;
    dcd.calls = dcd.pages = dcd.load_pages = dcd.zeroed = dcd.zero_calls = 0;
    dcd.peak = dcd.now;
    ReleaseSRWLockExclusive(&dcd_lock);
    LeaveCriticalSection(&klock);
    if (!s.calls && !s.load_pages && !s.zeroed && !freed) return;
    fprintf(stderr, "[rb] memory the game gave back in the fight kept committed (SSBU_RB_DCDEFER=%d): %lld give-backs, %.1f MB, "
                    "and %lld pages a load would have decommitted; at most %.1f MB at once; %lld pages cleared when mapped again "
                    "(%lld times); decommitted now %.1f MB%s\n",
            dcd_mode, s.calls, s.pages * 4096.0 / 1048576.0, s.load_pages, s.peak * 4096.0 / 1048576.0, s.zeroed, s.zero_calls,
            freed * 4096.0 / 1048576.0, dcd_mode == 2 ? " (=2: the rest stays until the game maps it)" : "");
}

/* ---- thread lifetime ---------------------------------------------------------------
 * With SSBU_THREAD_RECYCLING=1, as on the console: a thread object lives while its thread runs
 * or a handle names it, and once it has exited and its handle is closed, its place in threads[],
 * its handle and its thread-local region go to the next ones. Without it nothing of a thread is
 * ever freed, as before: a session that has made KERNEL_THREADS threads, running or not, stops at the
 * next ("too many threads").
 *
 * A thread leaves the tables at once. Its KThread, Cpu and thread-local region, and its host
 * thread's handle, wait until its host thread has ended, which the next thread made or object
 * freed checks (WaitForSingleObject(host, 0)): exit_thread runs on the exiting thread itself,
 * which is still on its way out then. Windows signals a thread's handle once it has ended; the
 * POSIX shim once its start routine has returned, after which it touches nothing of ours (it
 * never signals the guest main thread's, a DuplicateHandle: that one is never freed there). The
 * only other holder of a thread's Cpu is the fiber made of the thread itself (hle_fiber.c), which
 * runs on that thread's own stack: nothing can resume it once the thread has ended.
 *
 * Not freed with a thread, outside this file: the Linux and macOS platform layer's 256 KiB signal
 * stack of each host thread (linux/win32.c, address space only until a signal runs on it), and
 * hle_fiber.c's slot of a thread made a fiber (16384 slots, "too many fibers"). */
static void reap(void) {
    for (KThread **p = &dead; *p;) {
        KThread *t = *p;
        if (t->host && WaitForSingleObject(t->host, 0) != WAIT_OBJECT_0) { p = &t->next_dead; continue; }
        *p = t->next_dead;
        if (t->host) CloseHandle(t->host);
        spare_tlrs[nspare_tlrs++] = t->tlr;   /* (committed, its memory-map region kept) */
        _aligned_free(t->cpu);
        free(t);
    }
}

static void drop_thread(KThread *t) {
    for (u32 i = 0; i < nthreads; i++)
        if (threads[i] == t) { threads[i] = threads[--nthreads]; threads[i]->place = i; ended[i] = ended[nthreads]; break; }
    t->next_dead = dead;
    dead = t;
    reap();
}

/* ---- priorities and cores ------------------------------------------------------------
 * A thread's priority (0 highest to 63 lowest; an application's 28 to 59, which are nn::os's 0 to
 * 31 plus 28, its default 16 being 44 here) is kept as given and answered back, and its core as
 * given to CreateThread; SetThreadCoreMask is kept nowhere, GetThreadCoreMask's mask is 0x7 and
 * GetCurrentProcessorNumber 0, whatever the thread. The host is not told about cores either: host
 * threads run on any processor (in ssbu-recomp, whose SSBU_OS_CONSOLE_CORES pins three, that cost
 * frame rate on a busy PC).
 *
 * SSBU_CORE_MASKS=1 gives the console's answers instead, with its checks, as Atmosphere's
 * open-source kernel has them (mesosphere's kern_svc_thread.cpp and kern_k_thread.cpp): priorities
 * 28 to 59 and cores 0 to 2 only, a new thread's mask its core alone, -2 for the core the
 * process's (0, from the program's metadata), -1 for no ideal core and -3 to keep it in
 * SetThreadCoreMask, and GetCurrentProcessorNumber the thread's ideal core, or the first of its
 * mask without one - where the console's scheduler mostly keeps it, not where it is right now. Off
 * by default until a play session has been run with it: a value the console refuses was taken
 * before, and the game may keep data by processor number.
 *
 * With SSBU_HOST_PRIORITIES=1 the host thread's priority follows the guest's, in four bands: above
 * normal (28 to 43, nn::os's 0 to 15), normal (44), below normal (45 to 55) and lowest (56 to 59,
 * nn::os's 28 to 31; ssbu-recomp's bands, less its highest for 0 to 4) - never above the
 * renderer's and input's own threads (above normal) or audio's (time critical). The platform
 * layer (linux/win32.c) makes them quality-of-service classes on macOS (user-interactive, which
 * every thread starts in, for the top two; user-initiated; utility, which Apple silicon may run on
 * its efficiency cores) and nice values on Linux (0, 0, 2, 5: nothing real-time, nothing above
 * where threads start). macOS sets only the calling thread's class, so each thread sets its own:
 * at its start, and as it leaves a system call after its priority changed. Off by default: the
 * console lends a waiting thread's priority to the owner of the mutex it waits for and this does
 * not, so while every processor is busy a low thread holding what a high one waits for runs low;
 * and on Linux a thread lowered cannot be raised again without RLIMIT_NICE of 20 or more (or
 * root), so there the switch is left off without it. */
static int valid_priority(i32 priority) { return priority >= 0 && priority <= 63 && PRIORITIES >> priority & 1; }

static int host_band(i32 priority) {
    return priority < 44 ? THREAD_PRIORITY_ABOVE_NORMAL : priority == 44 ? THREAD_PRIORITY_NORMAL :
           priority < 56 ? THREAD_PRIORITY_BELOW_NORMAL : THREAD_PRIORITY_LOWEST;
}

/* (SSBU_HOST_PRIORITIES) On the thread itself: its host priority after its guest one. A thread
 * starts in the normal band (KThread.band 0). */
static void follow_priority(KThread *t) {
    int band = host_band(__atomic_load_n(&t->priority, __ATOMIC_RELAXED));
    if (band == t->band) return;
    t->band = band;
    SetThreadPriority(GetCurrentThread(), band);
}

#ifdef __linux__
static int nice_reversible(void) {
    struct rlimit r;
    return geteuid() == 0 || (getrlimit(RLIMIT_NICE, &r) == 0 && (r.rlim_cur == RLIM_INFINITY || r.rlim_cur >= 20));
}
#else
static int nice_reversible(void) { return 1; }
#endif

/* SetThreadCoreMask's arguments, checked in mesosphere's order; -2 becomes the process's core. */
static u32 check_core_mask(i32 *core, u64 *mask) {
    if (*core == -2) { *core = 0; *mask = 1; return R_OK; }   /* (the mask is not looked at) */
    if (*mask & ~CORES) return R_INVALID_CORE;
    if (!*mask) return R_INVALID_COMBINATION;
    if (*core >= 0 && *core <= 3) return *mask >> *core & 1 ? R_OK : R_INVALID_COMBINATION;
    return *core == -1 || *core == -3 ? R_OK : R_INVALID_CORE;
}

static i32 processor_of(i32 core, u64 mask) { return core >= 0 ? core : __builtin_ctzll(mask); }

/* ---- threads --------------------------------------------------------------------- */
static KThread *dropped;   /* (late starts) records of threads dropped by a load, for the next ones: never freed, a look at the table without the lock may still read one */
static u32 dropped_n;
u32 kernel_rb_dropped(void) { return dropped_n; }   /* (how many so far) */
static KThread *new_thread(u64 entry, u64 arg, u64 stack_top, i32 priority, i32 core) {
    if (nthreads >= thread_limit) {
        fprintf(stderr, "[kernel] %llu guest threads made, %u in the table, which holds %u\n", (unsigned long long)next_thread_id - 1, nthreads, thread_limit);
        rt_fatal("kernel: too many threads: this session has made %u, the most there is room for. Start the game again to go on", nthreads);
    }
    KThread *t = dropped;   /* (one a load dropped before it had run) */
    Cpu *cpu = t ? t->cpu : NULL;
    if (t) { dropped = t->next_dead; memset(t, 0, sizeof *t); }
    else t = calloc(1, sizeof *t);
    if (nthreads == thread_limit / 4 * 3)
        fprintf(stderr, "[kernel] %u guest threads made in this session: %u more and the game has to be started again\n", nthreads, thread_limit - nthreads);
    t->place = nthreads;
    ended[nthreads] = 0;   /* (before the count: the census reads without the lock) */
    threads[nthreads] = t;
    nthreads++;
    if (nthreads > threads_most) threads_most = nthreads;
    InitializeConditionVariable(&t->woken);
    t->entry = entry; t->arg = arg; t->stack_top = stack_top; t->priority = priority; t->core = core;
    t->mask = (u32)core < 3 ? 1ull << core : CORES;   /* (any core without SSBU_CORE_MASKS) */
    t->processor = (u32)core < 3 ? core : 0;
    t->id = next_thread_id++;
    {   /* (SSBU_RB_IO_TRACE=1, test aid: the guest threads made and ended, to name the one behind a rollback's "LOAD
         * refused: another number of guest threads than at the save"; hle_fs.c traces the files) */
        static int trace = -1;
        if (trace < 0) { const char *e = getenv("SSBU_RB_IO_TRACE"); trace = e && *e == '1'; }
        if (trace) fprintf(stderr, "[rb-io] guest thread %u made: entry %#llx, priority %d, core %d (%u threads)\n", (unsigned)t->id,
                           (unsigned long long)entry, (int)priority, (int)core, (unsigned)nthreads);
    }
    if (recycle) reap();
    if (nspare_tlrs) {
        t->tlr = spare_tlrs[--nspare_tlrs];
        memset(G2H(t->tlr), 0, 0x1000);   /* (a new thread's starts zeroed) */
    } else {
        if (tlr_next == KERNEL_BASE + TLR_AREA) rt_fatal("kernel: out of thread-local regions");
        t->tlr = tlr_next;
        tlr_next += 0x1000;
        commit(t->tlr, 0x1000, "a thread-local region");
        kernel_add_region(t->tlr, 0x1000, GM_TLS, 3);
    }
    t->cpu = cpu ? cpu : _aligned_malloc(sizeof *t->cpu, 64);
    memset(t->cpu, 0, sizeof *t->cpu);
    t->cpu->thread = t;
    t->cpu->tpidrro = t->tlr;
    t->cpu->sp = stack_top;
    t->cpu->x[0] = arg;
    t->handle = new_handle(OBJ_THREAD, t);
    return t;
}

/* SSBU_THREAD_TEST=<n> (a test aid, off by default): when the game starts its first thread, n guest threads that do nothing
 * are made, started and ended first, 32 at a time, each with a record in the rollback's table as one held in a fight has: a
 * session that has gone on for hours, in a second. */
#define TEST_ENTRY 1ull   /* (no guest code is at 1, nor at 2) */
/* SSBU_THREAD_TEST_EVERY=<ms>[,<n>[,<s>]] (likewise): one guest thread more, which every ms milliseconds makes and starts one that ends at
 * once, n times (2000), the first after s seconds (0) - through the game's own system calls, so past the networked fight's barrier as the game's: threads
 * that come and go in the middle of holds, saves and loads. */
#define TEST_MAKER 2ull
void rb_thread_record(void *kthread);   /* (hle_rb_state.c) */
void *rb_thread_ended(void);            /* (likewise: the calling thread is held no more; -> its scratch stack, to give back) */
static DWORD WINAPI thread_main(LPVOID param);
static void thread_test(void) {
    static int done;
    if (done) return;
    done = 1;
    const char *e = getenv("SSBU_THREAD_TEST_EVERY");
    if (e && atoi(e) > 0) {
        EnterCriticalSection(&klock);
        KThread *m = new_thread(TEST_MAKER, 0, 0, 44, -1);
        m->started = 1;
        m->host = CreateThread(NULL, HOST_STACK, thread_main, m, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
        LeaveCriticalSection(&klock);
        fprintf(stderr, "[kernel] SSBU_THREAD_TEST_EVERY=%s: guest threads made and ended all along (a test)\n", e);
    }
    e = getenv("SSBU_THREAD_TEST");
    int n = e ? atoi(e) : 0;
    if (n <= 0) return;
    fprintf(stderr, "[kernel] SSBU_THREAD_TEST=%d: that many guest threads made and ended now (a test)\n", n);
    for (int left = n; left > 0;) {
        KThread *t[32];
        int k = left < 32 ? left : 32;
        EnterCriticalSection(&klock);
        for (int i = 0; i < k; i++) {
            t[i] = new_thread(TEST_ENTRY, 0, 0, 44, -1);
            t[i]->started = 1;
            t[i]->host = CreateThread(NULL, HOST_STACK, thread_main, t[i], STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
            if (!t[i]->host) rt_fatal("kernel: cannot start a host thread (error %lu)", (unsigned long)GetLastError());
        }
        LeaveCriticalSection(&klock);
        for (int i = 0; i < k; i++) WaitForSingleObject(t[i]->host, INFINITE);
        left -= k;
    }
    fprintf(stderr, "[kernel] SSBU_THREAD_TEST: done, %u places of the table taken\n", nthreads);
}

#ifndef _WIN32
/* Linux and macOS: a thread leaves from wherever it is by jumping back to its start (ExitThread
 * would be pthread_exit, which unwinds every guest frame on the way out). (RT_SETJMP: recomp.h's,
 * which on macOS leaves the signal mask alone - nothing changes it on a guest thread.) */
static __thread jmp_buf *exit_point;
#endif

/* ---- late ends (rollback, SSBU_RB_LATE_END) ----
 * A guest thread that ends while a networked fight runs ends for the game at once - exited, its handle signalled, whoever waits
 * for it woken - and no wait for pads holds it or the main thread. Its host thread stays, parked in the kernel's wait at the end of
 * exit_thread, until no state kept has the thread alive (kernel_rb_let_go, at the main thread's safe points): until then a
 * load can put it back to where it was at the save, as any parked thread. Before, it waited for the pads first; and with the main
 * thread waiting for it in the kernel, pads still guessed, it went on, and no state from before could be loaded any more. */
static volatile u32 leaving_n;
static u32 leaving_most;
static long long leaves, leaves_undone, leaves_slow, looks, looks_ended;   /* (looks: waits with a time limit, 0 included, on a guest thread in a fight: what they find hangs on the computer; those that found it ended) */
int (*kernel_rb_end_late)(void);   /* (hle_rb_core.c, set while a networked fight runs) 1: this end is a late one */
u32 kernel_rb_leaving(void) { return leaving_n; }
void kernel_rb_leaving_said(long long out[6]) { out[0] = leaves; out[1] = leaves_undone; out[2] = leaving_most; out[3] = leaves_slow; out[4] = looks; out[5] = looks_ended; }
int kernel_rb_state_has(const void *state, const void *kthread);
/* The main thread at a safe point, nobody held: the threads that ended and that none of these states has alive go now; it waits until
 * they are past the kernel's lock for the last time, so that no hold counts them. */
void kernel_rb_let_go(void *const *states, int n) {
    KThread *go[64];
    u32 k = 0;
    EnterCriticalSection(&klock);
    for (u32 i = 0; i < nthreads && k < 64; i++) {
        KThread *t = threads[i];
        if (ended[i] || t->leaving != 1) continue;
        int has = 0;
        for (int s = 0; s < n && !has; s++) has = kernel_rb_state_has(states[s], t);
        if (has) continue;
        t->leaving = 2; go[k++] = t;
        WakeConditionVariable(&t->woken);
    }
    LeaveCriticalSection(&klock);
    if (!k) return;
    u64 until = now_ns() + 100000000ull;
    for (u32 i = 0; i < k; i++)
        while (go[i]->leaving == 2) {
            if (now_ns() > until) { leaves_slow++; break; }   /* (it goes when it gets the processor; a hold until then counts it, and waits for it to park or go) */
            SwitchToThread();
        }
}

extern int (*kernel_rb_io_enter)(void *kthread, const char *what);
extern void (*kernel_rb_io_leave)(int token);
static _Noreturn void exit_thread(KThread *t) {
    int late = kernel_rb_end_late && kernel_rb_end_late();   /* ("late ends") */
    int io = !late && kernel_rb_io_enter ? kernel_rb_io_enter(t, "a guest thread ending") : 0;   /* (SSBU_RB_IO_BARRIER) */
    {   static int trace = -1;   /* (SSBU_RB_IO_TRACE=1: see new_thread) */
        if (trace < 0) { const char *e = getenv("SSBU_RB_IO_TRACE"); trace = e && *e == '1'; }
        if (trace) fprintf(stderr, "[rb-io] guest thread %u ends (entry %#llx)\n", (unsigned)t->id, (unsigned long long)t->entry);
    }
    void *scratch = late ? NULL : rb_thread_ended();
    EnterCriticalSection(&klock);
    t->exited = 1;
    if (!late) ended[t->place] = 1;   /* (a late one has not left yet: its record goes on into the states) */
    objects[index_of(t->handle)].signaled = 1;
    notify(&objects[index_of(t->handle)]);
    if (late) {
        t->leaving = 1; leaving_n++; leaves++;
        if (leaving_n > leaving_most) leaving_most = leaving_n;
        while (t->leaving == 1) kwait(t, ~0ull);   /* (a load may take this thread away from here, back to before its end) */
        scratch = rb_thread_ended();   /* (counted for a hold until here, and awake: no save or load is at work) */
        t->leaving = 0; leaving_n--;
        ended[t->place] = 1;
    }
    if (recycle) release(index_of(t->handle));   /* (freed now if its handle was closed already) */
    LeaveCriticalSection(&klock);
    if (io && kernel_rb_io_leave) kernel_rb_io_leave(io);
    sleep_thread_cleanup();
    if (scratch) VirtualFree(scratch, 0, MEM_RELEASE);   /* (only now: a hold waits for this thread until it counts as ended) */
#ifndef _WIN32
    if (exit_point) RT_LONGJMP(*exit_point, 1);
#endif
    ExitThread(0);
}

static void thread_test_maker(Cpu *c) {
    const char *e = getenv("SSBU_THREAD_TEST_EVERY"), *comma = strchr(e, ',');
    i64 ms = atoi(e);
    int n = comma ? atoi(comma + 1) : 2000;
    if (comma) comma = strchr(comma + 1, ',');
    c->x[0] = comma ? (u64)atoi(comma + 1) * 1000000000 : 0;   /* (to begin in the fight) */
    if (c->x[0]) rt_svc(c, 0x0B);
    for (int i = 0; i < n; i++) {
        c->x[0] = (u64)(ms * 1000000);
        rt_svc(c, 0x0B);
        c->x[1] = TEST_ENTRY; c->x[2] = c->x[3] = 0; c->x[4] = 44; c->x[5] = 0;
        rt_svc(c, 0x08);
        c->x[0] = c->x[1];
        rt_svc(c, 0x09);
    }
}

#ifndef __APPLE__
__thread Cpu *rt_thread_cpu;   /* (a crash report, host.c: this host thread's own guest registers; on a fiber hle_fiber.c knows better) */
#endif
static DWORD WINAPI thread_main(LPVOID param) {
    KThread *t = param;
#ifndef __APPLE__
    rt_thread_cpu = t->cpu;
#endif
    char where[96];
    WCHAR desc[128];   /* for the profiler and debuggers */
    i32 priority = __atomic_load_n(&t->priority, __ATOMIC_RELAXED);
#ifdef _WIN32
    _snwprintf(desc, 127, L"guest thread %llu (%hs, priority %d)", t->id, rt_describe(t->entry, where, sizeof where), priority);
#else
    swprintf(desc, 127, L"guest thread %llu (%s, priority %d)", (unsigned long long)t->id, rt_describe(t->entry, where, sizeof where), priority);
#endif
    desc[127] = 0;
    SetThreadDescription(GetCurrentThread(), desc);
    if (host_priorities) follow_priority(t);
#ifndef _WIN32
    jmp_buf out;
    exit_point = &out;
    if (RT_SETJMP(out)) return 0;
#endif
    fp_look(t, "its start, priority", (u32)priority);   /* (Linux: a new thread has its maker's mode) */
    if (t->entry == TEST_ENTRY) rb_thread_record(t);   /* (SSBU_THREAD_TEST) */
    else if (t->entry == TEST_MAKER) thread_test_maker(t->cpu);
    else rt_call(t->cpu, t->entry);
    exit_thread(t);
}

static void start_host(KThread *t) {
    t->host = CreateThread(NULL, HOST_STACK, thread_main, t, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
    if (!t->host) rt_fatal("kernel: cannot start a host thread (error %lu)", (unsigned long)GetLastError());
}
static u32 start_late(void) {
    u32 n = 0;
    if (late_n) for (u32 i = 0; i < nthreads; i++) if (threads[i]->late) { threads[i]->late = 0; start_host(threads[i]); n++; }
    late_n = 0;
    return n;
}
u32 kernel_rb_start_late(void) {
    if (!late_n) return 0;
    EnterCriticalSection(&klock);
    u32 n = start_late();
    LeaveCriticalSection(&klock);
    return n;
}
u32 kernel_rb_thread_count(void) { return nthreads; }

Cpu *kernel_main_thread(u32 *handle) {
    u64 top = STACK_BASE + STACK_SIZE - 0x10000;
    commit(top - MAIN_STACK, MAIN_STACK, "the main stack");
    EnterCriticalSection(&klock);
    kernel_add_region(top - MAIN_STACK, MAIN_STACK, GM_STACK, 3);
    KThread *t = new_thread(0, 0, top, 44, 0);
    t->started = 1;
    DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), &t->host, 0, FALSE, DUPLICATE_SAME_ACCESS);
    LeaveCriticalSection(&klock);
    if (host_priorities) follow_priority(t);
    *handle = t->handle;
#ifndef __APPLE__
    rt_thread_cpu = t->cpu;
#endif
    return t->cpu;
}

/* ---- userspace mutexes (svcArbitrateLock / Unlock) --------------------------------
 * The mutex word holds the owner's thread handle, plus WAITERS when the kernel has queued
 * threads on it. Unlocking hands the mutex directly to the longest-waiting thread. */
static void mutex_release(u64 addr) {
    u32 count;
    KThread *next = first_waiting(WAIT_MUTEX, addr, &count);
    if (!next) { st32(addr, 0); return; }
    unqueue(next);   /* this is what the waiter is watching for */
    st32(addr, next->mutex_tag | (count > 1 ? WAITERS : 0));
    kwake(next);
}

/* Give `t` the mutex if it is free (1), otherwise queue it behind the current owner (0). */
static int mutex_acquire_or_queue(KThread *t, u64 addr, u32 tag) {
    for (;;) {
        u32 v = ld32(addr);
        if (v == 0) {
            if (cas32(addr, 0, tag)) return 1;
        } else if (cas32(addr, v, v | WAITERS)) {
            t->mutex_tag = tag;
            enqueue(t, WAIT_MUTEX, addr);
            return 0;
        }
    }
}

/* ---- the system calls ------------------------------------------------------------ */
static u32 get_info(Cpu *c, u32 id, u64 sub, u64 *out) {
    (void)c;
    u64 image = 0;
    for (u32 i = 0; i < region_count; i++)
        if (regions[i].state == GM_CODE || regions[i].state == GM_CODE_DATA) image += regions[i].size;
    switch (id) {
    case 0: *out = 0x7; break;                          /* cores an application may use */
    case 1: *out = 0x0FFFFFFFF0000000ull; break;        /* priorities 28..59 */
    case 2: *out = ALIAS_BASE; break;
    case 3: *out = ALIAS_SIZE; break;
    case 4: *out = HEAP_BASE; break;
    case 5: *out = HEAP_LIMIT; break;
    case 6: case 21: *out = 0xCD500000ull; break;       /* memory an application gets on the console */
    case 7: case 22: *out = image + heap_size; break;
    case 8: *out = 0; break;                            /* no debugger */
    case 11: {   /* entropy; with SSBU_FIXED_SEED a function of the seed (docs/TESTING-RUNS.md) */
        static int fixed = -1;
        static u64 seed;
        if (fixed < 0) fixed = fixed_seed_parse(getenv("SSBU_FIXED_SEED"), &seed);
        *out = fixed ? fixed_entropy(seed, sub) : 0x9E3779B97F4A7C15ull * (sub + 1) ^ now_ns();
        break;
    }
    case 12: *out = ASPACE_BASE; break;
    case 13: *out = ASPACE_SIZE; break;
    case 14: *out = STACK_BASE; break;
    case 15: *out = STACK_SIZE; break;
    case 16: *out = 0x1000000; break;                   /* system resource size, from the program's metadata */
    case 17: *out = 0; break;
    case 18: *out = 0x01006A800016E000ull; break;       /* program id */
    case 20: *out = 0; break;
    case 23: *out = 1; break;                           /* is an application */
    default:
        fprintf(stderr, "[kernel] svcGetInfo: unknown id %u (sub %llu)\n", id, sub);
        return R_INVALID_ENUM;
    }
    return R_OK;
}

/* An object signalled ends the call (the first in the handles), otherwise a cancel, otherwise a
 * timeout of 0; else the thread waits in each object's queue until a signal of one of them
 * (notify), a cancel or the deadline wakes it, and looks again. */
/* (SSBU_RB_STDBENCH, hle_rb_core.c's rollback bench: test only) told when the display's buffer queue (ipc_vi.c) has no
 * free buffer for the game (2) and when it next hands one out (3): between the two the guest main thread only waits
 * for the display - the end of its tick. Unset (the default): nothing is called. */
void (*kernel_pace_hook)(int phase);
static u32 wait_objects(Cpu *c, u64 handles, u32 count, i64 timeout, u32 *index) {
    KThread *me = c->thread;
    u64 deadline = deadline_of(timeout);
    KWaitNode local[64], *nodes = count <= 64 ? local : malloc(count * sizeof *nodes);
    if (!nodes) rt_fatal("kernel: svcWaitSynchronization on %u handles", count);
    u32 r = ~0u;
    if (timeout >= 0 && kernel_rb_end_late && kernel_rb_end_late())
        for (u32 i = 0; i < count; i++) {
            u32 k = slot_of(ld32(handles + 4 * i));
            if (k && objects[k].type == OBJ_THREAD) { looks++; looks_ended += objects[k].signaled != 0; }
        }
    while (r == ~0u) {
        for (u32 i = 0; i < count && r == ~0u; i++) {
            u32 h = ld32(handles + 4 * i), k = recycle ? index_of(h) : slot_of(h);   /* (recycling: held, closed or not) */
            if (!k) r = R_INVALID_HANDLE;
            else if (objects[k].signaled) { *index = i; r = R_OK; }
            else nodes[i] = (KWaitNode){me, &objects[k], NULL, NULL, i};
        }
        if (r != ~0u) break;
        if (me->cancelled) { me->cancelled = 0; r = R_CANCELLED; break; }
        if (timeout == 0) { r = R_TIMEOUT; break; }
        for (u32 i = 0; i < count; i++) {   /* (at the end of each queue: first come first) */
            KObject *o = nodes[i].object;
            nodes[i].prev = o->last;
            if (o->last) o->last->next = &nodes[i]; else o->first = &nodes[i];
            o->last = &nodes[i];
        }
        me->wait = WAIT_OBJECTS;
        me->nodes = nodes;
        me->wait_count = count;
        int more = kwait(me, deadline);
        if (me->wait == WAIT_OBJECTS) unqueue_objects(me);   /* (woken by the deadline, or by the host for nothing) */
        if (!more) r = R_TIMEOUT;
    }
    if (nodes != local) free(nodes);
    return r;
}

/* With recycling the wait holds its objects, as the console's does: one whose handle another
 * thread closes meanwhile is still waited on (an exiting thread whose handle was closed is still
 * seen signalled), and is freed when the wait ends. (The handle array is the waiting thread's
 * own: it does not change under the wait.) */
static u32 wait_synchronization(Cpu *c, u64 handles, u32 count, i64 timeout, u32 *index) {
    if (!recycle) return wait_objects(c, handles, count, timeout, index);
    for (u32 i = 0; i < count; i++)
        if (!slot_of(ld32(handles + 4 * i))) return R_INVALID_HANDLE;
    for (u32 i = 0; i < count; i++) objects[index_of(ld32(handles + 4 * i))].waits++;
    u32 r = wait_objects(c, handles, count, timeout, index);
    for (u32 i = 0; i < count; i++) {
        u32 k = index_of(ld32(handles + 4 * i));
        objects[k].waits--;
        release(k);
    }
    return r;
}

static u32 wait_for_address(Cpu *c, u64 addr, u32 type, i32 value, i64 timeout) {
    KThread *me = c->thread;
    i32 v = (i32)ld32(addr);
    if (type == 0 || type == 1) { if (!(v < value)) return R_INVALID_STATE; }
    else if (type == 2) { if (v != value) return R_INVALID_STATE; }
    else return R_INVALID_ENUM;
    if (type == 1) st32(addr, (u32)(v - 1));
    if (timeout == 0) return R_TIMEOUT;
    u64 deadline = deadline_of(timeout);
    enqueue(me, WAIT_ADDRESS, addr);
    while (me->wait == WAIT_ADDRESS)
        if (!kwait(me, deadline)) { unqueue(me); return R_TIMEOUT; }
    return R_OK;
}

static u32 signal_to_address(u64 addr, u32 type, i32 value, i32 count) {
    u32 waiting;
    KThread *t = first_waiting(WAIT_ADDRESS, addr, &waiting);
    if (type == 1) {
        if ((i32)ld32(addr) != value) return R_INVALID_STATE;
        st32(addr, (u32)(value + 1));
    } else if (type == 2) {
        if ((i32)ld32(addr) != value) return R_INVALID_STATE;
        i32 next = value + 1;
        if (waiting) next = count <= 0 ? value - 2 : ((i32)waiting <= count ? value - 1 : value);
        st32(addr, (u32)next);
    } else if (type != 0) return R_INVALID_ENUM;
    for (i32 n = 0; t && (count <= 0 || n < count); n++) {
        unqueue(t);
        kwake(t);
        t = first_waiting(WAIT_ADDRESS, addr, &waiting);
    }
    return R_OK;
}

static u32 wait_condition(Cpu *c, u64 mutex, u64 key, u32 tag, i64 timeout) {
    KThread *me = c->thread;
    u64 deadline = deadline_of(timeout);
    u32 others;
    mutex_release(mutex);
    st32(key, 1);
    me->mutex_tag = tag;
    me->cv_mutex = mutex;
    enqueue(me, WAIT_CONDITION, key);
    while (me->wait == WAIT_CONDITION)
        if (!kwait(me, deadline)) {
            unqueue(me);
            first_waiting(WAIT_CONDITION, key, &others);
            if (!others) st32(key, 0);
            return R_TIMEOUT;                       /* the caller re-locks the mutex itself */
        }
    while (me->wait == WAIT_MUTEX) kwait(me, ~0ull);   /* the signaller queued us on the mutex */
    return R_OK;
}

static void signal_condition(u64 key, i32 count) {
    u32 waiting;
    KThread *t = first_waiting(WAIT_CONDITION, key, &waiting);
    for (i32 n = 0; t && (count <= 0 || n < count); n++) {
        unqueue(t);
        /* the woken thread must own the mutex again before it returns: queued on it instead, it
         * is woken when the mutex is handed to it */
        if (mutex_acquire_or_queue(t, t->cv_mutex, t->mutex_tag)) kwake(t);
        t = first_waiting(WAIT_CONDITION, key, &waiting);
    }
    if (!t) st32(key, 0);
}

static void system_call(Cpu *c, u32 n) {
    KThread *me = c->thread;
    KObject *o;
    u64 *x = c->x;
    if (rt_trace) fprintf(stderr, "[svc %#04x] thread %llu x0=%#llx x1=%#llx x2=%#llx x3=%#llx\n", n, me->id, x[0], x[1], x[2], x[3]);

    void skyline_note_sleep(unsigned long long ns);
    int movie_preroll_skip(u64 ns);
    /* calls that never touch shared kernel state */
    switch (n) {
    case 0x0B:   /* SleepThread(ns): non-positive values are yield requests */
        if ((i64)x[0] > 0 && movie_preroll_skip(x[0])) {   /* (hle_movie.c: a movie's pre-roll with nothing left to wait for) */
            SwitchToThread();
            return;
        }
        if ((i64)x[0] > 0) skyline_note_sleep(x[0]);   /* (hle_skyline.c: ARCropolis' event thread going round) */
        if ((i64)x[0] > 0) {
            if (rb_switch > 0) {   /* (rollback: a kwait nothing wakes but a hold, so a hold can park it) */
                u64 deadline = now_ns() + x[0];
                EnterCriticalSection(&klock);
                while (kwait(me, deadline)) {}
                LeaveCriticalSection(&klock);
            } else sleep_ns(x[0]);
        } else SwitchToThread();
        return;
    case 0x10:                                           /* GetCurrentProcessorNumber (see "priorities and cores") */
        x[0] = core_masks ? (u32)__atomic_load_n(&me->processor, __ATOMIC_RELAXED) : 0;
        return;
    case 0x1E: x[0] = rt_ticks(); return;                /* GetSystemTick */
    case 0x27:                                           /* OutputDebugString(ptr, len) */
        fprintf(stderr, "[guest] %.*s%s", (int)x[1], P(const char, x[0]), x[1] && P(const char, x[0])[x[1] - 1] == '\n' ? "" : "\n");
        x[0] = R_OK;
        return;
    case 0x26:                                           /* Break(reason, address, size) */
        if (x[2] == 4 && x[1])   /* the info is a failed result */
            rt_fatal("the guest aborted on result %#x (module %u, description %u)", ld32(x[1]), ld32(x[1]) & 0x1FF, (ld32(x[1]) >> 9) & 0x1FFF);
        rt_fatal("the guest called svcBreak (reason %#llx, info %#llx, size %#llx)", x[0], x[1], x[2]);
#ifdef __APPLE__   /* (not exit(): atexit handlers and C++ destructors under the threads still running - Metal's, AppKit's - can crash on the way out) */
    case 0x07: fprintf(stderr, "guest process exited\n"); kernel_thread_line("end"); perf_session_clean_exit(); rt_upnp_remove(); ExitProcess(0);
#else
    case 0x07: fprintf(stderr, "guest process exited\n"); kernel_thread_line("end"); perf_session_clean_exit(); exit(0);
#endif
    case 0x0A: exit_thread(me);
    case 0x1F: {   /* ConnectToNamedPort(name) -> session handle */
        void *s = ipc_connect(P(const char, x[1]));
        if (!s) rt_fatal("svcConnectToNamedPort(\"%s\"): no such port here", P(const char, x[1]));
        x[0] = R_OK; x[1] = kernel_new_session(s);
        return;
    }
    case 0x21: case 0x22: {   /* SendSyncRequest(handle) / ...WithUserBuffer(buffer, size, handle) */
        u32 h = (u32)(n == 0x21 ? x[0] : x[2]);
        void *s = kernel_session_of(h);
        if (!s) { x[0] = R_INVALID_HANDLE; return; }
        x[0] = ipc_request(c, s, n == 0x21 ? c->tpidrro : x[0], n == 0x21 ? 0x100 : x[1]);
#if defined(_WIN32) || defined(__APPLE__)
        {   /* (rollback: the display buffer was handed out or refused - hle_rb_core.c rb_wait_point; no lock is held here) */
            extern volatile LONG rb_vi_point; void rb_wait_point(Cpu *c);
            if (rb_vi_point) rb_wait_point(c);
        }
#endif
        return;
    }
    }

    EnterCriticalSection(&klock);
    switch (n) {
    case 0x01: {   /* SetHeapSize(size) -> address */
        u64 size = x[1];
        if (size > HEAP_LIMIT) { x[0] = R_OUT_OF_MEMORY; break; }
        if (size > heap_size) commit(HEAP_BASE + heap_size, size - heap_size, "the heap");
        if (heap_size) unmap_range(HEAP_BASE, heap_size);
        heap_size = size;
        if (size) kernel_add_region(HEAP_BASE, size, GM_HEAP, 3);
        x[0] = R_OK; x[1] = HEAP_BASE;
        break;
    }
    case 0x02: case 0x03: x[0] = R_OK; break;            /* SetMemoryPermission / SetMemoryAttribute */
    case 0x04: {   /* MapMemory(dst, src, size): the pages appear at dst; here, as a copy (see "memory mappings") */
        u32 i = 0;
        while (i < 1024 && maps[i].size) i++;
        if (i == 1024) rt_fatal("kernel: too many memory mappings");
        commit(x[0], x[2], "a memory mapping");
        u64 t0 = now_ns();
        memcpy(G2H(x[0]), G2H(x[1]), x[2]);
        map_copy_ns += now_ns() - t0;
        maps[i].dst = x[0]; maps[i].src = x[1]; maps[i].size = x[2];
        if (map_guard) guard_source(i);
        kernel_add_region(x[0], x[2], GM_STACK, 3);
        maps_made++;
        map_bytes += x[2];
        if (++maps_live > maps_peak) maps_peak = maps_live;
        x[0] = R_OK;
        break;
    }
    case 0x05: {   /* UnmapMemory(dst, src, size) */
        for (u32 i = 0; i < 1024; i++)
            if (maps[i].size && maps[i].dst == x[0]) {
                unguard_source(i);
                u64 t0 = now_ns();
                memcpy(G2H(maps[i].src), G2H(maps[i].dst), maps[i].size);
                map_copy_ns += now_ns() - t0;
                gpu_memory_unmapping(maps[i].dst, maps[i].size);   /* (queued GPU work and the renderer may read it) */
                watch_decommitting(maps[i].dst, maps[i].size);
                rb_mem_note(maps[i].dst, maps[i].size);
                kernel_mem_event('U', maps[i].dst, maps[i].size);
                VirtualFree(G2H(maps[i].dst), maps[i].size, MEM_DECOMMIT);
                unmap_range(maps[i].dst, maps[i].size);
                maps[i].size = 0;
                maps_live--;
            }
        x[0] = R_OK;
        break;
    }
    case 0x06: query_memory(x[0], x[2]); x[0] = R_OK; x[1] = 0; break;
    case 0x08: {   /* CreateThread(entry, arg, stack top, priority, core) -> handle */
        i32 priority = (i32)x[4], core = (i32)x[5];
        if (core_masks) {
            if (core == -2) core = 0;   /* the process's core */
            if ((u32)core > 2) { x[0] = R_INVALID_CORE; break; }
            if (!valid_priority(priority)) { x[0] = R_INVALID_PRIORITY; break; }
        }
        KThread *t = new_thread(x[1], x[2], x[3], priority, core);
        x[0] = R_OK; x[1] = t->handle;
        break;
    }
    case 0x09:     /* StartThread(handle) */
        if (!(o = object_of(c, (u32)x[0], OBJ_THREAD))) { x[0] = R_INVALID_HANDLE; break; }
        o->thread->started = 1;
        if (late_now && c->thread == rb_main_kthread) { if (!late_n) late_polls = 0; o->thread->late = 1; late_n++; }   /* (its host thread at a safe point: "late starts") */
        else start_host(o->thread);
        x[0] = R_OK;
        break;
    case 0x0C:     /* GetThreadPriority(handle) -> priority */
        if (!(o = object_of(c, (u32)x[1], OBJ_THREAD))) { x[0] = R_INVALID_HANDLE; break; }
        x[0] = R_OK; x[1] = (u32)o->thread->priority;
        break;
    case 0x0D:     /* SetThreadPriority(handle, priority): the host's follows as the thread leaves its system call */
        if (core_masks && !valid_priority((i32)x[1])) { x[0] = R_INVALID_PRIORITY; break; }
        if (!(o = object_of(c, (u32)x[0], OBJ_THREAD))) { x[0] = R_INVALID_HANDLE; break; }
        __atomic_store_n(&o->thread->priority, (i32)x[1], __ATOMIC_RELAXED);
        requeue(o->thread);
        x[0] = R_OK;
        break;
    case 0x0E:     /* GetThreadCoreMask(handle) -> ideal core, mask */
        if (!(o = object_of(c, (u32)x[2], OBJ_THREAD))) { x[0] = R_INVALID_HANDLE; break; }
        x[0] = R_OK; x[1] = (u32)o->thread->core; x[2] = core_masks ? o->thread->mask : CORES;
        break;
    case 0x0F: {   /* SetThreadCoreMask(handle, ideal core, mask): with SSBU_CORE_MASKS kept, never given to the host thread (see "priorities and cores") */
        i32 core = (i32)x[1];
        u64 mask = x[2];
        u32 r = core_masks ? check_core_mask(&core, &mask) : R_OK;
        if (r) { x[0] = r; break; }
        if (!(o = object_of(c, (u32)x[0], OBJ_THREAD))) { x[0] = recycle ? R_INVALID_HANDLE : R_OK; break; }   /* (without recycling any handle, as before) */
        if (!core_masks) { x[0] = R_OK; break; }
        KThread *t = o->thread;
        if (core == -3) {   /* (a kept ideal core must be in the new mask) */
            if (t->core >= 0 && !(mask >> t->core & 1)) { x[0] = R_INVALID_COMBINATION; break; }
            core = t->core;
        }
        t->core = core;
        t->mask = mask;
        __atomic_store_n(&t->processor, processor_of(core, mask), __ATOMIC_RELAXED);
        x[0] = R_OK;
        break;
    }
    case 0x11:     /* SignalEvent(handle) */
        if (!(o = object_of(c, (u32)x[0], OBJ_EVENT))) { x[0] = R_INVALID_HANDLE; break; }
        o->signaled = 1;
        notify(o);
        x[0] = R_OK;
        break;
    case 0x12:     /* ClearEvent(handle) */
        if (!(o = object_of(c, (u32)x[0], OBJ_EVENT))) { x[0] = R_INVALID_HANDLE; break; }
        o->signaled = 0;
        x[0] = R_OK;
        break;
    case 0x16: {   /* CloseHandle(handle) */
        if (recycle) { x[0] = close_handle((u32)x[0]); break; }
        u32 k = (u32)x[0] - 0xA000;
        if (k < HANDLES && objects[k].type == OBJ_SESSION) { ipc_close(objects[k].session); objects[k].type = OBJ_FREE; }
        if (k < HANDLES && (objects[k].type == OBJ_EVENT || objects[k].type == OBJ_MEMORY)) objects[k].type = OBJ_FREE;
        x[0] = R_OK;   /* thread objects stay: their thread may still be running */
        break;
    }
    case 0x17: {   /* ResetSignal(handle) */
        u32 k = slot_of((u32)x[0]);
        if (!k) { x[0] = R_INVALID_HANDLE; break; }
        x[0] = objects[k].signaled && objects[k].type == OBJ_EVENT ? R_OK : R_INVALID_STATE;
        if (objects[k].type == OBJ_EVENT) objects[k].signaled = 0;
        break;
    }
    case 0x18: {   /* WaitSynchronization(handles, count, timeout) -> index */
        u32 index = 0;
        x[0] = wait_synchronization(c, x[1], (u32)x[2], (i64)x[3], &index);
        x[1] = index;
        break;
    }
    case 0x19:     /* CancelSynchronization(thread): its WaitSynchronization ends, now or the next */
        if (!(o = object_of(c, (u32)x[0], OBJ_THREAD))) { x[0] = R_INVALID_HANDLE; break; }
        o->thread->cancelled = 1;
        if (o->thread->wait == WAIT_OBJECTS) {   /* (only that wait: a mutex, a condition variable, an address wait on) */
            unqueue_objects(o->thread);
            kwake(o->thread);
        }
        x[0] = R_OK;
        break;
    case 0x1A:     /* ArbitrateLock(owner handle, mutex address, own handle) */
        if (ld32(x[1]) == ((u32)x[0] | WAITERS)) {
            me->mutex_tag = (u32)x[2];
            enqueue(me, WAIT_MUTEX, x[1]);
            while (me->wait == WAIT_MUTEX) kwait(me, ~0ull);
        }
        x[0] = R_OK;
        break;
    case 0x1B: mutex_release(x[0]); x[0] = R_OK; break;  /* ArbitrateUnlock(mutex address) */
    case 0x1C: x[0] = wait_condition(c, x[0], x[1], (u32)x[2], (i64)x[3]); break;
    case 0x1D: signal_condition(x[0], (i32)x[1]); x[0] = R_OK; break;
    case 0x25:     /* GetThreadId(handle) -> id */
        if (!(o = object_of(c, (u32)x[1], OBJ_THREAD))) { x[0] = R_INVALID_HANDLE; break; }
        x[0] = R_OK; x[1] = o->thread->id;
        break;
    case 0x24: x[0] = R_OK; x[1] = 0x51; break;          /* GetProcessId */
    case 0x29: {   /* GetInfo(id, handle, sub id) -> value */
        u64 value = 0;
        x[0] = get_info(c, (u32)x[1], x[3], &value);
        x[1] = value;
        break;
    }
    case 0x2C:     /* MapPhysicalMemory(address, size): back part of the alias area with memory */
        commit(x[0], x[1], "physical memory");
        dcd_st_maps++; dcd_st_map_pages += (long long)(x[1] >> 12);
        dcd_taken(x[0], x[1]);   /* (SSBU_RB_DCDEFER: pages given back and kept committed are zeros again, as a fresh commit) */
        kernel_add_region(x[0], x[1], GM_HEAP, 3);
        x[0] = R_OK;
        break;
    case 0x2D: {   /* UnmapPhysicalMemory(address, size) */
        int kept = dcd_keep(x[0], x[1]);   /* (SSBU_RB_DCDEFER: in a rollback fight, left committed until it ends) */
        dcd_st_unmaps++; dcd_st_unmap_pages += (long long)(x[1] >> 12);
        gpu_memory_unmapping(x[0], x[1]);   /* (queued GPU work and the renderer may read it) */
        watch_decommitting(x[0], x[1]);
        rb_mem_note(x[0], x[1]);
        kernel_mem_event(kept ? 'K' : 'D', x[0], x[1]);
        if (!kept) { dcd_forget(x[0], x[1]); VirtualFree(G2H(x[0]), x[1], MEM_DECOMMIT); }
        unmap_range(x[0], x[1]);
        x[0] = R_OK;
        break;
    }
    case 0x34: x[0] = wait_for_address(c, x[0], (u32)x[1], (i32)x[2], (i64)x[3]); break;
    case 0x35: x[0] = signal_to_address(x[0], (u32)x[1], (i32)x[2], (i32)x[3]); break;
    case 0x15: {   /* CreateTransferMemory(address, size, permission) -> handle: lent memory stays where it is */
        x[1] = new_handle(OBJ_MEMORY, NULL);
        x[0] = R_OK;
        break;
    }
    case 0x45: {   /* CreateEvent() -> writable handle, readable handle (one object here) */
        u32 h = new_handle(OBJ_EVENT, NULL);
        objects[index_of(h)].refs = 2;
        x[0] = R_OK; x[1] = h; x[2] = h;
        break;
    }
    default:
        LeaveCriticalSection(&klock);
        rt_fatal("system call %#x is not implemented by the native kernel", n);
    }
    LeaveCriticalSection(&klock);
    if (rt_trace) fprintf(stderr, "[svc %#04x] -> %#llx (x1=%#llx)\n", n, x[0], x[1]);
}

/* (rollback: hle_rb_core.c's barrier) A guest thread waiting for the barrier's window naps as SleepThread does under
 * rollback - a kwait nothing wakes but its deadline or a hold - so a savestate's hold parks it there, in the kernel's own
 * wait, as any sleeping thread. */
void kernel_rb_nap(void *kthread, u32 ms) {
    KThread *me = kthread;
    if (!me) { Sleep(ms); return; }
    u64 deadline = now_ns() + (u64)ms * 1000000ull;
    EnterCriticalSection(&klock);
    while (kwait(me, deadline)) {}
    LeaveCriticalSection(&klock);
}

/* (rollback: hle_rb_core.c's barrier before an irreversible event, SSBU_RB_IO_BARRIER - set while a networked fight runs)
 * A guest thread made or started: asked before, done after; a thread ending asks in exit_thread. */
int (*kernel_rb_io_enter)(void *kthread, const char *what);
void (*kernel_rb_io_leave)(int token);
int (*kernel_rb_io_late)(void *kthread, int start);   /* (hle_rb_core.c, SSBU_RB_LATE_START) 1: no barrier; a start is a late one */
/* The floating point mode of the threads that run the game's code: what it must be, why, and the check: fp_mode.h. Each guest thread is
 * looked at when it starts, as it enters a system call and as it leaves it (a driver runs inside: the game must not compute with what
 * it left), when a fiber goes on on it (each has a mode of its own), and the main thread at rollback's safe point too. Another mode is
 * put back, counted, and the first ones said with where they were met. What a library called from elsewhere leaves is met at the next
 * of these: the frames before may have been computed with it, and the report says so. SSBU_FP_GUARD=0: only counted. */
static volatile LONG fp_odd_n; static u64 fp_odd_id; static u32 fp_odd_mode; static char fp_odd_where[48];
static int fp_repair = -1;
volatile u32 fp_test_mode;   /* (SSBU_RB_TEST_FPMODE: hle_rb_core.c) */
void fp_look(void *kthread, const char *where, u32 n) {
    if (fp_repair < 0) { const char *e = getenv("SSBU_FP_GUARD"); fp_repair = !(e && *e == '0'); }
    u32 v = fp_mode_check(fp_repair);
    if (__builtin_expect(!v, 1)) return;
    KThread *t = kthread;
    if (!fp_repair && t) { if (t->fp_odd == v) return; t->fp_odd = v; }   /* (left as it is: once a thread and mode, not at every call) */
    LONG k = InterlockedIncrement(&fp_odd_n);
    if (k == 1) { fp_odd_id = t ? t->id : 0; fp_odd_mode = v & ~FP_MODE_ODD; snprintf(fp_odd_where, sizeof fp_odd_where, "%s %x", where, n); }
    if (k <= 8 || !(k & (k - 1)))
        fprintf(stderr, "[kernel] floating point mode %08x, not %08x, on guest thread %llu (entry %llx) at %s %x, %s: a library in this process left it (%ld times so far)\n",
                v & ~FP_MODE_ODD, FP_MODE_USUAL, (unsigned long long)(t ? t->id : 0), (unsigned long long)(t ? t->entry : 0), where, n,
                fp_repair ? "put back" : "left as it is (SSBU_FP_GUARD=0)", (long)k);
}
int fp_odd_text(char *out, size_t cap) {   /* (for a desync's report) how many times another mode was met, and the first */
    LONG n = fp_odd_n;
    if (!n) snprintf(out, cap, "the usual one (%08x) before and after every system call of the game's threads since it started", FP_MODE_USUAL);
    else snprintf(out, cap, "NOT THE USUAL ONE (%08x) %ld times, %s; the first: %08x on guest thread %llu at %s", FP_MODE_USUAL, (long)n,
                  fp_repair ? "put back each time (what was computed just before may have been computed with it)" : "left as it was", fp_odd_mode, (unsigned long long)fp_odd_id, fp_odd_where);
    return (int)n;
}
void rt_svc(Cpu *c, u32 n) {
    fp_look(c->thread, "system call", n);
    int look = late_n && c->thread == rb_main_kthread;   /* ("late starts") */
    if (look) {
        late_call_ns = now_ns();
        /* (sleeps and waits with a limit: a loop that polls for that thread is made of them; a slow frame is not) */
        if (n == 0x0B || ((n == 0x18 || n == 0x1C || n == 0x34) && (i64)c->x[3] >= 0)) {
            if (++late_polls >= 8 && kernel_rb_late_wait && kernel_rb_late_wait(LATE_POLL, 0)) kernel_rb_start_late();
        }
    }
    /* (a thread made, 0x08, or started, 0x09: review of #498 - a start changes what a state holds of the threads too) */
    static int start_on = -1;   /* (SSBU_RB_IO_START=0: a start not waited for, as before) */
    if (start_on < 0 && kernel_rb_io_enter) { const char *e = getenv("SSBU_RB_IO_START"); start_on = !(e && *e == '0'); }
    if (n == 0x09) thread_test();   /* (SSBU_THREAD_TEST) */
    int late = (n == 0x08 || n == 0x09) && kernel_rb_io_late && start_on != 0 && kernel_rb_io_late(c->thread, n == 0x09);
    if (late && n == 0x09) late_now = 1;
    int io = !late && (n == 0x08 || (n == 0x09 && start_on > 0)) && kernel_rb_io_enter ? kernel_rb_io_enter(c->thread, n == 0x08 ? "a guest thread made" : "a guest thread started") : 0;
    system_call(c, n);
    if (late) late_now = 0;
    if (look) late_call_ns = 0;
    if (io && kernel_rb_io_leave) kernel_rb_io_leave(io);
    if (host_priorities) follow_priority(c->thread);   /* (a priority changed during the call, its own or by another thread) */
    if (__builtin_expect(fp_test_mode != 0, 0)) fp_mode_set((fp_mode_get() & ~FP_MODE_MASK) | fp_test_mode);
    fp_look(c->thread, "the end of system call", n);
}

/* For diagnosis: where is every guest thread right now? */
DWORD kernel_lock_owner(void) { return (DWORD)(uintptr_t)klock.OwningThread; }

static const char *wait_state(const KThread *t) {
    return t->wait == WAIT_MUTEX ? "waiting for a mutex" : t->wait == WAIT_CONDITION ? "waiting on a condition" :
           t->wait == WAIT_ADDRESS ? "waiting on an address" : "running or in a system call";
}

/* For a freeze report: every guest thread's state and host thread id (its stack is in the host
 * threads' part of the report). Without waiting for the kernel's lock: says so when it is held. */
void kernel_thread_states(void (*line)(const char *text)) {
    char text[200];
    if (!TryEnterCriticalSection(&klock)) {
        snprintf(text, sizeof text, "  (the kernel's lock is held by thread %lu: guest thread states not read)\n", (unsigned long)kernel_lock_owner());
        line(text);
        return;
    }
    for (u32 i = 1; i < objects_top; i++) {
        KThread *t = objects[i].type == OBJ_THREAD ? objects[i].thread : NULL;
        if (!t || !t->started || t->exited || !t->host) continue;
        snprintf(text, sizeof text, "  guest thread %llu (host thread %lu, priority %d): %s\n", t->id, (unsigned long)GetThreadId(t->host), t->priority, wait_state(t));
        line(text);
    }
    LeaveCriticalSection(&klock);
}

/* (rollback build, M2) The guest memory a savestate holds: every region of the guest's memory map
 * that can change - module data, heap, stacks, thread-local regions, mapped memory - but not
 * module code or the shared fonts. On Windows the guest lives at its own addresses, among the
 * host's own allocations, so this map, not the address range, says what is the guest's. Writes
 * up to max ranges to out[] (base, size); returns how many there are. */
/* (diagnostic) The region holding guest address a: its state, base and size; -1 none. */
int kernel_rb_region_at(u64 a, u64 *base, u64 *size) {
    int s = -1;
    EnterCriticalSection(&klock);
    for (u32 i = 0; i < region_count; i++) if (a >= regions[i].base && a < regions[i].base + regions[i].size) { s = (int)regions[i].state; *base = regions[i].base; *size = regions[i].size; break; }
    LeaveCriticalSection(&klock);
    return s;
}
u32 kernel_rb_regions(u64 (*out)[2], u32 max) {
    u32 n = 0;
    EnterCriticalSection(&klock);
    for (u32 i = 0; i < region_count; i++) {
        u32 s = regions[i].state;
        if (s == GM_FREE || s == GM_CODE || s == 6 /* shared */ || s == GM_INACCESSIBLE) continue;
        if (n < max) { out[n][0] = regions[i].base; out[n][1] = regions[i].size; }
        n++;
    }
    LeaveCriticalSection(&klock);
    return n;
}

/* (rollback build, M1) The guest threads other than `self`: how many are alive, asleep in kwait,
 * in svcSleepThread, or neither (running, or in a call that doesn't wait). The ids of up to
 * `max` of the last kind go to busy[]. Read without the lock: a census, not a hold. */
void kernel_rb_census(const void *self, u32 *alive, u32 *waiting, u32 *sleeping, u64 *busy, u32 max, u32 *nbusy) {
    *alive = *waiting = *sleeping = *nbusy = 0;
    for (u32 i = 0; i < nthreads; i++) {
        if (ended[i]) continue;
        KThread *t = threads[i];
        if (!t || t == self || !t->started || thread_gone(t) || !t->host) continue;
        ++*alive;
        int s = t->rb_state;
        if (s == 1) ++*waiting;
        else if (s == 2) ++*sleeping;
        else if (*nbusy < max) busy[(*nbusy)++] = t->id;
        else ++*nbusy;
    }
}

/* (rollback build) For a hold that failed: the alive guest threads other than `self`, up to max: each one's record
 * (what kernel_rb_park is given), id, entry and host thread id. Read without the lock, as the census. */
u32 kernel_rb_list(const void *self, void **kthread, u64 *id, u64 *entry, unsigned long *tid, u32 max) {
    u32 n = 0;
    for (u32 i = 0; i < nthreads && n < max; i++) {
        if (ended[i]) continue;
        KThread *t = threads[i];
        if (!t || t == self || !t->started || thread_gone(t) || !t->host) continue;
        kthread[n] = t; id[n] = t->id; entry[n] = t->entry; tid[n] = (unsigned long)GetThreadId(t->host);
        n++;
    }
    return n;
}

/* (rollback build, M2) Wakes every guest thread from kwait, for a hold (rb_hold already set). */
void (*kernel_rb_wake_hook)(void);
void kernel_rb_wake_all(void) {
    EnterCriticalSection(&klock);
    for (u32 i = 0; i < nthreads; i++) if (!ended[i]) WakeConditionVariable(&threads[i]->woken);
    LeaveCriticalSection(&klock);
    if (kernel_rb_wake_hook) kernel_rb_wake_hook();   /* (hle_net.c: the threads in its own waits) */
}
#ifdef __linux__
/* The same for a save's hold: a thread in its sleep in kwait that `asleep` counts as parked there is left asleep. */
void kernel_rb_wake_some(int (*asleep)(void *kthread)) {
    EnterCriticalSection(&klock);
    for (u32 i = 0; i < nthreads; i++)
        if (threads[i] && !ended[i] && !(threads[i]->rb_state == 1 && !thread_gone(threads[i]) && asleep(threads[i]))) WakeConditionVariable(&threads[i]->woken);
    LeaveCriticalSection(&klock);
    if (kernel_rb_wake_hook) kernel_rb_wake_hook();
}
#endif
/* (rollback build) A guest thread in a service's own host wait (hle_net.c's poll, recv, accept) parks there during a
 * hold as in kwait: its caller holds no kernel lock, and looks at its wait again after. kthread NULL: only asks
 * whether a hold is on. 1: a hold is on (and, with a thread, it parked until the hold's end). */
int kernel_rb_park_guest(void *kthread) {
    if (!rb_hold || !kernel_rb_park) return 0;
    if (kthread) kernel_rb_park(kthread);
    return 1;
}

/* (rollback build, M2) The kernel's state for a savestate: objects, memory regions and maps, the
 * counters, every thread's record and guest registers. A thread's host handle and the condition
 * variable it sleeps on are host objects and stay as they are. A load needs the same threads, and the same ones ended:
 * a thread that had ended by the save is left out (th, cpu), since at any load of this state it has ended too and nothing
 * of it runs or is read again (kernel_rb_check). Its handle's object, which stays signalled, is in objects. */
typedef struct KSnap {
    u32 nthreads, region_count, objects_top;
    KThread *ptr[KERNEL_THREADS];
    u8 ended[KERNEL_THREADS];
    KThread th[KERNEL_THREADS];
    Cpu cpu[KERNEL_THREADS];
    KObject objects[HANDLES];   /* (up to objects_top) */
    Region regions[REGIONS];
    struct { u64 dst, src, size; } maps[1024];
    u32 maps_live;
    WaitQueue queue_pool[QUEUES], *spare_queues, *queues[QUEUES];   /* (the threads' queue pointers are into the pool) */
    u32 queues_made;
    u64 spare_tlrs[TLR_AREA / 0x1000];
    u32 nspare_tlrs;
    u64 heap_size, tlr_next, next_thread_id;
    int clock_fixed; u64 vtick; i64 clock_off;   /* the fixed clock (the end of this file) */
    u64 gpu_base, vtick_base; i64 gpu_off;
    u64 waitkey[KERNEL_THREADS];   /* (SSBU_RB_STRICT) what each thread waited on at the save: rb_wait_key */
} KSnap;

/* (SSBU_RB_STRICT=1, after FrankyFromEarthBound's OpenSmash-Ultimate PR #53: no load while a thread is at another
 * wait than at the save) A thread's wait as one number: the first object of a WaitSynchronization, or the key of
 * the mutex, condition variable or address it is queued at; 0 for none (SleepThread, running). Read under the
 * kernel's lock while the thread is held (its wait nodes are on its stack, which stays as it is). By default a load
 * puts every thread back at its saved wait whatever wait it is at now (hle_rb_state.c restores its host stack); the
 * switch is the stricter rule, for host state a thread may have changed outside guest memory between the two. */
static int rb_strict = -1;
static u64 rb_wait_key(const KThread *t) {
    if (t->wait == WAIT_OBJECTS) return t->nodes && t->wait_count ? (u64)(t->nodes[0].object - objects) + 1 : 0;
    return t->queue ? t->queue->key : 0;
}
int kernel_rb_strict(void) {
    if (rb_strict < 0) { const char *e = getenv("SSBU_RB_STRICT"); rb_strict = e && *e == '1'; }
    return rb_strict;
}

/* SSBU_RB_KPOOL=1 (OpenSmash runtime round 5, default off): a freed state's snapshot is kept (up to KPOOL_MAX) and the next save
 * fills it again, instead of a new malloc of the whole KSnap at every save (1.7 MB: the allocator maps fresh memory for it,
 * every page of it faulting in during the copy, and gives it back to the system at the state's free). */
#define KPOOL_MAX 4
static KSnap *kpool[KPOOL_MAX];
static int kpool_n, kpool_want = -1;
void *kernel_rb_save(void) {
    if (kpool_want < 0) {
        const char *e = getenv("SSBU_RB_KPOOL");
        kpool_want = !(e && *e == '0');   /* (test/os-opt: SSBU_RB_KPOOL on by default; =0 off) */
        fprintf(stderr, "[rb] kernel snapshot: %llu KB a state%s\n", (unsigned long long)(sizeof(KSnap) >> 10), kpool_want ? " (SSBU_RB_KPOOL: reused)" : "");
    }
    KSnap *s = NULL;
    if (kpool_want) { EnterCriticalSection(&klock); if (kpool_n) s = kpool[--kpool_n]; LeaveCriticalSection(&klock); }
    if (!s) s = malloc(sizeof *s);
    if (!s) return NULL;
    EnterCriticalSection(&klock);
    s->nthreads = nthreads; s->region_count = region_count;
    memcpy(s->ptr, threads, nthreads * sizeof *threads);
    for (u32 i = 0; i < nthreads; i++) {
        s->ended[i] = ended[i];
        if (ended[i]) continue;
        s->th[i] = *threads[i]; s->cpu[i] = *threads[i]->cpu; s->waitkey[i] = rb_wait_key(threads[i]);
    }
    memcpy(s->objects, objects, objects_top * sizeof *objects);
    s->objects_top = objects_top;
    memcpy(s->regions, regions, sizeof regions);
    memcpy(s->maps, maps, sizeof maps);
    s->maps_live = maps_live;
    memcpy(s->queue_pool, queue_pool, sizeof queue_pool);
    memcpy(s->queues, queues, sizeof queues);
    s->spare_queues = spare_queues; s->queues_made = queues_made;
    memcpy(s->spare_tlrs, spare_tlrs, sizeof spare_tlrs);
    s->nspare_tlrs = nspare_tlrs;
    s->heap_size = heap_size; s->tlr_next = tlr_next; s->next_thread_id = next_thread_id;
    s->clock_fixed = rb_clock_fixed; s->vtick = rb_vtick; s->clock_off = rb_clock_off;
    s->gpu_base = rb_gpu_base; s->vtick_base = rb_vtick_base; s->gpu_off = rb_gpu_off;
    LeaveCriticalSection(&klock);
    return s;
}

/* (hle_rb_state.c slot_free) A state's snapshot let go: kept for the next save (SSBU_RB_KPOOL) or freed. */
void kernel_rb_free(void *p) {
    if (!p) return;
    if (kpool_want > 0) {
        EnterCriticalSection(&klock);
        if (kpool_n < KPOOL_MAX) { kpool[kpool_n++] = p; p = NULL; }
        LeaveCriticalSection(&klock);
    }
    free(p);
}

/* (late ends) Whether that thread is alive for the game in the state: no other place would do for a load of it. */
int kernel_rb_state_has(const void *state, const void *kthread) {
    const KSnap *s = state;
    for (u32 i = 0; i < s->nthreads; i++) if (s->ptr[i] == kthread) return !s->ended[i] && s->th[i].started && !s->th[i].exited;
    return 0;
}
/* How many of the state's threads were parked at their end then and are gone now: a load needs them no more. */
u32 kernel_rb_left(const void *state) {
    const KSnap *s = state;
    u32 n = 0;
    for (u32 i = 0; i < s->nthreads && i < nthreads; i++) n += !s->ended[i] && s->th[i].leaving && s->ptr[i] == threads[i] && thread_gone(threads[i]);
    return n;
}
const char *kernel_rb_check(const void *p) {
    const KSnap *s = p;
    if (s->nthreads > nthreads) return "the guest threads differ from the save";
    for (u32 i = 0; i < s->nthreads; i++) {
        if (s->ptr[i] != threads[i]) return "the guest threads differ from the save";
        if (s->ended[i]) continue;   /* (ended now too) */
        if (ended[i] && !s->th[i].leaving) return "a guest thread ended since the save";   /* (one parked at its end then is not needed: "late ends") */
        if (threads[i]->host && !s->th[i].host) return "a guest thread started since the save";   /* (it may have ended again: the count is the save's then) */
    }
    for (u32 i = s->nthreads; i < nthreads; i++) if (threads[i]->host) return "a guest thread was made since the save";   /* (one that never ran is dropped by the load: "late starts") */
    if (kernel_rb_strict()) {
        const char *why = NULL;
        EnterCriticalSection(&klock);
        for (u32 i = 0; i < s->nthreads && !why; i++) {   /* (above them only ones that never ran) */
            const KThread *t = threads[i];
            if (t->started && !t->exited && (t->wait != s->th[i].wait || rb_wait_key(t) != s->waitkey[i]))
                why = "a guest thread is at another wait than at the save (SSBU_RB_STRICT)";
        }
        LeaveCriticalSection(&klock);
        if (why) return why;
    }
    return NULL;
}

/* A load of that state refused now and for good, whatever the threads do from here on (kernel_rb_check and the count of the
 * threads alive can be right again later): a thread that ran at the save has ended since, or one was made since. The second
 * only while no thread's record is freed (SSBU_THREAD_RECYCLING: such a thread may be gone again when it has ended), and
 * not a thread that never ran ("late starts": the load drops it). A thread of the save's that started since is one too. */
const char *kernel_rb_never(const void *p) {
    const KSnap *s = p;
    const char *why = NULL;
    EnterCriticalSection(&klock);
    if (!recycle) for (u32 i = s->nthreads; i < nthreads && !why; i++) if (threads[i]->host) why = "a guest thread was made since the save";
    for (u32 i = 0; i < s->nthreads && !why; i++) {
        if (s->ended[i]) continue;
        if (!s->th[i].host) { if (i < nthreads && threads[i] == s->ptr[i] && threads[i]->host) why = "a guest thread started since the save"; continue; }
        if (s->th[i].exited) continue;
        const KThread *t = i < nthreads && threads[i] == s->ptr[i] ? threads[i] : NULL;   /* (its place is nearly always the same) */
        for (u32 k = 0; k < nthreads && !t; k++) if (threads[k] == s->ptr[i]) t = threads[k];
        if (!t || thread_gone(t) || t->id != s->th[i].id) why = "a guest thread of the save has ended";
    }
    LeaveCriticalSection(&klock);
    return why;
}

void kernel_rb_load(const void *p) {
    const KSnap *s = p;
    EnterCriticalSection(&klock);
    while (nthreads > s->nthreads) { KThread *t = threads[--nthreads]; t->next_dead = dropped; dropped = t; dropped_n++; }   /* (kernel_rb_check: these never ran; their handles and thread-local pages go with the tables below) */
    late_n = 0; leaving_n = 0;
    for (u32 i = 0; i < nthreads; i++) {
        if (s->ended[i]) continue;   /* (ended now too, and not in the state) */
        KThread *t = threads[i];
        HANDLE host = t->host;
        int gone = thread_gone(t), leaving = t->leaving;
        CONDITION_VARIABLE woken = t->woken;
        int state = t->rb_state, band = t->band;   /* (host things: its thread, what it sleeps on, its host priority) */
        KThread *next_dead = t->next_dead;
        *t = s->th[i];
        t->host = host; t->woken = woken; t->rb_state = state; t->band = band; t->next_dead = next_dead;
        *t->cpu = s->cpu[i];
        if (gone) t->leaving = 0;   /* (ended at the save already, its host thread gone since) */
        if (leaving && !t->exited) leaves_undone++;
        leaving_n += t->leaving != 0;
        late_n += t->late;
    }
    memcpy(objects, s->objects, s->objects_top * sizeof *objects);
    if (objects_top > s->objects_top) memset(objects + s->objects_top, 0, (objects_top - s->objects_top) * sizeof *objects);   /* (not used yet at the save) */
    objects_top = s->objects_top;
    memcpy(regions, s->regions, sizeof regions);
    memcpy(maps, s->maps, sizeof maps);
    maps_live = s->maps_live;
    memcpy(queue_pool, s->queue_pool, sizeof queue_pool);
    memcpy(queues, s->queues, sizeof queues);
    spare_queues = s->spare_queues; queues_made = s->queues_made;
    memcpy(spare_tlrs, s->spare_tlrs, sizeof spare_tlrs);
    nspare_tlrs = s->nspare_tlrs;
    region_count = s->region_count;
    heap_size = s->heap_size; tlr_next = s->tlr_next; next_thread_id = s->next_thread_id;
    rb_clock_fixed = s->clock_fixed; rb_vtick = s->vtick; rb_clock_off = s->clock_off;
    rb_gpu_base = s->gpu_base; rb_vtick_base = s->vtick_base; rb_gpu_off = s->gpu_off;
    rb_clock_gen++;   /* (every thread's per-read count starts again, as after the save's safe point) */
    /* (the queues now point into the stacks as at the save, which come back at the load's end: signals wait for it) */
    if (rb_sig_defer < 0) {
        const char *e = getenv("SSBU_RB_LOAD_SIGNALS");
        rb_sig_defer = !(e && *e == '0');
        if (!rb_sig_defer) fprintf(stderr, "[kernel] SSBU_RB_LOAD_SIGNALS=0: a signal in the middle of a load wakes its waiters at once, as before\n");
    }
    rb_sig_window = 1; rb_sig_n = 0; rb_sig_stale0 = rb_sig_stale;   /* (switched off: only looked at, notify walks at once) */
    LeaveCriticalSection(&klock);
}

/* (diagnostic, counted in kernel_rb_load_done's line) Whether a queue as the load put it back disagrees with the threads'
 * records - also put back - and with what their stacks hold now: each node must lie in a waiting thread's nodes and name
 * that thread and this object. Only memory inside a thread's own nodes (its stack, as in use at the save) is read. What
 * notify would have walked in the old code: a node naming no thread was the crash, others wake a thread whose record does
 * not say it waits, or loop. */
static int rb_sig_queue_bad(const KObject *o) {
    const KWaitNode *n = o->first, *prev = NULL;
    for (int steps = 0; n; steps++) {
        const KThread *t = NULL;
        for (u32 i = 0; i < nthreads && !t; i++) {
            if (ended[i]) continue;
            const KThread *u = threads[i];
            if (u->wait == WAIT_OBJECTS && u->nodes && n >= u->nodes && n < u->nodes + u->wait_count) t = u;
        }
        if (!t || steps > 1024 || n->thread != t || n->object != o || n->prev != prev) return 1;
        prev = n; n = n->next;
    }
    return o->last != prev;
}

/* (hle_rb_state.c finish_load: every thread's stack and the main thread's are the save's again) The signals that came
 * during the load wake their waiters now. */
void kernel_rb_load_done(void) {
    EnterCriticalSection(&klock);
    if (!rb_sig_window) { LeaveCriticalSection(&klock); return; }
    rb_sig_window = 0;
    if (rb_sig_n <= 32) {
        for (u32 i = 0; i < rb_sig_n; i++) if (objects[rb_sig_k[i]].first && rb_sig_queue_bad(&objects[rb_sig_k[i]])) rb_sig_bad_after++;   /* (should stay 0) */
        for (u32 i = 0; i < rb_sig_n; i++) if (objects[rb_sig_k[i]].signaled) notify_now(&objects[rb_sig_k[i]]);
    }
    else for (u32 i = 1; i < objects_top; i++) if (objects[i].signaled && objects[i].first) notify_now(&objects[i]);
    int say = rb_sig_n && (++rb_sig_loads <= 5 || rb_sig_loads % 500 == 0 || (rb_sig_stale > rb_sig_stale0 && rb_sig_stale <= 20));
    u32 n = rb_sig_n;
    rb_sig_n = 0;
    LeaveCriticalSection(&klock);
    if (say)
        fprintf(stderr, "[kernel] a load: %u object(s) signalled during it, their waiters woken at its end (so far %lld loads; %lld signals found waiters, "
                "%lld of them a queue that disagreed with the stacks not yet put back - what crashed before; %lld disagreed still at its end)\n", n, rb_sig_loads, rb_sig_deferred, rb_sig_stale, rb_sig_bad_after);
}

/* The guest threads so far, for the log ([status] and the window's close): a session that comes near the table's end shows.
 * Nothing said while the kernel's lock is held: a game that hangs with it must still close. */
void kernel_thread_line(const char *tag) {
    u32 alive = 0;
    if (!TryEnterCriticalSection(&klock)) return;
    for (u32 i = 0; i < nthreads; i++) alive += !ended[i] && threads[i]->started;
    unsigned long long made = next_thread_id - 1;
    u32 kept = nthreads, most = threads_most;
    LeaveCriticalSection(&klock);
    fprintf(stderr, "[%s] guest threads: %llu made, %u running, %u of %u places taken (at most %u)\n", tag, made, alive, kept, thread_limit, most);
}

void kernel_dump_threads(void) {
    EnterCriticalSection(&klock);
    for (u32 i = 1; i < objects_top; i++) {
        KThread *t = objects[i].type == OBJ_THREAD ? objects[i].thread : NULL;
        if (!t || !t->started || t->exited || !t->host) continue;
        fprintf(stderr, "  thread %llu (priority %d): %s\n", t->id, t->priority, wait_state(t));
        rt_backtrace_thread(t->host, 6);
    }
    LeaveCriticalSection(&klock);
}

u32 kernel_new_session(void *session) {
    EnterCriticalSection(&klock);
    u32 h = new_handle(OBJ_SESSION, NULL);
    objects[index_of(h)].session = session;
    LeaveCriticalSection(&klock);
    return h;
}

void *kernel_session_of(u32 handle) {
    u32 k = slot_of(handle);
    return k && objects[k].type == OBJ_SESSION ? objects[k].session : NULL;
}

/* A handle native code gives the guest once more (an IPC copy handle, ipc.c): on the console a
 * handle of its own, so one more CloseHandle to come. */
void kernel_copy_handle(u32 handle) {
    EnterCriticalSection(&klock);
    u32 k = slot_of(handle);
    if (k) objects[k].refs++;
    LeaveCriticalSection(&klock);
}

u32 kernel_create_event(void) {
    EnterCriticalSection(&klock);
    u32 h = new_handle(OBJ_EVENT, NULL);
    LeaveCriticalSection(&klock);
    return h;
}

/* (an event the guest has closed: nothing, as one it was handed and closed - rt_attach_system_event's
 * - names nothing any more) */
void kernel_signal_event(u32 handle) {
    EnterCriticalSection(&klock);
    u32 k = slot_of(handle);
    if (k && objects[k].type == OBJ_EVENT) { objects[k].signaled = 1; notify(&objects[k]); }
    LeaveCriticalSection(&klock);
}

u32 rt_attach_system_event(Cpu *c, u64 system_event, int auto_clear) {
    u32 h = kernel_create_event();
    /* nn::os::AttachReadableHandleToSystemEvent(event, handle, manage the handle, clear mode) */
    rt_callsym(c, "_ZN2nn2os33AttachReadableHandleToSystemEventEPNS0_15SystemEventTypeEjbNS0_14EventClearModeE", 4,
               system_event, (u64)h, (u64)1, (u64)(auto_clear ? 1 : 0));
    return h;
}

void kernel_init(void) {
    InitializeCriticalSection(&klock);
    recycle = getenv("SSBU_THREAD_RECYCLING") && !strcmp(getenv("SSBU_THREAD_RECYCLING"), "1");
    if (recycle) fprintf(stderr, "[kernel] exited threads and their handles recycled (SSBU_THREAD_RECYCLING=1)\n");
    {   const char *e = getenv("SSBU_THREAD_LIMIT");
        int n = e ? atoi(e) : 0;
        if (n > 0 && n < (int)(sizeof threads / sizeof *threads)) {
            thread_limit = (u32)n;
            fprintf(stderr, "[kernel] SSBU_THREAD_LIMIT=%d: a table of %d guest threads (a test)\n", n, n);
        }
    }
    rt_clock_ns();   /* (the clock set up - and its line logged - before the game asks it) */
    /* Reserve the areas the guest maps into; pages are committed as they are used. The alias
     * area, where the game keeps its GPU memory, has its writes watched so that the renderer
     * learns which textures the CPU changed (GetWriteWatch). With SSBU_ROLLBACK_RING every area
     * has, for the ring too (see "the write watch, shared"). */
    static const struct { u64 base, size; const char *what; int renderer; } areas[] = {
        {HEAP_BASE, HEAP_LIMIT, "heap", 0}, {ALIAS_BASE, ALIAS_SIZE, "alias", 1}, {STACK_BASE, STACK_SIZE, "stack", 0},
        {KERNEL_BASE, TLR_AREA, "thread-local", 0},
    };
    int ring = kernel_ring_frames();
    kernel_watch_shared = ring > 0;
    rb_switch = kernel_rb_switch();   /* (SSBU_RB, rollback netplay: its savestates ask the system's write watch for every area) */
#ifdef __APPLE__
    rt_query_exact = rb_switch;   /* (the savestates ask VirtualQuery which pages are there, and which are read-only: macos/memory.c) */
#endif
    if (rb_switch && getenv("SSBU_ROLLBACK_RING") && *getenv("SSBU_ROLLBACK_RING"))
        fprintf(stderr, "[kernel] SSBU_ROLLBACK_RING left off: SSBU_RB's savestates use the write watch\n");
    for (u32 i = 0; i < sizeof areas / sizeof *areas; i++) {
        DWORD watch = areas[i].renderer || ring || rb_switch ? MEM_WRITE_WATCH : 0;
        if (VirtualAlloc(G2H(areas[i].base), areas[i].size, MEM_RESERVE | watch, PAGE_READWRITE) != G2H(areas[i].base))
            rt_fatal("kernel: cannot reserve the %s area at %#llx (Windows error %lu)", areas[i].what, areas[i].base, GetLastError());
        if (ring) watch_add(areas[i].base, areas[i].size, (areas[i].renderer ? 1u << WATCH_RENDERER : 0) | 1u << WATCH_RING);
    }
    if (ring)
        fprintf(stderr, "[kernel] the heap, stack and thread-local areas' writes watched too, and the write watch shared by the renderer and the rollback ring (SSBU_ROLLBACK_RING)\n");
    map_guard = getenv("SSBU_MAP_GUARD") && !strcmp(getenv("SSBU_MAP_GUARD"), "1");
    if (map_guard && rb_switch) {   /* (a savestate copies every mapped page, and puts the memory map back as it was) */
        map_guard = 0;
        fprintf(stderr, "[kernel] SSBU_MAP_GUARD=1 left off: rollback's savestates read every mapped page (SSBU_RB)\n");
    }
    if (map_guard && ring) {   /* (the ring reads every page the memory map has; and the watch protects the heap's pages itself, on macOS and older Linux) */
        map_guard = 0;
        fprintf(stderr, "[kernel] SSBU_MAP_GUARD=1 left off: the rollback ring reads every mapped page (SSBU_ROLLBACK_RING)\n");
    }
    if (map_guard) fprintf(stderr, "[kernel] a memory mapping's source is inaccessible while it is mapped (SSBU_MAP_GUARD=1)\n");
    priority_queues = getenv("SSBU_PRIORITY_QUEUES") && !strcmp(getenv("SSBU_PRIORITY_QUEUES"), "1");
    if (priority_queues) fprintf(stderr, "[kernel] mutex, condition variable and address waiters queued by priority, then arrival (SSBU_PRIORITY_QUEUES=1)\n");
    core_masks = getenv("SSBU_CORE_MASKS") && !strcmp(getenv("SSBU_CORE_MASKS"), "1");
    if (core_masks) fprintf(stderr, "[kernel] thread priorities and core masks checked and kept as on the console (SSBU_CORE_MASKS=1)\n");
    host_priorities = getenv("SSBU_HOST_PRIORITIES") && !strcmp(getenv("SSBU_HOST_PRIORITIES"), "1");
    if (host_priorities && !nice_reversible()) {
        host_priorities = 0;
        fprintf(stderr, "[kernel] SSBU_HOST_PRIORITIES=1 left off: a thread lowered could not be raised again (RLIMIT_NICE below 20)\n");
    }
    if (host_priorities) fprintf(stderr, "[kernel] host thread priorities follow the guest's, in four bands (SSBU_HOST_PRIORITIES=1)\n");
}

/* ---- rollback: the fixed clock ------------------------------------------------------
 * The game's system tick (svc 0x1E and the lifted CNTVCT reads both come here). Off a fight it
 * is the real 19.2 MHz counter (plus an offset, so it never steps back). In a fight
 * (rb_clock_fixed, set by hle_rb_core.c's safe point) it is rb_vtick, which the safe point
 * moves by exactly one 60 Hz frame (320,000 ticks), plus one tick per read the reading thread
 * made since that safe point, so a loop that waits for the tick to move still sees it move,
 * the same way in every replay. rb_vtick and the offset go in the savestate (KSnap). */
volatile int rb_clock_fixed;
/* The refreshes the game sees in a 60 Hz frame (display.ini's frame_rate / 60: 1, 2 or 4), as ipc_vi.c's vsync thread
 * paces them now. At 120/240 the main loop - and rollback's safe point with it - runs 2 or 4 times a logic frame. */
volatile LONG rt_refresh_mult = 1;
volatile LONG rt_refresh_hz = 60;   /* (the refreshes a second themselves: 144 is 2.4 a 60 Hz frame, rt_refresh_mult 3) */
volatile u64 rb_vtick;
static __declspec(thread) u64 tick_gen, tick_reads;
static u64 real_ticks(void) { return rt_clock_ns() * 12 / 625; }   /* (19.2 MHz) */
/* (0.5.5) SSBU_RB_CLOCK_STALL=<ms> (default 100; 0: off, as 0.5.4): the fixed clock runs for the other threads while the
 * main thread is stuck in a kernel wait in the middle of a frame. 0.5.4's top freeze family (28-30/11: 13 reports, 11
 * PCs, both games of a match): a DLC fighter's Final Smash movie (H.264) in an online rollback fight. The main thread
 * asks the movie decoder (subsdk0's MediaCodec getOutputFormat, an AMessage posted and its answer awaited) and waits in
 * the kernel; the decoder's own threads wait for times on the system tick (ALooper's delayed messages), which in a
 * fight moves only at the main thread's safe point and by a tick per read: it never gets there, and the game froze for
 * good (reproduced offline with run-ahead's savestates and Sephiroth's Final Smash; with SSBU_RB_CLOCK=0 it plays).
 * SSBU_RB_CLOCK_STALL_MOVIE=<ms> (default 20, at most the other): the bound while the video engines had a job in the last
 * 2 s (a movie plays: each of its frames waits so, 100 ms would slow it down five times).
 * Once the main thread has been in a kernel wait with no safe point for this long, a read from another thread gets the
 * real time that went by past the bound on top of the fixed clock; the next safe point adds the most handed out so to
 * the fixed clock (rb_stall_add), so no thread sees it step back. The main thread's own reads, and every read while the
 * main thread runs or waits at a safe point (for the network too), are as before: only a frame that stood still that
 * long reads differently, and it was frozen before. */
static int clock_stall_ms = -1, clock_stall_movie_ms = 20;
volatile u64 host1x_last_ns;   /* (gpu_host1x.c sets it: when the video engines last had a job; defined here, as the kernel's
                                 * test harnesses link kernel.c without gpu_host1x.c) */
static volatile u64 rb_sp_ns;                  /* (rt_clock_ns at the last fight safe point, rb_clock_frame) */
static volatile DWORD rb_sp_tid;               /* (the main thread's host thread: rb_clock_frame runs on it) */
static volatile LONG64 rb_stall_lead;          /* (ticks: the most handed out past the fixed clock in this stall) */
static u64 rb_stall_add;                       /* (ticks added to the fixed clock by the stalls so far, this fight) */
static long long rb_stalls, rb_stall_ticks_all;
/* (0.5.5) SSBU_RB_CLOCK_STALL_SYNC=1 (default; 0: as fix/rb-clock-stall above): the stall's time is not kept. With it kept,
 * rb_stall_add - real time, so a different amount on each PC and on each run - went into every later read of the clock,
 * the main thread's too, and it is not in the savestate: a relay pair (Sephiroth vs Sephiroth, the Final Smash's H.264
 * movie) went apart ~7 s into the movie, at the logic frame where one game's cinematic ended and the other's had not, and
 * the resyncs to it failed (a load put rb_vtick back but not rb_stall_add). Now a stall past the bound gives the other
 * threads the real time past it only up to 7/8 of a frame (rb_stall_cap), and nothing is kept: the next safe point moves
 * the clock by its frame as always, so every thread's clock is again the same function of the logic frame on both PCs
 * (the movie's threads get at most a frame of time a frame: the movie keeps the logic frames' pace). Only if the main
 * thread still waits SSBU_RB_CLOCK_STALL ms after the cap was reached does the old rule come in for the time past that
 * (kept, so no freeze; logged, as the games can then go apart). */
static int clock_stall_sync = 1;
/* (0.5.5, part of SYNC; SSBU_RB_CLOCK_MOVIE_REAL=0: off alone) While a movie plays (the video engines had a job in the
 * last 2 s, looked at once a frame at the safe point) the other threads read real time, continued from the fixed clock
 * and never below it; the main thread keeps the fixed clock. A Final Smash cinematic's fighter status ends on its own
 * frame count once the movie is over: with the movie on real time (as with SSBU_RB_CLOCK=0, which stayed in sync) it is
 * over before that count on both games, so the status ends on the same logic frame. With the movie on the fixed clock
 * (one frame of clock a logic frame at most, less whenever the decoder waits) it ran past the count and its real end -
 * another logic frame on each PC - ended the status. After the movie, the other threads never read less than the most
 * they were given (rb_movie_hi) until the fixed clock is past it. */
static int clock_movie_real = 1;
static volatile int rb_movie_on;               /* (a movie plays: the other threads on real time) */
static volatile i64 rb_movie_off;              /* (real_ticks() + this = their clock, set when it starts) */
static volatile LONG64 rb_movie_hi;            /* (the most they read meanwhile) */
static long long rb_movies;
static volatile u64 rb_movie_wanted_ns;        /* (kernel_rb_movie_now: a movie is being prepared - as a video engine job then) */
static void movie_begin(void) {   /* (the other threads on real time from now on, continued from the fixed clock) */
    u64 at = rb_vtick + rb_stall_add, hi = (u64)rb_movie_hi;
    if (hi > at) at = hi;
    rb_movie_off = (i64)(at - real_ticks());
    if (!rb_movie_hi) rb_movie_hi = (LONG64)at;
    MemoryBarrier();
    rb_movie_on = 1; rb_movies++;
    if (rb_movies <= 3 || !(rb_movies & (rb_movies - 1)))
        fprintf(stderr, "[rb] fixed clock: a movie plays (the video engines have work): the other threads read real time from here, the main "
                        "thread the fixed clock (SSBU_RB_CLOCK_MOVIE_REAL; %lld movies)\n", rb_movies);
}
static volatile LONG64 rb_stall_inframe;       /* (SYNC: ticks, the most handed out in this frame's stall, not kept) */
static long long rb_stalls_inframe, rb_stall_inframe_all;
static int clock_stall_now(void) {
    if (clock_stall_ms < 0) {
        const char *e = getenv("SSBU_RB_CLOCK_STALL"), *m = getenv("SSBU_RB_CLOCK_STALL_MOVIE"), *y = getenv("SSBU_RB_CLOCK_STALL_SYNC");
        clock_stall_ms = e && *e ? atoi(e) : 100; if (clock_stall_ms < 0) clock_stall_ms = 0;
        if (m && *m) clock_stall_movie_ms = atoi(m);
        if (clock_stall_movie_ms <= 0 || clock_stall_movie_ms > clock_stall_ms) clock_stall_movie_ms = clock_stall_ms;
        clock_stall_sync = !(y && *y == '0');
        { const char *r = getenv("SSBU_RB_CLOCK_MOVIE_REAL"); clock_movie_real = clock_stall_sync && !(r && *r == '0'); }
    }
    return clock_stall_ms;
}
static LONG64 rb_stall_cap(void) { LONG hz = rt_refresh_hz; return (LONG64)(19200000 / (hz > 60 ? hz : 60)) * 7 / 8; }   /* (SYNC: 7/8 of a pass) */
static void rb_stall_max(volatile LONG64 *at, LONG64 lead) {
    LONG64 was;
    while ((was = *at) < lead && InterlockedCompareExchange64(at, lead, was) != was) {}
}
u64 rt_ticks(void) {
    if (!rb_clock_fixed) return real_ticks() + (u64)rb_clock_off;
    u64 g = rb_clock_gen;
    if (tick_gen != g) { tick_gen = g; tick_reads = 0; }
    u64 v = rb_vtick + rb_stall_add + tick_reads++;
    if (rb_movie_hi && GetCurrentThreadId() != rb_sp_tid) {   /* (SSBU_RB_CLOCK_MOVIE_REAL: a movie plays or has played) */
        u64 hi = (u64)rb_movie_hi;
        if (rb_movie_on) {
            u64 r = real_ticks() + (u64)rb_movie_off;
            if (r > v) v = r;
            if (v > hi) rb_stall_max(&rb_movie_hi, (LONG64)v);
            return v;
        }
        if (v < hi) return hi + tick_reads;   /* (after it: never back) */
    }
    if (rb_main_wait_since && clock_stall_now() && GetCurrentThreadId() != rb_sp_tid) {   /* (the main thread in a kernel wait now) */
        u64 now = now_ns(), h = host1x_last_ns;
        int ms = h && now - h < 2000000000ull ? clock_stall_movie_ms : clock_stall_ms;   /* (a movie plays: its frames wait less) */
        u64 from = rb_sp_ns + (u64)ms * 1000000;
        if (rb_sp_ns && now > from) {
            LONG64 lead = (LONG64)((now - from) * 12 / 625);
            if (clock_stall_sync) {   /* (SSBU_RB_CLOCK_STALL_SYNC: up to the cap, not kept; past the cap + the long bound, kept) */
                LONG64 cap = rb_stall_cap(), over = 0;
                if (lead > cap) {
                    u64 late = from + (u64)cap * 625 / 12 + (u64)clock_stall_ms * 1000000;
                    if (now > late) over = (LONG64)((now - late) * 12 / 625);
                    lead = cap;
                }
                rb_stall_max(&rb_stall_inframe, lead);
                if (over > 0) rb_stall_max(&rb_stall_lead, over);
                v += (u64)(lead + over);
            } else {
                rb_stall_max(&rb_stall_lead, lead);
                v += (u64)lead;
            }
        }
    }
    return v;
}
/* The GPU's timer (gpu.c's semaphore timestamps), in rt_now_ns's nanoseconds, which the nv
 * service's GetGpuTime also gives: in a fight it follows rb_vtick from where it stood. (Moving it
 * to the system tick's origin instead hung the game at a black screen.) gpu.c's rb_gpu_ns asks
 * here: 1 with the fixed clock's time in a fight, else 0 with the offset to add to rt_now_ns
 * (0 unless a rollback fight has ended). (rt_now_ns is host.c's: the kernel's tests have none.) */
int kernel_rb_gpu_clock(u64 *fixed_ns, i64 *off) {
    if (rb_clock_fixed) { *fixed_ns = rb_gpu_base + (rb_vtick - rb_vtick_base) * 625 / 12; return 1; }
    *off = rb_gpu_off;
    return 0;
}
/* At the safe point, on the main thread, with every other thread at a wait; gpu_now is rt_now_ns(). */
/* (SSBU_RB_HIGH_FPS, hle_rb_core.c) the logic frame at this safe point, -1 otherwise: the fight clock then steps a whole
 * frame's 320000 ticks when the logic frame moves on, not 320000 / frame_rate's passes a pass, so the game's logic reads
 * the same clock at 120 or 240 as at 60 (a pass's share would leave it mid-frame, where the logic pass falls differently) */
volatile LONG64 rb_clock_logic = -1;
static LONG64 rb_clock_logic_last = -1;
void rb_clock_frame(int fight, u64 gpu_now) {
    LONG64 lead = InterlockedExchange64(&rb_stall_lead, 0);   /* (SSBU_RB_CLOCK_STALL: what a stall handed out, kept from now on) */
    if (lead > 0) {
        rb_stall_add += (u64)lead; rb_stalls++; rb_stall_ticks_all += lead;
        if (rb_stalls <= 5 || !(rb_stalls & (rb_stalls - 1)))
            fprintf(stderr, "[rb] fixed clock: the main thread stood in a kernel wait mid-frame past %d ms (%d while a movie plays); the clock ran "
                            "%.0f ms more for the other threads (SSBU_RB_CLOCK_STALL; %lld stalls, %.1f s in all)%s\n", clock_stall_ms, clock_stall_movie_ms, lead * 625.0 / 12 / 1e6, rb_stalls,
                    rb_stall_ticks_all * 625.0 / 12 / 1e9,
                    clock_stall_sync ? " - SSBU_RB_CLOCK_STALL_SYNC: still waiting past the frame's share and the bound, kept so it never freezes: the games of a pair can go apart" : "");
    }
    LONG64 inf = InterlockedExchange64(&rb_stall_inframe, 0);   /* (SSBU_RB_CLOCK_STALL_SYNC: handed out in the frame, not kept) */
    if (inf > 0) {
        rb_stalls_inframe++; rb_stall_inframe_all += inf;
        if (rb_stalls_inframe <= 3 || !(rb_stalls_inframe & (rb_stalls_inframe - 1)))
            fprintf(stderr, "[rb] fixed clock: the main thread stood in a kernel wait mid-frame past %d ms (%d while a movie plays); the other threads' "
                            "clock ran %.1f ms on in it, not kept: the next frame's clock is as always (SSBU_RB_CLOCK_STALL_SYNC; %lld such frames, %.1f s in all)\n",
                    clock_stall_ms, clock_stall_movie_ms, inf * 625.0 / 12 / 1e6, rb_stalls_inframe, rb_stall_inframe_all * 625.0 / 12 / 1e9);
    }
    rb_sp_ns = now_ns(); rb_sp_tid = GetCurrentThreadId();
    if (clock_stall_now() && clock_movie_real) {   /* (SSBU_RB_CLOCK_MOVIE_REAL: a movie plays in a fight with the fixed clock) */
        u64 h = host1x_last_ns;
        u64 w = rb_movie_wanted_ns;
        if (w > h) h = w;
        int on = fight && rb_clock_fixed && h && h + 2000000000ull > rb_sp_ns;
        if (on && !rb_movie_on) movie_begin();
        else if (!on && rb_movie_on) {
            rb_movie_on = 0;
            fprintf(stderr, "[rb] fixed clock: the movie is over: the other threads back on the fixed clock, %.0f ms ahead of it until it gets there\n",
                    (double)((i64)rb_movie_hi - (i64)(rb_vtick + rb_stall_add)) * 625.0 / 12 / 1e6);
        }
        if (!fight || !rb_clock_fixed) rb_movie_hi = 0;   /* (out of the fight: as before) */
    }
    if (fight && !rb_clock_fixed) {
        rb_vtick = real_ticks() + (u64)rb_clock_off;
        rb_gpu_base = gpu_now + (u64)rb_gpu_off; rb_vtick_base = rb_vtick;
        rb_stall_add = 0;
        rb_clock_fixed = 1;
        rb_clock_logic_last = rb_clock_logic;
    } else if (fight && rb_clock_logic >= 0) {   /* (a load set the clock back with its state: a logic frame back is not stepped) */
        LONG64 k = rb_clock_logic;
        if (rb_clock_logic_last >= 0 && k > rb_clock_logic_last) rb_vtick += 320000 * (u64)(k - rb_clock_logic_last);
        rb_clock_logic_last = k;
    } else if (fight) rb_vtick += 19200000 / (rt_refresh_hz > 60 ? (u64)rt_refresh_hz : 60);   /* (a pass of the main loop: frame_rate's) */
    else if (rb_clock_fixed) {
        rb_clock_fixed = 0;
        rb_vtick += rb_stall_add; rb_stall_add = 0;   /* (the real clock goes on from where the stalls left it) */
        rb_clock_off = (i64)(rb_vtick + 320000 - real_ticks());
        rb_gpu_off = (i64)(rb_gpu_base + (rb_vtick + 320000 - rb_vtick_base) * 625 / 12 - gpu_now);
        if (rb_gpu_off < 0) rb_gpu_off = 0;   /* (back to GetGpuTime's real time, which is ahead: a step forward) */
    }
    rb_clock_gen++;
}

/* (SSBU_RB_MOVIE_FRAMES, hle_rb_movie.c) A fight's movie is being prepared (the fighter manager's prepare_movie): the
 * other threads go on real time at once (SSBU_RB_CLOCK_MOVIE_REAL), before the video engines have their first job, and
 * stay so as if one had come now. Only with the fixed clock in a fight and MOVIE_REAL on; 0 when nothing was done. */
int kernel_rb_movie_now(void) {
    if (!rb_clock_fixed || !clock_stall_now() || !clock_movie_real) return 0;
    rb_movie_wanted_ns = now_ns();
    static volatile LONG begin_lock;
    if (!rb_movie_on && !InterlockedExchange(&begin_lock, 1)) {
        if (!rb_movie_on && rb_clock_fixed) movie_begin();
        InterlockedExchange(&begin_lock, 0);
    }
    return 1;
}
