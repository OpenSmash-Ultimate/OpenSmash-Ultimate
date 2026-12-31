/* The Windows API of runtime/linux/include/windows.h, on Linux.
 *
 * Threads are POSIX threads; condition variables are futex sequence numbers; handles are small
 * objects (thread, event, file, directory search); fibers switch stacks with a few lines of
 * assembly; memory is reserved with mmap and committed with mprotect.
 *
 * The write watch (GetWriteWatch / ResetWriteWatch) is what the renderer uses to learn which
 * guest pages the CPU wrote. Linux 6.7 and later do exactly that with userfaultfd's
 * asynchronous write protection and the PAGEMAP_SCAN ioctl: the kernel notes the first write
 * to each protected page itself, with no signal, and a scan reports (and re-protects) the
 * written ones. Older kernels get a fallback that protects pages with mprotect and takes the
 * first write as a SIGSEGV (rt_ww_fault, from the fault handler); system calls cannot write
 * such pages, so I/O into guest memory goes through rt_ww_prepare_write first.
 *
 * macOS builds this file too. There the memory functions and the write watch (16 KiB pages,
 * protection only) are runtime/macos/memory.c's and the fibers runtime/macos/fiber.c's; what
 * stays here differs in small ways (__APPLE__): condition variables wait on an address
 * (runtime/macos/platform.c), thread ids are Mach thread ports, priorities are QoS classes,
 * and the clock is mach_absolute_time. */
#define _GNU_SOURCE 1
#include <ctype.h>
#include <dirent.h>
#include <execinfo.h>
#include <fcntl.h>
#ifndef __APPLE__
#include <linux/futex.h>
#include <linux/userfaultfd.h>
#endif
#include <signal.h>
#include <stdarg.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/random.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sched.h>
#include <unistd.h>
#ifdef __APPLE__
#include <mach/mach_time.h>
#include <mach-o/ldsyms.h>
#include <pthread/qos.h>
#include <sys/sysctl.h>
#endif

#include <windows.h>

typedef uint8_t u8;
typedef uint16_t u16;
typedef uint32_t u32;
typedef uint64_t u64;

/* ---- errors ----------------------------------------------------------------------------- */
static __thread DWORD last_error;
DWORD GetLastError(void) { return last_error; }
void SetLastError(DWORD error) { last_error = error; }

DWORD rt_win32_error(int err) {
    switch (err) {
    case 0: return ERROR_SUCCESS;
    case ENOENT: return ERROR_FILE_NOT_FOUND;
    case ENOTDIR: return ERROR_PATH_NOT_FOUND;
    case EACCES: case EPERM: case EROFS: return ERROR_ACCESS_DENIED;
    case EBADF: return ERROR_INVALID_HANDLE;
    case ENOMEM: return ERROR_NOT_ENOUGH_MEMORY;
    case EEXIST: return ERROR_ALREADY_EXISTS;
    case ENOTEMPTY: return ERROR_DIR_NOT_EMPTY;
    case ENOSPC: return ERROR_DISK_FULL;
    default: return ERROR_INVALID_PARAMETER;
    }
}
static BOOL fail_errno(void) { last_error = rt_win32_error(errno); return FALSE; }

/* ---- locks and condition variables ------------------------------------------------------- */
#ifndef __APPLE__
_Static_assert(offsetof(CRITICAL_SECTION, OwningThread) == offsetof(pthread_mutex_t, __data.__owner) && sizeof(CRITICAL_SECTION) == sizeof(pthread_mutex_t),
               "CRITICAL_SECTION's OwningThread is glibc's mutex owner");
#endif

void InitializeCriticalSection(CRITICAL_SECTION *cs) {
    pthread_mutexattr_t a;
    pthread_mutexattr_init(&a);
    pthread_mutexattr_settype(&a, PTHREAD_MUTEX_RECURSIVE);
    pthread_mutex_init(&cs->m, &a);
    pthread_mutexattr_destroy(&a);
#ifdef __APPLE__
    cs->OwningThread = 0;
    cs->depth = 0;
#endif
}

#ifdef __APPLE__
/* (runtime/macos/platform.c: os_sync_wait_on_address, or __ulock_wait2 before macOS 14.4) */
int rt_futex_wait(volatile int *addr, int value, DWORD ms);
void rt_futex_wake(volatile int *addr, int all);

void WakeConditionVariable(CONDITION_VARIABLE *cv) {
    __atomic_add_fetch(&cv->seq, 1, __ATOMIC_SEQ_CST);
    rt_futex_wake(&cv->seq, 0);
}

void WakeAllConditionVariable(CONDITION_VARIABLE *cv) {
    __atomic_add_fetch(&cv->seq, 1, __ATOMIC_SEQ_CST);
    rt_futex_wake(&cv->seq, 1);
}

/* Wait for the sequence number to move on from `seq`: 1 woken (or spuriously), 0 timed out. */
static int cv_wait(CONDITION_VARIABLE *cv, int seq, DWORD ms) { return rt_futex_wait(&cv->seq, seq, ms); }

/* (through Leave and Enter, which keep OwningThread and the recursion depth right: another
 * thread holds it while this one waits) */
BOOL SleepConditionVariableCS(CONDITION_VARIABLE *cv, CRITICAL_SECTION *cs, DWORD ms) {
    int seq = __atomic_load_n(&cv->seq, __ATOMIC_SEQ_CST);
    LeaveCriticalSection(cs);
    int woken = cv_wait(cv, seq, ms);
    EnterCriticalSection(cs);
    if (!woken) { last_error = WAIT_TIMEOUT; return FALSE; }
    return TRUE;
}
#else
static long futex(volatile int *addr, int op, int val, const struct timespec *timeout) {
    return syscall(SYS_futex, addr, op, val, timeout, NULL, 0);
}

void WakeConditionVariable(CONDITION_VARIABLE *cv) {
    __atomic_add_fetch(&cv->seq, 1, __ATOMIC_SEQ_CST);
    futex(&cv->seq, FUTEX_WAKE_PRIVATE, 1, NULL);
}

void WakeAllConditionVariable(CONDITION_VARIABLE *cv) {
    __atomic_add_fetch(&cv->seq, 1, __ATOMIC_SEQ_CST);
    futex(&cv->seq, FUTEX_WAKE_PRIVATE, 0x7FFFFFFF, NULL);
}

/* Wait for the sequence number to move on from `seq`: 1 woken (or spuriously), 0 timed out. */
static int cv_wait(CONDITION_VARIABLE *cv, int seq, DWORD ms) {
    struct timespec ts, *t = NULL;
    if (ms != INFINITE) { ts.tv_sec = ms / 1000; ts.tv_nsec = (long)(ms % 1000) * 1000000L; t = &ts; }
    if (futex(&cv->seq, FUTEX_WAIT_PRIVATE, seq, t) == -1 && errno == ETIMEDOUT) return 0;
    return 1;
}

BOOL SleepConditionVariableCS(CONDITION_VARIABLE *cv, CRITICAL_SECTION *cs, DWORD ms) {
    int seq = __atomic_load_n(&cv->seq, __ATOMIC_SEQ_CST);
    pthread_mutex_unlock(&cs->m);
    int woken = cv_wait(cv, seq, ms);
    pthread_mutex_lock(&cs->m);
    if (!woken) { last_error = WAIT_TIMEOUT; return FALSE; }
    return TRUE;
}
#endif

BOOL SleepConditionVariableSRW(CONDITION_VARIABLE *cv, SRWLOCK *l, DWORD ms, ULONG flags) {
    int seq = __atomic_load_n(&cv->seq, __ATOMIC_SEQ_CST);
    pthread_rwlock_unlock(&l->l);
    int woken = cv_wait(cv, seq, ms);
    if (flags & CONDITION_VARIABLE_LOCKMODE_SHARED) pthread_rwlock_rdlock(&l->l); else pthread_rwlock_wrlock(&l->l);
    if (!woken) { last_error = WAIT_TIMEOUT; return FALSE; }
    return TRUE;
}

BOOL InitOnceExecuteOnce(PINIT_ONCE once, PINIT_ONCE_FN fn, PVOID param, LPVOID *context) {
    if (__atomic_load_n(&once->done, __ATOMIC_ACQUIRE)) return TRUE;
    pthread_mutex_lock(&once->m);
    BOOL ok = TRUE;
    if (!once->done) {
        ok = fn(once, param, context);
        if (ok) __atomic_store_n(&once->done, 1, __ATOMIC_RELEASE);
    }
    pthread_mutex_unlock(&once->m);
    return ok;
}

BOOL InitOnceBeginInitialize(LPINIT_ONCE once, DWORD flags, PBOOL pending, LPVOID *context) {
    (void)flags; (void)context;
    if (__atomic_load_n(&once->done, __ATOMIC_ACQUIRE)) { *pending = FALSE; return TRUE; }
    pthread_mutex_lock(&once->m);
    if (once->done) { pthread_mutex_unlock(&once->m); *pending = FALSE; return TRUE; }
    *pending = TRUE;   /* (the lock stays held until InitOnceComplete) */
    return TRUE;
}

BOOL InitOnceComplete(LPINIT_ONCE once, DWORD flags, LPVOID context) {
    (void)flags; (void)context;
    __atomic_store_n(&once->done, 1, __ATOMIC_RELEASE);
    pthread_mutex_unlock(&once->m);
    return TRUE;
}

/* ---- handles ------------------------------------------------------------------------------ */
enum { H_THREAD = 1, H_EVENT, H_FILE, H_FIND, H_TIMER };
#define H_MAGIC 0x52544831u

typedef struct Obj {
    u32 magic;
    int type;
    volatile int refs;
    pthread_mutex_t m;
    pthread_cond_t cv;
    int signaled, manual;          /* events; threads: signaled once finished */
    int multi;                     /* waits on several objects that look at this one (Linux) */
    pthread_t thread;
    volatile RtTid tid;
    LPTHREAD_START_ROUTINE fn;
    void *param;
    int fd;                        /* files */
    DIR *dir;                      /* searches: the names found, in order, and the next one */
    char **names;
    int nnames, next;
    u64 due_ns;                    /* timers: when (CLOCK_MONOTONIC), while armed */
    int armed;
    char dir_path[1024], pattern[256];
} Obj;

#define PSEUDO_PROCESS ((HANDLE)(intptr_t)-1)
#define PSEUDO_THREAD ((HANDLE)(intptr_t)-2)

static Obj *new_obj(int type) {
    Obj *o = calloc(1, sizeof *o);
    if (!o) return NULL;
    o->magic = H_MAGIC;
    o->type = type;
    o->refs = 1;
    o->fd = -1;
    pthread_mutex_init(&o->m, NULL);
    pthread_condattr_t a;
    pthread_condattr_init(&a);
#ifndef __APPLE__   /* (macOS: no choice of clock - its waits are relative, see WaitForSingleObject) */
    pthread_condattr_setclock(&a, CLOCK_MONOTONIC);
#endif
    pthread_cond_init(&o->cv, &a);
    pthread_condattr_destroy(&a);
    return o;
}

static Obj *obj_of(HANDLE h, int type) {
    Obj *o = (Obj *)h;
    if (!h || h == INVALID_HANDLE_VALUE || h == PSEUDO_THREAD || o->magic != H_MAGIC || (type && o->type != type)) return NULL;
    return o;
}

static void obj_release(Obj *o) {
    if (__atomic_sub_fetch(&o->refs, 1, __ATOMIC_ACQ_REL)) return;
    if (o->fd >= 0) close(o->fd);
    if (o->dir) closedir(o->dir);
    for (int i = 0; i < o->nnames; i++) free(o->names[i]);
    free(o->names);
    pthread_mutex_destroy(&o->m);
    pthread_cond_destroy(&o->cv);
    o->magic = 0;
    free(o);
}

#ifdef __linux__
/* The waits on several objects sleep on one number, which every change of an object waited on so moves: they looked every
 * millisecond before, and a rollback's load waited 1.1 ms for the guest's threads to come (Windows: 0.1). */
static volatile int multi_seq;
static void multi_wake(int waited) {   /* (waited: o->multi, read with the change under o's lock) */
    if (!waited) return;
    __atomic_add_fetch(&multi_seq, 1, __ATOMIC_SEQ_CST);
    futex(&multi_seq, FUTEX_WAKE_PRIVATE, 0x7FFFFFFF, NULL);
}
#endif
static void obj_signal(Obj *o) {
    pthread_mutex_lock(&o->m);
    o->signaled = 1;
    pthread_cond_broadcast(&o->cv);
#ifdef __linux__
    int waited = o->multi;
#endif
    pthread_mutex_unlock(&o->m);
#ifdef __linux__
    multi_wake(waited);
#endif
}

BOOL CloseHandle(HANDLE h) {
    Obj *o = obj_of(h, 0);
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    obj_release(o);
    return TRUE;
}

#ifdef __APPLE__
/* (runtime/macos/platform.c: mach_absolute_time in nanoseconds, and a timer the system does
 * not put off) */
u64 rt_uptime_ns(void);
u64 rt_uptime_hz(void);
void rt_sleep_until_ns(u64 t);
static u64 monotonic_ns(void) { return rt_uptime_ns(); }
static void sleep_until_ns(u64 t) { rt_sleep_until_ns(t); }
#else
static u64 monotonic_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (u64)ts.tv_sec * 1000000000ull + (u64)ts.tv_nsec;
}

static void sleep_until_ns(u64 t) {
    struct timespec ts = {(time_t)(t / 1000000000ull), (long)(t % 1000000000ull)};
    while (clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, &ts, NULL) == EINTR) {}
}
#endif

/* A timer: sleeps until it is due (then disarms it) or ms have passed. */
static DWORD wait_timer(Obj *o, DWORD ms) {
    pthread_mutex_lock(&o->m);
    u64 due = o->due_ns;
    int armed = o->armed;
    pthread_mutex_unlock(&o->m);
    u64 now = monotonic_ns(), limit = ms == INFINITE ? ~0ull : now + (u64)ms * 1000000ull;
    if (!armed) {
        if (ms == INFINITE) { last_error = ERROR_INVALID_PARAMETER; return WAIT_FAILED; }   /* (it would never be due) */
        sleep_until_ns(limit);
        return WAIT_TIMEOUT;
    }
    sleep_until_ns(due < limit ? due : limit);
    if (due > limit) return WAIT_TIMEOUT;
    pthread_mutex_lock(&o->m);
    if (o->due_ns == due) o->armed = 0;
    pthread_mutex_unlock(&o->m);
    return WAIT_OBJECT_0;
}

DWORD WaitForSingleObject(HANDLE h, DWORD ms) {
    Obj *o = obj_of(h, 0);
    if (o && o->type == H_TIMER) return wait_timer(o, ms);
    if (!o || (o->type != H_THREAD && o->type != H_EVENT)) { last_error = ERROR_INVALID_HANDLE; return WAIT_FAILED; }
#ifdef __APPLE__   /* (the time left, each time round: a relative wait) */
    u64 until = ms == INFINITE ? 0 : monotonic_ns() + (u64)ms * 1000000ull;
    pthread_mutex_lock(&o->m);
    while (!o->signaled) {
        if (ms == 0) break;
        if (ms == INFINITE) { pthread_cond_wait(&o->cv, &o->m); continue; }
        u64 now = monotonic_ns(), ns = until - now;
        if (now >= until) break;
        if (ns > 1000000) ns /= 2;   /* (a timed wait may run late by a share of its length: half the rest at a time) */
        struct timespec left = {(time_t)(ns / 1000000000ull), (long)(ns % 1000000000ull)};
        pthread_cond_timedwait_relative_np(&o->cv, &o->m, &left);
    }
#else
    struct timespec until;
    if (ms != INFINITE) {
        clock_gettime(CLOCK_MONOTONIC, &until);
        until.tv_sec += ms / 1000;
        until.tv_nsec += (long)(ms % 1000) * 1000000L;
        if (until.tv_nsec >= 1000000000L) { until.tv_sec++; until.tv_nsec -= 1000000000L; }
    }
    pthread_mutex_lock(&o->m);
    while (!o->signaled) {
        if (ms == 0) break;
        if (ms == INFINITE) pthread_cond_wait(&o->cv, &o->m);
        else if (pthread_cond_timedwait(&o->cv, &o->m, &until) == ETIMEDOUT) break;
    }
#endif
    int got = o->signaled;
    if (got && o->type == H_EVENT && !o->manual) o->signaled = 0;
    pthread_mutex_unlock(&o->m);
    return got ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
}

/* The handles at once, as the kernel's waits and gpu_vk_landing.c's start wait do: poll the
 * objects (none of them blocks on a signal), return the first ready one's index - or n-1 when all
 * are ready and `all` says so - or WAIT_TIMEOUT when the deadline passes. Threads are signaled
 * once finished and are not reset (join semantics); events auto-reset on consume (manual ones
 * stay signaled); timers are ready when due and one-shot. Windows' MAXIMUM_WAIT_OBJECTS is 64. */
#ifdef __linux__
static void multi_leave(Obj **objs, DWORD n) {
    for (DWORD i = 0; i < n; i++) { pthread_mutex_lock(&objs[i]->m); objs[i]->multi--; pthread_mutex_unlock(&objs[i]->m); }
}
#endif
DWORD WaitForMultipleObjects(DWORD n, const HANDLE *hs, BOOL all, DWORD ms) {
    enum { MAX_OBJECTS = 64 };
    if (!n || n > MAX_OBJECTS) { last_error = ERROR_INVALID_PARAMETER; return WAIT_FAILED; }
    Obj *objs[MAX_OBJECTS];
    u64 until = ms == INFINITE ? ~0ull : monotonic_ns() + (u64)ms * 1000000ull;
    for (DWORD i = 0; i < n; i++) {
        Obj *o = obj_of(hs[i], 0);
        if (!o) { last_error = ERROR_INVALID_HANDLE; return WAIT_FAILED; }
        objs[i] = o;
    }
#ifdef __linux__
    int registered = 0;
#endif
    for (;;) {
        int first = -1, all_ready = 1;
        u64 now = monotonic_ns();
#ifdef __linux__
        int seq = __atomic_load_n(&multi_seq, __ATOMIC_SEQ_CST);   /* (before the look: a change after it ends the sleep below) */
        u64 wake = until;
#endif
        for (DWORD i = 0; i < n; i++) {
            Obj *o = objs[i];
            int got = 0;
            pthread_mutex_lock(&o->m);
            if (o->type == H_THREAD || o->type == H_EVENT) got = o->signaled;
            else if (o->type == H_TIMER) got = o->armed && o->due_ns <= now;
#ifdef __linux__
            if (!registered) o->multi++;
            if (o->type == H_TIMER && o->armed && o->due_ns > now && o->due_ns < wake) wake = o->due_ns;
#endif
            pthread_mutex_unlock(&o->m);
            if (got) { if (first < 0) first = (int)i; } else all_ready = 0;
        }
#ifdef __linux__
        registered = 1;
#endif
        if (all_ready || (!all && first >= 0)) {
            DWORD pick = all ? n - 1 : (DWORD)first;   /* wait-all answers at n-1, as Windows */
            for (DWORD i = 0; i < n; i++) {
                if (!all && i != pick) continue;   /* one wait, one object consumed */
                Obj *o = objs[i];
                pthread_mutex_lock(&o->m);
                if (o->type == H_EVENT && !o->manual) o->signaled = 0;
                else if (o->type == H_TIMER) o->armed = 0;
                pthread_mutex_unlock(&o->m);
            }
#ifdef __linux__
            multi_leave(objs, n);
#endif
            return WAIT_OBJECT_0 + pick;
        }
#ifdef __linux__
        now = monotonic_ns();
        if (ms != INFINITE && now >= until) { multi_leave(objs, n); return WAIT_TIMEOUT; }
        if (wake == ~0ull) futex(&multi_seq, FUTEX_WAIT_PRIVATE, seq, NULL);
        else if (wake > now) {
            struct timespec left = {(time_t)((wake - now) / 1000000000ull), (long)((wake - now) % 1000000000ull)};
            futex(&multi_seq, FUTEX_WAIT_PRIVATE, seq, &left);
        }
#else
        if (ms != INFINITE && monotonic_ns() >= until) return WAIT_TIMEOUT;
        Sleep(1);
#endif
    }
}

HANDLE CreateEventA(void *security, BOOL manual_reset, BOOL initial, const char *name) {
    (void)security; (void)name;
    Obj *o = new_obj(H_EVENT);
    o->manual = manual_reset;
    o->signaled = initial;
    return o;
}
HANDLE CreateEventW(void *security, BOOL manual_reset, BOOL initial, const WCHAR *name) {
    (void)name;
    return CreateEventA(security, manual_reset, initial, NULL);
}
BOOL SetEvent(HANDLE h) {
    Obj *o = obj_of(h, H_EVENT);
    if (!o) return FALSE;
    obj_signal(o);
    return TRUE;
}
HANDLE CreateWaitableTimerExW(void *security, LPCWSTR name, DWORD flags, DWORD access) {
    (void)security; (void)name; (void)flags; (void)access;
    return new_obj(H_TIMER);
}

/* due < 0: relative, in 100 ns units; else an absolute FILETIME (UTC). No period or callback. */
BOOL SetWaitableTimer(HANDLE timer, const LARGE_INTEGER *due, LONG period, PTIMERAPCROUTINE fn, LPVOID arg, BOOL resume) {
    (void)resume; (void)arg;
    Obj *o = obj_of(timer, H_TIMER);
    if (!o || period || fn) { last_error = ERROR_INVALID_PARAMETER; return FALSE; }
    u64 now = monotonic_ns(), at;
    if (due->QuadPart < 0) at = now + (u64)(-due->QuadPart) * 100;
    else {
        struct timespec rt;
        clock_gettime(CLOCK_REALTIME, &rt);
        long long unix_ns = (due->QuadPart - 116444736000000000LL) * 100, real = (long long)rt.tv_sec * 1000000000LL + rt.tv_nsec;
        at = unix_ns > real ? now + (u64)(unix_ns - real) : now;
    }
    pthread_mutex_lock(&o->m);
    o->due_ns = at;
    o->armed = 1;
#ifdef __linux__
    int waited = o->multi;
#endif
    pthread_mutex_unlock(&o->m);
#ifdef __linux__
    multi_wake(waited);
#endif
    return TRUE;
}

BOOL ResetEvent(HANDLE h) {
    Obj *o = obj_of(h, H_EVENT);
    if (!o) return FALSE;
    pthread_mutex_lock(&o->m);
    o->signaled = 0;
    pthread_mutex_unlock(&o->m);
    return TRUE;
}

/* ---- threads ------------------------------------------------------------------------------ */
/* Full thread descriptions by thread id: the profiler's and backtraces' names. */
#define DESCS 1024
static struct { volatile RtTid tid; char text[112]; } descs[DESCS];
static pthread_mutex_t descs_lock = PTHREAD_MUTEX_INITIALIZER;

#ifdef __APPLE__
static RtTid self_tid(void) { return pthread_mach_thread_np(pthread_self()); }   /* (no system call, no thread-local) */
#else
static RtTid self_tid(void) { return gettid(); }
#endif

const char *rt_thread_description(RtTid tid) {
    for (u32 i = 0; i < DESCS; i++) if (descs[i].tid == tid) return descs[i].text;
    return "";
}

static void set_description(RtTid tid, const char *text) {
    pthread_mutex_lock(&descs_lock);
    int slot = -1;
    for (u32 i = 0; i < DESCS && slot < 0; i++) if (descs[i].tid == tid) slot = (int)i;
    for (u32 i = 0; i < DESCS && slot < 0; i++) if (!descs[i].tid) slot = (int)i;
    if (slot >= 0) {
        snprintf(descs[slot].text, sizeof descs[slot].text, "%s", text);
        descs[slot].tid = tid;
    }
    pthread_mutex_unlock(&descs_lock);
}

static void forget_description(RtTid tid) {
    pthread_mutex_lock(&descs_lock);
    for (u32 i = 0; i < DESCS; i++) if (descs[i].tid == tid) descs[i].tid = 0;
    pthread_mutex_unlock(&descs_lock);
}

DWORD GetCurrentThreadId(void) { return (DWORD)self_tid(); }
DWORD GetCurrentProcessId(void) { return (DWORD)getpid(); }
HANDLE GetCurrentThread(void) { return PSEUDO_THREAD; }
HANDLE GetCurrentProcess(void) { return PSEUDO_PROCESS; }

/* A signal stack for every thread we start, so that a fault report (stack overflows included)
 * has room to run. */
void rt_thread_signal_stack(void) {
    stack_t ss = {0};
    ss.ss_size = 256 << 10;
    ss.ss_sp = mmap(NULL, ss.ss_size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (ss.ss_sp != MAP_FAILED) sigaltstack(&ss, NULL);
}

/* Where this thread's part of its stack starts: thread_start's frame, for NtCurrentTeb (below). What lies above it
 * is the system's (glibc: the thread's own structure and thread-local variables), never the rollback's to put back. */
static __thread void *entry_frame;

static void *thread_start(void *arg) {
    Obj *o = arg;
    entry_frame = __builtin_frame_address(0);
    o->tid = self_tid();
    rt_thread_signal_stack();
    DWORD code = o->fn(o->param);
    (void)code;
    forget_description(o->tid);
    obj_signal(o);
    obj_release(o);   /* (the thread's own reference) */
    return NULL;
}

HANDLE CreateThread(void *security, SIZE_T stack, LPTHREAD_START_ROUTINE fn, LPVOID param, DWORD flags, DWORD *id) {
    (void)security; (void)flags;
    Obj *o = new_obj(H_THREAD);
    o->fn = fn;
    o->param = param;
    o->refs = 2;   /* the caller's handle and the thread itself */
    pthread_attr_t a;
    pthread_attr_init(&a);
    pthread_attr_setdetachstate(&a, PTHREAD_CREATE_DETACHED);
    if (!stack) stack = 8u << 20;
    stack = (stack + 0xFFFF) & ~(SIZE_T)0xFFFF;
    pthread_attr_setstacksize(&a, stack);
#ifdef __APPLE__
    /* The game's threads (the guest's, the renderer, audio, input) keep pace with frames: on
     * Apple silicon a thread's class decides between the performance and efficiency cores.
     * Those that may wait lower themselves (SetThreadPriority). */
    pthread_attr_set_qos_class_np(&a, QOS_CLASS_USER_INTERACTIVE, 0);
#endif
    int err = pthread_create(&o->thread, &a, thread_start, o);
    pthread_attr_destroy(&a);
    if (err) { o->refs = 1; obj_release(o); last_error = rt_win32_error(err); return NULL; }
    if (id) { while (!o->tid) sched_yield(); *id = (DWORD)o->tid; }
    return o;
}

void ExitThread(DWORD code) {
    (void)code;
    pthread_exit(NULL);
}

DWORD GetThreadId(HANDLE thread) {
    if (thread == PSEUDO_THREAD) return GetCurrentThreadId();
    Obj *o = obj_of(thread, H_THREAD);
    return o ? (DWORD)o->tid : 0;
}

RtTid rt_thread_tid(HANDLE thread) { return (RtTid)GetThreadId(thread); }
pthread_t rt_thread_pthread(HANDLE thread) {
    if (thread == PSEUDO_THREAD) return pthread_self();
    Obj *o = obj_of(thread, H_THREAD);
    return o ? o->thread : 0;
}

BOOL DuplicateHandle(HANDLE src_process, HANDLE src, HANDLE dst_process, HANDLE *dst, DWORD access, BOOL inherit, DWORD options) {
    (void)src_process; (void)dst_process; (void)access; (void)inherit; (void)options;
    if (src == PSEUDO_THREAD) {   /* a real handle for the calling thread */
        Obj *o = new_obj(H_THREAD);
        o->thread = pthread_self();
        o->tid = self_tid();
        *dst = o;
        return TRUE;
    }
    Obj *o = obj_of(src, 0);
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    __atomic_add_fetch(&o->refs, 1, __ATOMIC_ACQ_REL);
    *dst = o;
    return TRUE;
}

#ifdef __APPLE__
/* (macOS names, and sets the class of, only the calling thread - every caller's own) */
static int is_self(HANDLE thread) {
    pthread_t t = rt_thread_pthread(thread);
    return t && pthread_equal(t, pthread_self());
}

HRESULT SetThreadDescription(HANDLE thread, PCWSTR description) {
    char text[112];
    size_t n = 0;
    for (; description[n] && n + 1 < sizeof text; n++) text[n] = description[n] < 128 ? (char)description[n] : '?';
    text[n] = 0;
    RtTid tid = rt_thread_tid(thread);
    if (!tid) return E_INVALIDARG;
    set_description(tid, text);
    if (is_self(thread)) {
        char name[64];
        snprintf(name, sizeof name, "%s", text);
        pthread_setname_np(name);
    }
    return S_OK;
}

BOOL SetThreadPriority(HANDLE thread, int priority) {
    if (!is_self(thread)) { last_error = ERROR_INVALID_PARAMETER; return FALSE; }
    qos_class_t qos = priority <= THREAD_PRIORITY_LOWEST ? QOS_CLASS_UTILITY
                      : priority == THREAD_PRIORITY_BELOW_NORMAL ? QOS_CLASS_USER_INITIATED : QOS_CLASS_USER_INTERACTIVE;
    return pthread_set_qos_class_self_np(qos, 0) == 0;   /* (never setpriority: its "process" would be a thread's port) */
}
#else
HRESULT SetThreadDescription(HANDLE thread, PCWSTR description) {
    char text[112];
    size_t n = 0;
    for (; description[n] && n + 1 < sizeof text; n++) text[n] = description[n] < 128 ? (char)description[n] : '?';
    text[n] = 0;
    RtTid tid = thread == PSEUDO_THREAD ? self_tid() : rt_thread_tid(thread);
    if (!tid) return E_INVALIDARG;
    set_description(tid, text);
    char shortname[16];
    snprintf(shortname, sizeof shortname, "%s", text);
    pthread_setname_np(thread == PSEUDO_THREAD ? pthread_self() : rt_thread_pthread(thread), shortname);
    return S_OK;
}

BOOL SetThreadPriority(HANDLE thread, int priority) {
    RtTid tid = thread == PSEUDO_THREAD ? self_tid() : rt_thread_tid(thread);
    if (!tid) return FALSE;
    int nice = priority <= THREAD_PRIORITY_LOWEST ? 5 : priority == THREAD_PRIORITY_BELOW_NORMAL ? 2 : 0;
    setpriority(PRIO_PROCESS, (id_t)tid, nice);   /* (raising priority needs privileges: left as it is) */
    return TRUE;
}
#endif

BOOL SetThreadStackGuarantee(PULONG size) { (void)size; return TRUE; }
BOOL SwitchToThread(void) { sched_yield(); return TRUE; }

void Sleep(DWORD ms) {
    if (!ms) { sched_yield(); return; }
#ifdef __APPLE__   /* (on a critical timer, as waitable timers: runtime/macos/platform.c) */
    sleep_until_ns(monotonic_ns() + (u64)ms * 1000000ull);
#else
    struct timespec t = {ms / 1000, (long)(ms % 1000) * 1000000L};
    while (nanosleep(&t, &t) == -1 && errno == EINTR) {}
#endif
}

/* ---- fibers ------------------------------------------------------------------------------- */
#ifndef __APPLE__   /* (macOS: runtime/macos/fiber.c and fiber_arm64.S) */
/* A host fiber. The first 0x500 bytes are the block the rollback (hle_fiber.c) saves and restores
 * whole, and the layout ssbu-recomp's rollback reads too: StackBase at +0x10 (where the stack
 * starts, its highest address), StackLimit at +0x18, DeallocationStack at +0x20 (its lowest),
 * and the CONTEXT at +0x30 - six general-purpose registers, the instruction pointer and the
 * floating-point control word in it, with the saved stack pointer at +0x30+0x98 = +0xC8. What the
 * block does not hold is private to this implementation: the start routine, GetFiberData's data
 * and the stack this fiber runs on. */
typedef struct Fiber {
    u8 blk[0x500];
    void *param;           /* GetFiberData */
    LPFIBER_START_ROUTINE fn;
    void *stack;
    size_t stack_size;
} Fiber;
_Static_assert(sizeof(Fiber) >= 0x500, "the fiber block must be the first 0x500 bytes");
static __thread Fiber *current_fiber;

void rt_fiber_switch(void **save_sp, void *load_sp);
void rt_fiber_trampoline(void);
/* Save the callee-saved registers and the floating-point control words on this stack, switch
 * stacks, restore the other context's and return into it. Each argument is the address of the
 * saved stack pointer in a fiber block (+0xC8), not the pointer itself. A new fiber's stack is
 * prepared to "return" into the trampoline, which calls rt_fiber_entry(fiber in r12) and marks
 * the end of the stack for unwinders. */
__asm__(
    ".text\n"
    ".globl rt_fiber_switch\n"
    ".type rt_fiber_switch,@function\n"
    "rt_fiber_switch:\n"
    "    pushq %rbp\n"
    "    pushq %rbx\n"
    "    pushq %r12\n"
    "    pushq %r13\n"
    "    pushq %r14\n"
    "    pushq %r15\n"
    "    subq $8, %rsp\n"
    "    stmxcsr (%rsp)\n"
    "    fnstcw 4(%rsp)\n"
    "    movq %rsp, (%rdi)\n"
    "    movq (%rsi), %rsp\n"
    "    ldmxcsr (%rsp)\n"
    "    fldcw 4(%rsp)\n"
    "    addq $8, %rsp\n"
    "    popq %r15\n"
    "    popq %r14\n"
    "    popq %r13\n"
    "    popq %r12\n"
    "    popq %rbx\n"
    "    popq %rbp\n"
    "    ret\n"
    ".size rt_fiber_switch, .-rt_fiber_switch\n"
    ".globl rt_fiber_trampoline\n"
    ".type rt_fiber_trampoline,@function\n"
    "rt_fiber_trampoline:\n"
    "    .cfi_startproc\n"
    "    .cfi_undefined rip\n"
    "    movq %r12, %rdi\n"
    "    call rt_fiber_entry\n"
    "    ud2\n"
    "    .cfi_endproc\n"
    ".size rt_fiber_trampoline, .-rt_fiber_trampoline\n");

__attribute__((used)) void rt_fiber_entry(Fiber *f) {
    f->fn(f->param);
    fprintf(stderr, "a fiber's start routine returned\n");
    abort();
}

LPVOID ConvertThreadToFiberEx(LPVOID param, DWORD flags) {
    (void)flags;   /* (the control words are saved and restored either way; see CreateFiberEx) */
    if (current_fiber) return current_fiber;
    Fiber *f = calloc(1, sizeof *f);
    if (!f) { last_error = ERROR_NOT_ENOUGH_MEMORY; return NULL; }
    f->param = param;
    /* The block: this thread's own stack, as the TEB says, and where it is now. The thread's
     * frames below the current stack pointer are its own (saved with the thread, not here). */
    NT_TIB *tib = (NT_TIB *)NtCurrentTeb();
    char probe = 0;
    void *now = &probe;   /* (a slot of this frame: near the stack pointer, never far above it) */
    u8 *blk = f->blk;
    *(u64 *)(blk + 0x10) = (u64)(uintptr_t)tib->StackBase;
    *(u64 *)(blk + 0x18) = (u64)(uintptr_t)tib->StackLimit;
    *(u64 *)(blk + 0x20) = (u64)(uintptr_t)tib->StackLimit;
    CONTEXT *ctx = (CONTEXT *)(blk + 0x30);
    ctx->ContextFlags = CONTEXT_FULL;
    ctx->Rsp = (u64)(uintptr_t)now;
    current_fiber = f;
    return f;
}
LPVOID ConvertThreadToFiber(LPVOID param) { return ConvertThreadToFiberEx(param, 0); }

LPVOID CreateFiberEx(SIZE_T commit, SIZE_T reserve, DWORD flags, LPFIBER_START_ROUTINE fn, LPVOID param) {
    (void)flags;   /* (the control words are saved and restored either way: FIBER_FLAG_FLOAT_SWITCH
                    is what hle_fiber.c passes, and it is the one that matters) */
    size_t size = reserve ? reserve : commit ? commit : (1u << 20);
    size = (size + 0xFFFF) & ~(size_t)0xFFFF;
    u8 *stack = mmap(NULL, size + 0x10000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | MAP_STACK, -1, 0);
    if (stack == MAP_FAILED) { last_error = ERROR_NOT_ENOUGH_MEMORY; return NULL; }
    mprotect(stack, 0x10000, PROT_NONE);   /* a guard below */
    Fiber *f = calloc(1, sizeof *f);
    if (!f) { munmap(stack, size + 0x10000); last_error = ERROR_NOT_ENOUGH_MEMORY; return NULL; }
    f->fn = fn;
    f->param = param;
    f->stack = stack;
    f->stack_size = size + 0x10000;
    u64 *sp = (u64 *)(((uintptr_t)(stack + size + 0x10000) - 128) & ~(uintptr_t)15);
    sp -= 8;   /* control words, r15, r14, r13, r12, rbx, rbp, return address: 16-aligned after the ret */
    u32 mxcsr = 0x1F80;
    u16 fpcw = 0x037F;
    __asm__ volatile("stmxcsr %0" : "=m"(mxcsr));
    __asm__ volatile("fnstcw %0" : "=m"(fpcw));
    sp[0] = mxcsr | (u64)fpcw << 32;
    sp[1] = 0; sp[2] = 0; sp[3] = 0;
    sp[4] = (u64)(uintptr_t)f;   /* r12 */
    sp[5] = 0; sp[6] = 0;
    sp[7] = (u64)(uintptr_t)rt_fiber_trampoline;
    /* The block the rollback saves and restores: where the stack is, and where the fiber's
     * registers are (its Rsp: the frame it will load on its first SwitchToFiber, which leaves
     * the control words at the top and "returns" into the trampoline). */
    u8 *blk = f->blk;
    *(u64 *)(blk + 0x10) = (u64)(uintptr_t)(stack + size + 0x10000);   /* StackBase: the top */
    *(u64 *)(blk + 0x18) = (u64)(uintptr_t)(stack + 0x10000);          /* StackLimit: above the guard */
    *(u64 *)(blk + 0x20) = (u64)(uintptr_t)stack;                      /* DeallocationStack: the bottom */
    CONTEXT *ctx = (CONTEXT *)(blk + 0x30);
    ctx->ContextFlags = CONTEXT_FULL;
    ctx->MxCsr = mxcsr;
    ctx->Rsp = (u64)(uintptr_t)sp;
    return f;
}
LPVOID CreateFiber(SIZE_T stack, LPFIBER_START_ROUTINE fn, LPVOID param) { return CreateFiberEx(stack, stack, 0, fn, param); }

void SwitchToFiber(LPVOID fiber) {
    Fiber *me = current_fiber, *next = fiber;
    if (!me || me == next) return;
    current_fiber = next;
    rt_fiber_switch((void **)&me->blk[0xC8], (void **)&next->blk[0xC8]);
    /* resumed: possibly on another thread (whose switch set current_fiber) */
}

void DeleteFiber(LPVOID fiber) {
    Fiber *f = fiber;
    if (!f || f == current_fiber) return;
    if (f->stack) munmap(f->stack, f->stack_size);
    free(f);
}
BOOL IsThreadAFiber(void) { return current_fiber != NULL; }
PVOID GetFiberData(void) { return current_fiber ? current_fiber->param : NULL; }
PVOID GetCurrentFiber(void) { return current_fiber; }
#endif

/* ---- time --------------------------------------------------------------------------------- */
#ifdef __APPLE__
/* The processor's counter itself (mach_absolute_time, 24 MHz on Apple silicon, a few ns a read),
 * or its nanoseconds where its rate is not a whole number of ticks a second. */
BOOL QueryPerformanceCounter(LARGE_INTEGER *t) {
    t->QuadPart = (LONGLONG)(rt_uptime_hz() ? mach_absolute_time() : rt_uptime_ns());
    return TRUE;
}
BOOL QueryPerformanceFrequency(LARGE_INTEGER *f) {
    u64 hz = rt_uptime_hz();
    f->QuadPart = (LONGLONG)(hz ? hz : 1000000000ull);
    return TRUE;
}
ULONGLONG GetTickCount64(void) { return rt_uptime_ns() / 1000000; }
#else
BOOL QueryPerformanceCounter(LARGE_INTEGER *t) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    t->QuadPart = (LONGLONG)ts.tv_sec * 1000000000LL + ts.tv_nsec;
    return TRUE;
}
BOOL QueryPerformanceFrequency(LARGE_INTEGER *f) { f->QuadPart = 1000000000LL; return TRUE; }
ULONGLONG GetTickCount64(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (ULONGLONG)ts.tv_sec * 1000 + (ULONGLONG)ts.tv_nsec / 1000000;
}
#endif
DWORD GetTickCount(void) { return (DWORD)GetTickCount64(); }

static void system_time(SYSTEMTIME *out, int local) {
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    struct tm tm;
    time_t t = ts.tv_sec;
    if (local) localtime_r(&t, &tm); else gmtime_r(&t, &tm);
    out->wYear = (WORD)(tm.tm_year + 1900);
    out->wMonth = (WORD)(tm.tm_mon + 1);
    out->wDayOfWeek = (WORD)tm.tm_wday;
    out->wDay = (WORD)tm.tm_mday;
    out->wHour = (WORD)tm.tm_hour;
    out->wMinute = (WORD)tm.tm_min;
    out->wSecond = (WORD)tm.tm_sec;
    out->wMilliseconds = (WORD)(ts.tv_nsec / 1000000);
}
void GetLocalTime(SYSTEMTIME *t) { system_time(t, 1); }
void GetSystemTime(SYSTEMTIME *t) { system_time(t, 0); }

/* FILETIME: 100 ns units since 1601 (UTC) */
static FILETIME filetime_of(struct timespec ts) {
    u64 v = ((u64)ts.tv_sec + 11644473600ull) * 10000000ull + (u64)ts.tv_nsec / 100;
    return (FILETIME){(DWORD)v, (DWORD)(v >> 32)};
}
static struct timespec timespec_of(const FILETIME *t) {
    u64 v = (u64)t->dwHighDateTime << 32 | t->dwLowDateTime;
    long long unix100 = (long long)v - 116444736000000000LL;
    return (struct timespec){(time_t)(unix100 / 10000000LL), (long)(unix100 % 10000000LL) * 100};
}
void GetSystemTimeAsFileTime(FILETIME *t) {
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    *t = filetime_of(ts);
}

/* ---- memory ------------------------------------------------------------------------------- */
#ifndef __APPLE__   /* (macOS: runtime/macos/memory.c, with the write watch) */
#define PAGE 4096ull
static pthread_mutex_t mem_lock = PTHREAD_MUTEX_INITIALIZER;
typedef struct Reservation { u64 base, size; int watch; } Reservation;
static Reservation *reservations;
static int nreservations, reservations_cap;
/* (the guest's regions, the savestates' chunks and undo records: the table outgrew a fixed 256 and a
 * reservation that could not be recorded could not be committed into later - the rollback's undo
 * records failed, dropping every older state) */
static int reservation_add(u64 lo, u64 size, int watch) {
    if (nreservations == reservations_cap) {
        int cap = reservations_cap ? reservations_cap * 2 : 1024;
        Reservation *n = realloc(reservations, sizeof *n * (size_t)cap);
        if (!n) return 0;
        reservations = n; reservations_cap = cap;
    }
    reservations[nreservations++] = (Reservation){lo, size, watch};
    return 1;
}

static Reservation *reservation_of(u64 lo, u64 hi) {
    for (int i = 0; i < nreservations; i++)
        if (reservations[i].base <= lo && hi <= reservations[i].base + reservations[i].size) return &reservations[i];
    return NULL;
}

static int prot_of(DWORD protect) {
    switch (protect & 0xFF) {
    case PAGE_NOACCESS: return PROT_NONE;
    case PAGE_READONLY: return PROT_READ;
    case PAGE_EXECUTE: case PAGE_EXECUTE_READ: return PROT_READ | PROT_EXEC;
    case PAGE_EXECUTE_READWRITE: return PROT_READ | PROT_WRITE | PROT_EXEC;
    default: return PROT_READ | PROT_WRITE;
    }
}

static void ww_register(u64 base, u64 size);
static void ww_commit(u64 lo, u64 hi);
static void ww_decommit(u64 lo, u64 hi);

LPVOID VirtualAlloc(LPVOID address, SIZE_T size, DWORD type, DWORD protect) {
    u64 lo = (u64)(uintptr_t)address & ~(PAGE - 1), hi = ((u64)(uintptr_t)address + size + PAGE - 1) & ~(PAGE - 1);
    if (!size) { last_error = ERROR_INVALID_PARAMETER; return NULL; }
    if ((type & MEM_RESERVE) || !address) {
        u64 bytes = hi - lo;
        int flags = MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | (address ? MAP_FIXED_NOREPLACE : 0);
        void *p = mmap(address ? (void *)(uintptr_t)lo : NULL, bytes, (type & MEM_COMMIT) ? prot_of(protect) : PROT_NONE, flags, -1, 0);
        if (p == MAP_FAILED) { last_error = ERROR_INVALID_ADDRESS; return NULL; }
        if (address && (u64)(uintptr_t)p != lo) { munmap(p, bytes); last_error = ERROR_INVALID_ADDRESS; return NULL; }
        lo = (u64)(uintptr_t)p;
        hi = lo + bytes;
        pthread_mutex_lock(&mem_lock);
        reservation_add(lo, hi - lo, (type & MEM_WRITE_WATCH) != 0);
        pthread_mutex_unlock(&mem_lock);
        if (type & MEM_WRITE_WATCH) {
            ww_register(lo, hi - lo);
            if (type & MEM_COMMIT) ww_commit(lo, hi);
        }
        return p;
    }
    if (!(type & MEM_COMMIT)) { last_error = ERROR_INVALID_PARAMETER; return NULL; }
    pthread_mutex_lock(&mem_lock);
    Reservation *r = reservation_of(lo, hi);
    int watch = r && r->watch;
    pthread_mutex_unlock(&mem_lock);
    if (!r) { last_error = ERROR_INVALID_ADDRESS; return NULL; }
    if (watch) ww_commit(lo, hi);
    else if (mprotect((void *)(uintptr_t)lo, hi - lo, prot_of(protect))) { last_error = ERROR_NOT_ENOUGH_MEMORY; return NULL; }
    return (void *)(uintptr_t)lo;
}

BOOL VirtualFree(LPVOID address, SIZE_T size, DWORD type) {
    u64 lo = (u64)(uintptr_t)address & ~(PAGE - 1);
    if (type & MEM_RELEASE) {
        pthread_mutex_lock(&mem_lock);
        for (int i = 0; i < nreservations; i++)
            if (reservations[i].base == lo) {
                munmap((void *)(uintptr_t)lo, reservations[i].size);
                reservations[i] = reservations[--nreservations];
                pthread_mutex_unlock(&mem_lock);
                return TRUE;
            }
        pthread_mutex_unlock(&mem_lock);
        last_error = ERROR_INVALID_ADDRESS;
        return FALSE;
    }
    if (type & MEM_DECOMMIT) {
        u64 hi = ((u64)(uintptr_t)address + size + PAGE - 1) & ~(PAGE - 1);
        pthread_mutex_lock(&mem_lock);
        Reservation *r = reservation_of(lo, hi);
        int watch = r && r->watch;
        pthread_mutex_unlock(&mem_lock);
        if (watch) ww_decommit(lo, hi);
        madvise((void *)(uintptr_t)lo, hi - lo, MADV_DONTNEED);   /* (the contents go, as on Windows) */
        mprotect((void *)(uintptr_t)lo, hi - lo, PROT_NONE);
        return TRUE;
    }
    last_error = ERROR_INVALID_PARAMETER;
    return FALSE;
}

BOOL VirtualProtect(LPVOID address, SIZE_T size, DWORD protect, PDWORD old) {
    if (old) *old = PAGE_READWRITE;
    u64 lo = (u64)(uintptr_t)address & ~(PAGE - 1), hi = ((u64)(uintptr_t)address + size + PAGE - 1) & ~(PAGE - 1);
    return mprotect((void *)(uintptr_t)lo, hi - lo, prot_of(protect)) ? fail_errno() : TRUE;
}

/* The mapping holding the address (committed, if readable or writable), or the free gap before the
 * next one. Asked with PROCMAP_QUERY (Linux 6.11: one mapping, found by its address); a kernel
 * without it answers with /proc/self/maps read from its start, a line at a time. Neither allocates:
 * the rollback's fault handler asks too (rt_veh_fault). */
struct rt_procmap_query {   /* (linux/fs.h of 6.11; the sysroot's headers predate it) */
    u64 size, query_flags, query_addr, vma_start, vma_end, vma_flags, vma_page_size, vma_offset, inode;
    u32 dev_major, dev_minor, vma_name_size, build_id_size;
    u64 vma_name_addr, build_id_addr;
};
#define RT_PROCMAP_QUERY _IOWR('f', 17, struct rt_procmap_query)
#define RT_PROCMAP_READABLE 1
#define RT_PROCMAP_WRITABLE 2
#define RT_PROCMAP_COVERING_OR_NEXT 0x10

/* The mapping holding a, or the next one: 1, with where it is and whether it is readable or
 * writable; 0: none from there on; -1: not known. */
static int maps_read(u64 a, u64 *lo, u64 *hi, int *r, int *w) {
    int fd = open("/proc/self/maps", O_RDONLY | O_CLOEXEC), found = 0;
    if (fd < 0) return -1;
    char buf[4096];
    u64 v[2] = {0, 0};
    int part = 0, perm = 0;   /* (of a line: 0 the start, 1 the end, 2 the permissions, 3 the rest) */
    for (ssize_t n; !found && ((n = read(fd, buf, sizeof buf)) > 0 || (n < 0 && errno == EINTR));)
        for (ssize_t i = 0; i < n && !found; i++) {
            char c = buf[i];
            if (c == '\n') { part = perm = 0; v[0] = v[1] = 0; }
            else if (part < 2) {
                if (c == '-' || c == ' ') part++;
                else v[part] = v[part] << 4 | (u64)(c <= '9' ? c - '0' : c - 'a' + 10);
            } else if (part == 2) {
                if (perm == 0) *r = c == 'r';
                else { *w = c == 'w'; part = 3; if (v[1] > a) { *lo = v[0]; *hi = v[1]; found = 1; } }
                perm++;
            }
        }
    close(fd);
    return found;
}
static int map_at_or_after(u64 a, u64 *lo, u64 *hi, int *r, int *w) {
    static int maps = -1;   /* (kept open: -2, the kernel has no such question) */
    int fd = __atomic_load_n(&maps, __ATOMIC_ACQUIRE);
    if (fd == -1) {
        int mine = open("/proc/self/maps", O_RDONLY | O_CLOEXEC), none = -1;
        if (mine < 0) return -1;
        if (__atomic_compare_exchange_n(&maps, &none, mine, 0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) fd = mine;
        else { close(mine); fd = none; }
    }
    if (fd >= 0) {
        struct rt_procmap_query q = {.size = sizeof q, .query_flags = RT_PROCMAP_COVERING_OR_NEXT, .query_addr = a};
        if (!ioctl(fd, RT_PROCMAP_QUERY, &q)) {
            *lo = q.vma_start; *hi = q.vma_end;
            *r = (q.vma_flags & RT_PROCMAP_READABLE) != 0; *w = (q.vma_flags & RT_PROCMAP_WRITABLE) != 0;
            return 1;
        }
        if (errno == ENOENT) return 0;
        __atomic_store_n(&maps, -2, __ATOMIC_RELEASE);   /* (left open: another thread may be asking) */
    }
    return maps_read(a, lo, hi, r, w);
}
SIZE_T VirtualQuery(LPCVOID address, MEMORY_BASIC_INFORMATION *info, SIZE_T length) {
    if (length < sizeof *info) return 0;
    u64 a = (u64)(uintptr_t)address & ~(PAGE - 1), lo = 0, hi = 0;
    int r = 0, w = 0;
    memset(info, 0, sizeof *info);
    if (map_at_or_after(a, &lo, &hi, &r, &w) <= 0) return 0;
    if (a >= lo) {
        info->BaseAddress = info->AllocationBase = (void *)(uintptr_t)lo;
        info->RegionSize = hi - lo;
        info->State = r || w ? MEM_COMMIT : MEM_RESERVE;
        info->Protect = w ? PAGE_READWRITE : r ? PAGE_READONLY : PAGE_NOACCESS;
        info->Type = MEM_PRIVATE;
        return sizeof *info;
    }
    info->BaseAddress = (void *)(uintptr_t)a;
    info->RegionSize = lo - a;
    info->State = MEM_FREE;
    info->Protect = PAGE_NOACCESS;
    return sizeof *info;
}
#endif

void GetSystemInfo(SYSTEM_INFO *info) {
    memset(info, 0, sizeof *info);
    info->dwPageSize = 4096;
    info->dwAllocationGranularity = 65536;
    long n = sysconf(_SC_NPROCESSORS_ONLN);
    info->dwNumberOfProcessors = n > 0 ? (DWORD)n : 1;
    info->lpMinimumApplicationAddress = (void *)0x10000;
    info->lpMaximumApplicationAddress = (void *)0x7FFFFFFEFFFFull;
}

/* ---- the write watch ---------------------------------------------------------------------- */
#ifndef __APPLE__
#ifndef UFFD_USER_MODE_ONLY
#define UFFD_USER_MODE_ONLY 1
#endif
#ifndef UFFD_FEATURE_WP_UNPOPULATED
#define UFFD_FEATURE_WP_UNPOPULATED (1 << 13)
#endif
#ifndef UFFD_FEATURE_WP_ASYNC
#define UFFD_FEATURE_WP_ASYNC (1 << 15)
#endif
/* (linux/fs.h of 6.7; the sysroot's headers predate it) */
struct rt_page_region { u64 start, end, categories; };
struct rt_pm_scan_arg {
    u64 size, flags, start, end, walk_end, vec, vec_len, max_pages, category_inverted, category_mask, category_anyof_mask, return_mask;
};
#define RT_PAGEMAP_SCAN _IOWR('f', 16, struct rt_pm_scan_arg)
#define RT_PM_SCAN_WP_MATCHING (1 << 0)
#define RT_PAGE_IS_WRITTEN (1 << 1)

enum { WW_NONE, WW_SCAN, WW_PROTECT };
static int ww_mode = -1;
static int uffd = -1, pagemap = -1;
#define RT_WW_AREAS 512  /* (the guest image, each NRO module, heap, stack, TLS: more than the 64 this
                          * used to hold; a run logged 46 ranges over 64 - 110 in all - which were then
                          * never watched, and the rollback's saves missed every write to them) */
static struct WatchArea { u64 base, size; u8 *committed, *dirty; } areas[RT_WW_AREAS];   /* bitmaps: one bit a page */
static int nareas;

static int bit(const u8 *map, u64 i) { return map[i >> 3] >> (i & 7) & 1; }
static void set_bit(u8 *map, u64 i) { __atomic_fetch_or(&map[i >> 3], (u8)(1u << (i & 7)), __ATOMIC_RELAXED); }
static void clear_bit(u8 *map, u64 i) { __atomic_fetch_and(&map[i >> 3], (u8)~(1u << (i & 7)), __ATOMIC_RELAXED); }

static struct WatchArea *area_of(u64 lo, u64 hi) {
    for (int i = 0; i < nareas; i++)
        if (areas[i].base <= lo && hi <= areas[i].base + areas[i].size) return &areas[i];
    return NULL;
}

static int uffd_protect(u64 lo, u64 hi, int on) {
    struct uffdio_writeprotect wp = {{lo, hi - lo}, on ? UFFDIO_WRITEPROTECT_MODE_WP : 0};
    return ioctl(uffd, UFFDIO_WRITEPROTECT, &wp);
}

static long scan(u64 lo, u64 hi, int reset, struct rt_page_region *vec, u64 nvec, u64 max_pages, u64 *walk_end) {
    struct rt_pm_scan_arg a;
    memset(&a, 0, sizeof a);
    a.size = sizeof a;
    a.flags = reset ? RT_PM_SCAN_WP_MATCHING : 0;
    a.start = lo;
    a.end = hi;
    a.vec = (u64)(uintptr_t)vec;
    a.vec_len = nvec;
    a.max_pages = max_pages;
    a.category_mask = RT_PAGE_IS_WRITTEN;
    a.return_mask = RT_PAGE_IS_WRITTEN;
    long n = ioctl(pagemap, RT_PAGEMAP_SCAN, &a);
    *walk_end = a.walk_end;
    return n;
}

/* Whether the kernel's watch works here: two pages, one written (by a system call, as reads
 * into guest memory are), exactly that one reported, and nothing after a reset. */
static int scan_works(void) {
    u8 *p = mmap(NULL, 2 * PAGE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (p == MAP_FAILED) return 0;
    int ok = 0;
    struct uffdio_register reg = {{(u64)(uintptr_t)p, 2 * PAGE}, UFFDIO_REGISTER_MODE_WP, 0};
    if (!ioctl(uffd, UFFDIO_REGISTER, &reg) && !uffd_protect((u64)(uintptr_t)p, (u64)(uintptr_t)p + 2 * PAGE, 1)) {
        int fds[2];
        if (!pipe(fds)) {
            ssize_t w = write(fds[1], "watch", 5), r = read(fds[0], p + PAGE + 100, 5);
            close(fds[0]);
            close(fds[1]);
            struct rt_page_region v[4];
            u64 end;
            long n = scan((u64)(uintptr_t)p, (u64)(uintptr_t)p + 2 * PAGE, 1, v, 4, 0, &end);
            int one = w == 5 && r == 5 && n == 1 && v[0].start == (u64)(uintptr_t)p + PAGE && v[0].end == (u64)(uintptr_t)p + 2 * PAGE;
            n = scan((u64)(uintptr_t)p, (u64)(uintptr_t)p + 2 * PAGE, 0, v, 4, 0, &end);
            ok = one && n == 0;
        }
    }
    munmap(p, 2 * PAGE);
    return ok;
}

static void ww_init(void) {
    if (ww_mode >= 0) return;
    ww_mode = WW_PROTECT;
    const char *force = getenv("SSBU_WRITE_WATCH");   /* "protect": the fallback, for testing */
    if (force && !strcmp(force, "protect")) return;
    uffd = (int)syscall(SYS_userfaultfd, O_CLOEXEC | O_NONBLOCK | UFFD_USER_MODE_ONLY);
    if (uffd < 0) uffd = (int)syscall(SYS_userfaultfd, O_CLOEXEC | O_NONBLOCK);
    if (uffd < 0) return;
    struct uffdio_api api = {UFFD_API, UFFD_FEATURE_WP_ASYNC | UFFD_FEATURE_WP_UNPOPULATED, 0};
    pagemap = open("/proc/self/pagemap", O_RDONLY | O_CLOEXEC);
    if (ioctl(uffd, UFFDIO_API, &api) || pagemap < 0 || !scan_works()) {
        close(uffd);
        uffd = -1;
        if (pagemap >= 0) close(pagemap);
        pagemap = -1;
        return;
    }
    ww_mode = WW_SCAN;
}

const char *rt_ww_mode(void) {
    ww_init();
    return ww_mode == WW_SCAN ? "kernel (userfaultfd + PAGEMAP_SCAN)" : "page protection (fallback)";
}

/* 0: an area's registration failed after the start. The kernel was to list the written pages of all of them; now nothing watches
 * some, and a savestate would miss what is written there (hle_rb_core.c: no rollback online then). */
static int ww_lost;
int rt_ww_whole(void) { return !ww_lost; }

static void ww_register(u64 base, u64 size) {
    ww_init();
    if (nareas == RT_WW_AREAS) { fprintf(stderr, "[mem] too many write-watched areas\n"); ww_lost = 1; return; }
    struct WatchArea *a = &areas[nareas];
    u64 pages = size / PAGE;
    a->committed = calloc(1, pages / 8 + 1);
    a->dirty = calloc(1, pages / 8 + 1);
    a->base = base;
    a->size = size;
    madvise((void *)(uintptr_t)base, size, MADV_NOHUGEPAGE);   /* (page-sized reports, not 2 MB ones) */
    if (ww_mode == WW_SCAN) {
        struct uffdio_register reg = {{base, size}, UFFDIO_REGISTER_MODE_WP, 0};
        if (ioctl(uffd, UFFDIO_REGISTER, &reg)) {
            fprintf(stderr, "[mem] userfaultfd registration failed (errno %d): using page protection\n", errno);
            ww_mode = WW_PROTECT;
            ww_lost = 1;
        }
    }
    nareas++;
}

/* Newly committed pages start unwritten. */
static void ww_commit(u64 lo, u64 hi) {
    struct WatchArea *a = area_of(lo, hi);
    if (!a) { mprotect((void *)(uintptr_t)lo, hi - lo, PROT_READ | PROT_WRITE); return; }
    mprotect((void *)(uintptr_t)lo, hi - lo, ww_mode == WW_PROTECT ? PROT_READ : PROT_READ | PROT_WRITE);
    u64 first = (lo - a->base) / PAGE, last = (hi - a->base) / PAGE;
    for (u64 i = first; i < last;) {   /* runs not committed before */
        if (bit(a->committed, i)) { i++; continue; }
        u64 j = i;
        while (j < last && !bit(a->committed, j)) { set_bit(a->committed, j); clear_bit(a->dirty, j); j++; }
        if (ww_mode == WW_SCAN) uffd_protect(a->base + i * PAGE, a->base + j * PAGE, 1);
        i = j;
    }
    if (ww_mode == WW_PROTECT)   /* (pages committed before keep their state: writable if written) */
        for (u64 i = first; i < last; i++)
            if (bit(a->dirty, i)) mprotect((void *)(uintptr_t)(a->base + i * PAGE), PAGE, PROT_READ | PROT_WRITE);
}

static void ww_decommit(u64 lo, u64 hi) {
    struct WatchArea *a = area_of(lo, hi);
    if (!a) return;
    for (u64 i = (lo - a->base) / PAGE; i < (hi - a->base) / PAGE; i++) { clear_bit(a->committed, i); clear_bit(a->dirty, i); }
}

/* (from the fault handler) A write to a protected page of a watched area: note it, allow it. */
int rt_ww_fault(void *address) {
    if (ww_mode != WW_PROTECT) return 0;
    u64 p = (u64)(uintptr_t)address & ~(PAGE - 1);
    struct WatchArea *a = area_of(p, p + PAGE);
    if (!a || !bit(a->committed, (p - a->base) / PAGE)) return 0;
    set_bit(a->dirty, (p - a->base) / PAGE);
    return mprotect((void *)(uintptr_t)p, PAGE, PROT_READ | PROT_WRITE) == 0;
}

void rt_ww_prepare_write(void *p, size_t n) {
    if (ww_mode != WW_PROTECT || !n) return;
    u64 lo = (u64)(uintptr_t)p & ~(PAGE - 1), hi = ((u64)(uintptr_t)p + n + PAGE - 1) & ~(PAGE - 1);
    for (struct WatchArea *a = area_of(lo, lo + PAGE); a && lo < hi; lo += PAGE)
        if (lo >= a->base && lo < a->base + a->size && bit(a->committed, (lo - a->base) / PAGE) && !bit(a->dirty, (lo - a->base) / PAGE)) {
            set_bit(a->dirty, (lo - a->base) / PAGE);
            mprotect((void *)(uintptr_t)lo, PAGE, PROT_READ | PROT_WRITE);
        }
}

/* The first committed page of the area in [i, last), or last. */
static u64 next_committed(const struct WatchArea *a, u64 i, u64 last) {
    while (i < last) {
        if (!(i & 7) && !a->committed[i >> 3]) {
            u64 w;
            if (!(i & 63) && i + 64 <= last && (memcpy(&w, a->committed + (i >> 3), 8), !w)) i += 64;
            else i += 8;
            continue;
        }
        if (bit(a->committed, i)) return i;
        i++;
    }
    return last;
}

UINT GetWriteWatch(DWORD flags, PVOID base, SIZE_T size, PVOID *addresses, ULONG_PTR *count, ULONG *granularity) {
    u64 lo = (u64)(uintptr_t)base & ~(PAGE - 1), hi = ((u64)(uintptr_t)base + size + PAGE - 1) & ~(PAGE - 1);
    struct WatchArea *a = area_of(lo, hi);
    if (granularity) *granularity = (ULONG)PAGE;
    if (!a || !count) { last_error = ERROR_INVALID_PARAMETER; return 1; }
    ULONG_PTR cap = *count, n = 0;
    if (ww_mode == WW_SCAN) {
        /* (committed pages only, as on Windows: the kernel's answer counts a page never committed as
         * written. The game's 64 GB heap asked whole gave 16 million of those, 0.9 s as a fight with
         * rollback began. A run of committed pages is asked at once, gaps under 4 MB with it) */
        struct rt_page_region vec[1024];
        u64 last = (hi - a->base) / PAGE;
        for (u64 at = lo; n < cap;) {
            u64 i = next_committed(a, (at - a->base) / PAGE, last), to = i, j;
            if (i >= last) break;
            do {
                while (to < last && bit(a->committed, to)) to++;
                j = next_committed(a, to, last);
            } while (j < last && j - to < 1024 && (to = j, 1));
            u64 stop = a->base + to * PAGE, end;
            at = a->base + i * PAGE;
            long got = scan(at, stop, flags & WRITE_WATCH_FLAG_RESET, vec, 1024, cap - n, &end);
            if (got < 0) { last_error = rt_win32_error(errno); return 1; }
            for (long k = 0; k < got; k++)
                for (u64 pg = vec[k].start; pg < vec[k].end && n < cap; pg += PAGE)
                    if (bit(a->committed, (pg - a->base) / PAGE)) addresses[n++] = (void *)(uintptr_t)pg;
            at = end > at && end < stop ? end : stop;   /* (short of it, the vector filled up: go on from there) */
        }
    } else {
        for (u64 i = (lo - a->base) / PAGE; i < (hi - a->base) / PAGE && n < cap; i++)
            if (bit(a->dirty, i)) {
                addresses[n++] = (void *)(uintptr_t)(a->base + i * PAGE);
                if (flags & WRITE_WATCH_FLAG_RESET) {
                    clear_bit(a->dirty, i);
                    mprotect((void *)(uintptr_t)(a->base + i * PAGE), PAGE, PROT_READ);
                }
            }
    }
    *count = n;
    return 0;
}

UINT ResetWriteWatch(LPVOID base, SIZE_T size) {
    u64 lo = (u64)(uintptr_t)base & ~(PAGE - 1), hi = ((u64)(uintptr_t)base + size + PAGE - 1) & ~(PAGE - 1);
    struct WatchArea *a = area_of(lo, hi);
    if (!a) return 1;
    if (ww_mode == WW_SCAN) return uffd_protect(lo, hi, 1) ? 1 : 0;
    for (u64 i = (lo - a->base) / PAGE; i < (hi - a->base) / PAGE;) {   /* runs of written, committed pages */
        if (!bit(a->dirty, i) || !bit(a->committed, i)) { i++; continue; }
        u64 j = i;
        while (j < (hi - a->base) / PAGE && bit(a->dirty, j) && bit(a->committed, j)) clear_bit(a->dirty, j++);
        mprotect((void *)(uintptr_t)(a->base + i * PAGE), (j - i) * PAGE, PROT_READ);
        i = j;
    }
    return 0;
}
#endif

/* ---- files -------------------------------------------------------------------------------- */
const char *rt_unix_path(const char *path, char *buf, size_t n) {
    snprintf(buf, n, "%s", path);
    for (char *p = buf; *p; p++) if (*p == '\\') *p = '/';
    return buf;
}

int rt_fd_of(HANDLE h) {
    Obj *o = obj_of(h, H_FILE);
    return o ? o->fd : -1;
}

HANDLE CreateFileA(LPCSTR path, DWORD access, DWORD share, void *security, DWORD disposition, DWORD flags, HANDLE template_file) {
    (void)share; (void)security; (void)template_file;
    char buf[4096];
    int mode = (access & GENERIC_WRITE) ? ((access & GENERIC_READ) ? O_RDWR : O_WRONLY) : O_RDONLY;
    switch (disposition) {
    case CREATE_NEW: mode |= O_CREAT | O_EXCL; break;
    case CREATE_ALWAYS: mode |= O_CREAT | O_TRUNC; break;
    case OPEN_ALWAYS: mode |= O_CREAT; break;
    case TRUNCATE_EXISTING: mode |= O_TRUNC; break;
    }
    int fd = open(rt_unix_path(path, buf, sizeof buf), mode | O_CLOEXEC, 0644);
    if (fd < 0) {
        last_error = errno == EEXIST ? ERROR_FILE_EXISTS : rt_win32_error(errno);
        return INVALID_HANDLE_VALUE;
    }
    struct stat st;
    if (!fstat(fd, &st) && S_ISDIR(st.st_mode)) { close(fd); last_error = ERROR_ACCESS_DENIED; return INVALID_HANDLE_VALUE; }
#ifdef __APPLE__
    if (flags & FILE_FLAG_RANDOM_ACCESS) fcntl(fd, F_RDAHEAD, 0);   /* (no read-ahead: macOS's posix_fadvise) */
#else
    if (flags & FILE_FLAG_RANDOM_ACCESS) posix_fadvise(fd, 0, 0, POSIX_FADV_RANDOM);
#endif
    Obj *o = new_obj(H_FILE);
    o->fd = fd;
    return o;
}

#ifdef __APPLE__
int rt_ww_storable(const void *p, size_t n);   /* (runtime/macos/memory.c) */

/* The read through a host buffer, a megabyte at a time, copied into buf by stores: a store to a
 * protected page faults, and the fault handler lets it through (rt_ww_fault), however often the
 * renderer protects the pages again meanwhile. (Opening them first only spares those faults.) */
static ssize_t read_bounced(int fd, void *buf, size_t n, off_t offset, int positional) {
    size_t cap = n < (1u << 20) ? n : (1u << 20), done = 0;
    u8 *tmp = malloc(cap);
    if (!tmp) { errno = ENOMEM; return -1; }
    while (done < n) {
        size_t want = n - done < cap ? n - done : cap;
        ssize_t r = positional ? pread(fd, tmp, want, offset + (off_t)done) : read(fd, tmp, want);
        if (r < 0 && errno == EINTR) continue;
        if (r < 0 && !done) { int err = errno; free(tmp); errno = err; return -1; }
        if (r <= 0) break;
        rt_ww_prepare_write((u8 *)buf + done, (size_t)r);
        memcpy((u8 *)buf + done, tmp, (size_t)r);
        done += (size_t)r;
        if ((size_t)r < want) break;   /* (the end of the file) */
    }
    free(tmp);
    return (ssize_t)done;
}
#endif

/* A read into memory the protecting write watch may have protected: a system call writing a
 * protected page fails with EFAULT rather than faulting. On Linux the pages are opened and the
 * read tried again. On macOS that is not enough: the renderer may protect them again before the
 * call reaches them (a reset of anything sharing their 16 KiB pages), and the call then fails
 * having filled the pages before (read() moving the file offset on by those) - so the read goes
 * back to where it started and through a host buffer. */
static ssize_t read_some(int fd, void *buf, size_t n, off_t offset, int positional) {
#ifdef __APPLE__   /* (macOS: always the protecting watch) */
    off_t start = positional ? offset : lseek(fd, 0, SEEK_CUR);
    ssize_t r = positional ? pread(fd, buf, n, offset) : read(fd, buf, n);
    if (r >= 0 || errno != EFAULT) return r;
    if (!positional && start >= 0) lseek(fd, start, SEEK_SET);
    if (!rt_ww_storable(buf, n)) { errno = EFAULT; return -1; }   /* (memory no store can go to: not the watch's doing) */
    return read_bounced(fd, buf, n, offset, positional);
#else
    ssize_t r = positional ? pread(fd, buf, n, offset) : read(fd, buf, n);
    if (r < 0 && errno == EFAULT && ww_mode == WW_PROTECT) {
        rt_ww_prepare_write(buf, n);
        r = positional ? pread(fd, buf, n, offset) : read(fd, buf, n);
    }
    return r;
#endif
}

BOOL ReadFile(HANDLE h, LPVOID buffer, DWORD size, LPDWORD read_count, LPOVERLAPPED overlapped) {
    Obj *o = obj_of(h, H_FILE);
    if (read_count) *read_count = 0;
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    u8 *p = buffer;
    off_t at = overlapped ? (off_t)((u64)overlapped->OffsetHigh << 32 | overlapped->Offset) : 0;
    DWORD done = 0;
    while (done < size) {
        ssize_t r = read_some(o->fd, p + done, size - done, at + done, overlapped != NULL);
        if (r < 0) { if (errno == EINTR) continue; return fail_errno(); }
        if (!r) break;
        done += (DWORD)r;
    }
    if (read_count) *read_count = done;
    if (overlapped && !done && size) { last_error = ERROR_HANDLE_EOF; return FALSE; }
    return TRUE;
}

BOOL WriteFile(HANDLE h, LPCVOID buffer, DWORD size, LPDWORD written, LPOVERLAPPED overlapped) {
    Obj *o = obj_of(h, H_FILE);
    if (written) *written = 0;
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    const u8 *p = buffer;
    off_t at = overlapped ? (off_t)((u64)overlapped->OffsetHigh << 32 | overlapped->Offset) : 0;
    DWORD done = 0;
    while (done < size) {
        ssize_t r = overlapped ? pwrite(o->fd, p + done, size - done, at + done) : write(o->fd, p + done, size - done);
        if (r < 0) { if (errno == EINTR) continue; return fail_errno(); }
        done += (DWORD)r;
    }
    if (written) *written = done;
    return TRUE;
}

BOOL GetFileSizeEx(HANDLE h, LARGE_INTEGER *size) {
    Obj *o = obj_of(h, H_FILE);
    struct stat st;
    if (!o || fstat(o->fd, &st)) return fail_errno();
    size->QuadPart = st.st_size;
    return TRUE;
}

BOOL SetFilePointerEx(HANDLE h, LARGE_INTEGER distance, LARGE_INTEGER *new_position, DWORD method) {
    Obj *o = obj_of(h, H_FILE);
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    off_t r = lseek(o->fd, (off_t)distance.QuadPart, method == FILE_END ? SEEK_END : method == FILE_CURRENT ? SEEK_CUR : SEEK_SET);
    if (r < 0) return fail_errno();
    if (new_position) new_position->QuadPart = r;
    return TRUE;
}

BOOL SetEndOfFile(HANDLE h) {
    Obj *o = obj_of(h, H_FILE);
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    off_t at = lseek(o->fd, 0, SEEK_CUR);
    return at < 0 || ftruncate(o->fd, at) ? fail_errno() : TRUE;
}

/* To the disk itself: macOS's fsync leaves the data in the drive's cache, F_FULLFSYNC has the
 * drive write it out (as FlushFileBuffers does on Windows); fsync where the file system has no
 * F_FULLFSYNC. */
static int full_fsync(int fd) {
#ifdef __APPLE__
    if (!fcntl(fd, F_FULLFSYNC)) return 0;
#endif
    return fsync(fd);
}

BOOL FlushFileBuffers(HANDLE h) {
    Obj *o = obj_of(h, H_FILE);
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    return full_fsync(o->fd) ? fail_errno() : TRUE;
}

#ifdef __APPLE__   /* (stat's times by their Darwin names; macOS keeps a real creation time) */
#define st_atim st_atimespec
#define st_mtim st_mtimespec
#define st_ctim st_birthtimespec
#endif

/* (Linux keeps no creation time: the change time stands in for it) */
BOOL GetFileTime(HANDLE h, FILETIME *created, FILETIME *accessed, FILETIME *written) {
    Obj *o = obj_of(h, H_FILE);
    struct stat st;
    if (!o || fstat(o->fd, &st)) return fail_errno();
    if (created) *created = filetime_of(st.st_ctim);
    if (accessed) *accessed = filetime_of(st.st_atim);
    if (written) *written = filetime_of(st.st_mtim);
    return TRUE;
}

BOOL SetFileTime(HANDLE h, const FILETIME *created, const FILETIME *accessed, const FILETIME *written) {
    (void)created;
    Obj *o = obj_of(h, H_FILE);
    if (!o) { last_error = ERROR_INVALID_HANDLE; return FALSE; }
    struct timespec t[2] = {{0, UTIME_OMIT}, {0, UTIME_OMIT}};
    if (accessed) t[0] = timespec_of(accessed);
    if (written) t[1] = timespec_of(written);
    return futimens(o->fd, t) ? fail_errno() : TRUE;
}

BOOL DeleteFileA(LPCSTR path) {
    char buf[4096];
    return unlink(rt_unix_path(path, buf, sizeof buf)) ? fail_errno() : TRUE;
}

BOOL CreateDirectoryA(LPCSTR path, void *security) {
    (void)security;
    char buf[4096];
    return mkdir(rt_unix_path(path, buf, sizeof buf), 0755) ? fail_errno() : TRUE;
}

int _mkdir(const char *path) {
    char buf[4096];
    return mkdir(rt_unix_path(path, buf, sizeof buf), 0755);
}

BOOL RemoveDirectoryA(LPCSTR path) {
    char buf[4096];
    return rmdir(rt_unix_path(path, buf, sizeof buf)) ? fail_errno() : TRUE;
}

/* rename() without replacing what is at `b` (Windows' MoveFileEx without MOVEFILE_REPLACE_EXISTING
 * fails there with ERROR_ALREADY_EXISTS): renameat2's RENAME_NOREPLACE on Linux, renamex_np's
 * RENAME_EXCL on macOS. On a file system without those, a file gets its new name by link, which
 * never replaces, then loses the old; a folder (or a file on a file system without links: FAT)
 * is looked for first and then renamed, which another process creating `b` in between could
 * race. A change of case only, which a case-insensitive file system sees as `b` being there
 * already, is a rename. -1 with errno if not done. */
static int rename_noreplace(const char *a, const char *b) {
    struct stat sa, sb;
#ifdef __APPLE__
    if (!renamex_np(a, b, RENAME_EXCL)) return 0;
    if (errno != ENOTSUP && errno != EINVAL) goto failed;
#elif defined SYS_renameat2
    if (!syscall(SYS_renameat2, AT_FDCWD, a, AT_FDCWD, b, 1 /* RENAME_NOREPLACE */)) return 0;
    if (errno != ENOSYS && errno != EINVAL) goto failed;
#endif
    if (lstat(a, &sa)) return -1;
    if (!S_ISDIR(sa.st_mode)) {
        if (!link(a, b)) {
            if (!unlink(a)) return 0;
            int err = errno;
            unlink(b);
            errno = err;
            return -1;
        }
        if (errno == EEXIST) goto failed;
    }
    if (!lstat(b, &sb)) { errno = EEXIST; goto failed; }
    return rename(a, b);
failed:
    if (errno == EEXIST && !strcasecmp(a, b) && !lstat(a, &sa) && !lstat(b, &sb) && sa.st_dev == sb.st_dev && sa.st_ino == sb.st_ino)
        return rename(a, b);
    return -1;
}

/* rename() is atomic. Without MOVEFILE_REPLACE_EXISTING nothing at `to` is replaced, as on
 * Windows. With MOVEFILE_WRITE_THROUGH the file and the folder now holding its name are flushed
 * before it returns, so the move survives a power cut (the folder to the disk itself on macOS). A
 * file system that cannot flush (EINVAL, ENOTSUP, ENOSYS: some network and FUSE ones, for folders)
 * is not a failure: the move is made, without that promise. An I/O error is: FALSE, with the move
 * made. */
static int flushed(const char *path, int full) {   /* 0 with errno on a real failure */
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) return 0;
    int r = full ? full_fsync(fd) : fsync(fd), err = errno;
    close(fd);
    errno = err;
    return !r || err == EINVAL || err == ENOTSUP || err == ENOSYS;
}
BOOL MoveFileExA(LPCSTR from, LPCSTR to, DWORD flags) {
    char a[4096], b[4096];
    rt_unix_path(from, a, sizeof a);
    rt_unix_path(to, b, sizeof b);
    if (flags & MOVEFILE_REPLACE_EXISTING ? rename(a, b) : rename_noreplace(a, b)) return fail_errno();
    if (!(flags & MOVEFILE_WRITE_THROUGH)) return TRUE;
    if (!flushed(b, 0)) return fail_errno();
    char *slash = strrchr(b, '/');
    if (slash == b) slash[1] = 0;
    else if (slash) *slash = 0;
    else snprintf(b, sizeof b, ".");
    return flushed(b, 1) ? TRUE : fail_errno();
}

DWORD GetFileAttributesA(LPCSTR path) {
    char buf[4096];
    struct stat st;
    if (stat(rt_unix_path(path, buf, sizeof buf), &st)) { last_error = rt_win32_error(errno); return INVALID_FILE_ATTRIBUTES; }
    return S_ISDIR(st.st_mode) ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
}

BOOL GetFileAttributesExA(LPCSTR path, GET_FILEEX_INFO_LEVELS level, void *out) {
    char buf[4096];
    struct stat st;
    WIN32_FILE_ATTRIBUTE_DATA *d = (WIN32_FILE_ATTRIBUTE_DATA *)out;
    if (level != GetFileExInfoStandard || !d) { last_error = ERROR_INVALID_PARAMETER; return FALSE; }
    if (stat(rt_unix_path(path, buf, sizeof buf), &st)) return fail_errno();
    d->dwFileAttributes = S_ISDIR(st.st_mode) ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
    d->ftCreationTime = filetime_of(st.st_ctim);
    d->ftLastAccessTime = filetime_of(st.st_atim);
    d->ftLastWriteTime = filetime_of(st.st_mtim);
    d->nFileSizeHigh = S_ISDIR(st.st_mode) ? 0 : (DWORD)((u64)st.st_size >> 32);
    d->nFileSizeLow = S_ISDIR(st.st_mode) ? 0 : (DWORD)st.st_size;
    return TRUE;
}

/* The path made absolute against the current folder (not resolved: it need not exist). Returns
 * the length written, or the size needed (with the terminator) when the buffer is too small. */
DWORD GetFullPathNameA(LPCSTR path, DWORD size, LPSTR buffer, LPSTR *file_part) {
    char in[4096], out[8192];
    rt_unix_path(path, in, sizeof in);
    if (in[0] == '/') snprintf(out, sizeof out, "%s", in);
    else {
        char cwd[4096];
        if (!getcwd(cwd, sizeof cwd)) return (DWORD)fail_errno();
        snprintf(out, sizeof out, "%s/%s", cwd, in);
    }
    size_t n = strlen(out);
    if (n + 1 > size) return (DWORD)(n + 1);
    memcpy(buffer, out, n + 1);
    if (file_part) { char *s = strrchr(buffer, '/'); *file_part = s && s[1] ? s + 1 : NULL; }
    return (DWORD)n;
}

LONG CompareFileTime(const FILETIME *a, const FILETIME *b) {
    u64 x = (u64)a->dwHighDateTime << 32 | a->dwLowDateTime, y = (u64)b->dwHighDateTime << 32 | b->dwLowDateTime;
    return x < y ? -1 : x > y;
}

/* Directory searches: "<dir>/<pattern>", with "." and ".." listed first, as Windows does on
 * NTFS. The rest come in NTFS's order, not readdir's: a folder's index is sorted by the names in
 * upper case, compared as UTF-16 code units - so "B.dll" comes before "_a.dll", and the order is
 * the same on every disk (save listings, the order native mods load in: hle_native_mods.c). Here
 * only a-z are made upper case (NTFS's table has the other alphabets too), and two names the
 * same but for case, which NTFS cannot hold, come in strcmp order.
 * The pattern matches as Windows' does for its ordinary forms, ignoring case: * any run of
 * characters (dots too), ? one character, *.* everything. Not done: DOS's special cases ("*."
 * for names without a dot, "a.*" also matching "a", a trailing ? matching nothing) and matches on
 * 8.3 short names. */
static const char *utf16_unit(const char *s, u32 *unit, u32 *low) {   /* the next code point, as one or two units */
    const u8 *p = (const u8 *)s;
    u32 c = p[0], n = c >= 0xF0 && c < 0xF8 ? 3 : c >= 0xE0 ? 2 : c >= 0xC0 ? 1 : 0;
    if (c >= 0x80 && c < 0xC0) n = 0;   /* (not UTF-8: the byte as it is) */
    for (u32 i = 1; i <= n; i++) if ((p[i] & 0xC0) != 0x80) n = 0;
    if (n) { c &= 0x3F >> n; for (u32 i = 1; i <= n; i++) c = c << 6 | (p[i] & 0x3F); }
    if (c >= 'a' && c <= 'z') c -= 32;
    *low = 0;
    if (c >= 0x10000) { *low = 0xDC00 | (c & 0x3FF); c = 0xD800 | ((c - 0x10000) >> 10); }
    *unit = c;
    return s + n + 1;
}
static int ntfs_order(const void *x, const void *y) {
    const char *a = *(char *const *)x, *b = *(char *const *)y;
    while (*a && *b) {
        u32 ua, la, ub, lb;
        a = utf16_unit(a, &ua, &la);
        b = utf16_unit(b, &ub, &lb);
        if (ua != ub) return ua < ub ? -1 : 1;
        if (la != lb) return la < lb ? -1 : 1;
    }
    if (*a || *b) return *a ? 1 : -1;
    return strcmp(*(char *const *)x, *(char *const *)y);
}
static int win_match(const char *p, const char *s) {
    for (;;) {
        if (*p == '*') {
            while (*p == '*') p++;
            if (!*p) return 1;
            for (; *s; s++) if (win_match(p, s)) return 1;
            return 0;
        }
        if (!*s) return !*p;
        if (*p == '?') {   /* (one character: its UTF-8 continuation bytes with it) */
            p++;
            for (s++; (*(const u8 *)s & 0xC0) == 0x80; s++) {}
            continue;
        }
        if (!*p || tolower((u8)*p) != tolower((u8)*s)) return 0;
        p++, s++;
    }
}
static BOOL find_next(Obj *o, WIN32_FIND_DATAA *data) {
    while (o->next < o->nnames) {
        const char *name = o->names[o->next++];
        memset(data, 0, sizeof *data);
        snprintf(data->cFileName, sizeof data->cFileName, "%s", name);
        char full[2048];
        snprintf(full, sizeof full, "%s/%s", o->dir_path, name);
        struct stat st;
        if (!stat(full, &st)) {
            data->dwFileAttributes = S_ISDIR(st.st_mode) ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            data->nFileSizeHigh = (DWORD)((u64)st.st_size >> 32);
            data->nFileSizeLow = (DWORD)st.st_size;
#ifdef __APPLE__
            data->ftCreationTime = filetime_of(st.st_ctim);   /* (the birth time: above) */
            data->ftLastWriteTime = filetime_of(st.st_mtim);
#else
            data->ftCreationTime = data->ftLastWriteTime = filetime_of(st.st_mtim);   /* (no birth time in stat) */
#endif
            data->ftLastAccessTime = filetime_of(st.st_atim);
        } else data->dwFileAttributes = FILE_ATTRIBUTE_NORMAL;
        return TRUE;
    }
    last_error = ERROR_NO_MORE_FILES;
    return FALSE;
}

HANDLE FindFirstFileA(LPCSTR pattern, WIN32_FIND_DATAA *data) {
    char buf[4096];
    rt_unix_path(pattern, buf, sizeof buf);
    char *slash = strrchr(buf, '/');
    Obj *o = new_obj(H_FIND);
    if (slash) { *slash = 0; snprintf(o->dir_path, sizeof o->dir_path, "%s", buf[0] ? buf : "/"); snprintf(o->pattern, sizeof o->pattern, "%s", slash + 1); }
    else { snprintf(o->dir_path, sizeof o->dir_path, "."); snprintf(o->pattern, sizeof o->pattern, "%s", buf); }
    if (!strcmp(o->pattern, "*.*")) snprintf(o->pattern, sizeof o->pattern, "*");
    o->dir = opendir(o->dir_path);
    if (!o->dir) { last_error = rt_win32_error(errno) == ERROR_FILE_NOT_FOUND ? ERROR_PATH_NOT_FOUND : rt_win32_error(errno); obj_release(o); return INVALID_HANDLE_VALUE; }
    int cap = 0, dots = 0;   /* (every name now, then the folder is closed: the search is a snapshot, sorted) */
    for (struct dirent *e; (e = readdir(o->dir));) {
        int dot = !strcmp(e->d_name, ".") || !strcmp(e->d_name, "..");
        if (!win_match(o->pattern, e->d_name)) continue;
        if (o->nnames == cap) {
            char **more = realloc(o->names, sizeof *more * (size_t)(cap ? cap * 2 : 64));
            if (more) { o->names = more; cap = cap ? cap * 2 : 64; }
        }
        char *copy = o->nnames < cap ? strdup(e->d_name) : NULL;
        if (!copy) {   /* (no partial list: a search that missed names would look complete) */
            obj_release(o);
            last_error = ERROR_NOT_ENOUGH_MEMORY;
            return INVALID_HANDLE_VALUE;
        }
        if (dot) {   /* ("." before "..", both before the rest) */
            memmove(o->names + dots + 1, o->names + dots, sizeof *o->names * (size_t)(o->nnames - dots));
            o->names[dots++] = copy;
            if (dots == 2 && !strcmp(o->names[0], "..")) { char *t = o->names[0]; o->names[0] = o->names[1]; o->names[1] = t; }
        } else o->names[o->nnames] = copy;
        o->nnames++;
    }
    closedir(o->dir);
    o->dir = NULL;
    if (o->nnames > dots) qsort(o->names + dots, (size_t)(o->nnames - dots), sizeof *o->names, ntfs_order);
    if (!find_next(o, data)) { obj_release(o); last_error = ERROR_FILE_NOT_FOUND; return INVALID_HANDLE_VALUE; }
    return o;
}

BOOL FindNextFileA(HANDLE h, WIN32_FIND_DATAA *data) {
    Obj *o = obj_of(h, H_FIND);
    return o ? find_next(o, data) : FALSE;
}

BOOL FindClose(HANDLE h) { return CloseHandle(h); }

/* ---- the process -------------------------------------------------------------------------- */
errno_t rand_s(unsigned int *value) {
#ifdef __APPLE__
    arc4random_buf(value, sizeof *value);
    return 0;
#else
    return getrandom(value, sizeof *value, 0) == (ssize_t)sizeof *value ? 0 : EIO;
#endif
}

void ExitProcess(UINT code) {
    fflush(NULL);
    _exit((int)code);
}

#ifdef __APPLE__   /* (the program's Mach-O header: where it is loaded) */
HMODULE GetModuleHandleW(LPCWSTR name) { return name ? NULL : (HMODULE)&_mh_execute_header; }
HMODULE GetModuleHandleA(LPCSTR name) { return name ? NULL : (HMODULE)&_mh_execute_header; }
#else
extern char __executable_start[];
HMODULE GetModuleHandleW(LPCWSTR name) { return name ? NULL : (HMODULE)__executable_start; }
HMODULE GetModuleHandleA(LPCSTR name) { return name ? NULL : (HMODULE)__executable_start; }
#endif

USHORT CaptureStackBackTrace(ULONG skip, ULONG count, PVOID *frames, PULONG hash) {
    void *all[128];
    int n = backtrace(all, 128);
    USHORT out = 0;
    for (int i = (int)skip + 1; i < n && out < count; i++) frames[out++] = all[i];
    if (hash) *hash = 0;
    return out;
}

void OutputDebugStringA(LPCSTR text) { fputs(text, stderr); }

#ifdef __APPLE__
BOOL IsDebuggerPresent(void) {   /* (the kernel's flag that something traces the process) */
    struct kinfo_proc info;
    size_t size = sizeof info;
    int mib[4] = {CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()};
    memset(&info, 0, sizeof info);
    return sysctl(mib, 4, &info, &size, NULL, 0) == 0 && (info.kp_proc.p_flag & P_TRACED) != 0;
}
#else
BOOL IsDebuggerPresent(void) {
    FILE *f = fopen("/proc/self/status", "r");
    char line[256];
    int tracer = 0;
    while (f && fgets(line, sizeof line, f))
        if (!strncmp(line, "TracerPid:", 10)) { tracer = atoi(line + 10); break; }
    if (f) fclose(f);
    return tracer != 0;
}
#endif

/* ---- context, the TEB, vectored handlers, message boxes ------------------------------------------
 * What the rollback (hle_rb_state.c, hle_rb_core.c) needs beyond the waits, threads and fibers
 * above. macOS builds this file too, with its own captured contexts (macos/fiber_arm64.S). */

#ifdef __APPLE__
/* (macos/fiber.c's, where it is linked: the tests that build this file alone have no fibers) */
__attribute__((weak)) int rt_fiber_stack(void **base, void **limit) { (void)base; (void)limit; return 0; }
#endif

/* This thread's stack bounds, as the TEB's (StackBase the top, StackLimit the bottom). Filled
 * once per thread, on first use: Linux from pthread_getattr_np, macOS from the thread's stack
 * address and size. gpu_vk_landing.c and hle_rb_state.c's stack_base() read them.
 * The top of a thread CreateThread made is its entry function's frame, not the end of the block: glibc keeps the
 * thread's own structure (struct pthread) and its thread-local variables at the end of the same block, and
 * pthread_getattr_np counts them in. The rollback saves the stack up to StackBase and puts it back at a load: with
 * them inside, a load puts an old copy of glibc's own data back (probably 0.6.0's crash in the next wait on Linux).
 * tests/test_thread_stack.py checks it. */
void *NtCurrentTeb(void) {
    static __thread NT_TIB tib;
    static __thread int filled;
    static __thread void *thread_base, *thread_limit;
    if (!filled) {
        filled = 1;
        memset(&tib, 0, sizeof tib);
        tib.Self = &tib;
#ifdef __APPLE__
        void *top = pthread_get_stackaddr_np(pthread_self());
        size_t size = pthread_get_stacksize_np(pthread_self());
        thread_base = top;
        thread_limit = (void *)((uintptr_t)top - size);
#else
        pthread_attr_t attr;
        void *base = NULL;
        size_t size = 0;
        if (!pthread_getattr_np(pthread_self(), &attr)) {
            pthread_attr_getstack(&attr, &base, &size);
            pthread_attr_destroy(&attr);
        }
        if (base) {
            thread_base = (void *)((uintptr_t)base + size);
            thread_limit = base;
        }
#endif
    }
    /* (on a fiber, the TEB's stack is the fiber's, as Windows' switches it with the fiber: the
     * rollback copies the stack from Rsp up to StackBase, and on a fiber that is its own stack) */
#ifdef __APPLE__
    if (rt_fiber_stack(&tib.StackBase, &tib.StackLimit)) return &tib;
#else
    if (current_fiber && *(u64 *)(current_fiber->blk + 0x10)) {
        tib.StackBase = (void *)(uintptr_t)*(u64 *)(current_fiber->blk + 0x10);
        tib.StackLimit = (void *)(uintptr_t)*(u64 *)(current_fiber->blk + 0x18);
        return &tib;
    }
#endif
    tib.StackBase = entry_frame ? entry_frame : thread_base;
    tib.StackLimit = thread_limit;
    return &tib;
}

#if defined(__x86_64__)
/* RtlCaptureContext and RtlRestoreContext, as ReactOS's amd64 versions do (sdk/lib/rtl/amd64/
 * except_asm.S): capture fills the general-purpose registers, the instruction pointer (the
 * return address), the caller's stack pointer, the flags, the control words and the segments;
 * restore rebuilds a frame at the saved stack pointer and jumps to the saved instruction
 * pointer - it never returns. Every caller passes no record. Clang's naked functions take
 * single-% AT&T registers (no %%), and there is no prologue to undo.
 * The .cfi lines say where the return address is while the stack pointer is moved: the hitch log, F6 and
 * the freeze reports read a thread's stack wherever it stands, and took the flags pushed here for the
 * caller's address (a crash in the unwinder at address 0x200206, 28/12/2026). */
__attribute__((naked)) void RtlCaptureContext(CONTEXT *ctx) {
    __asm__ __volatile__(
        "pushfq\n\t"
        ".cfi_adjust_cfa_offset 8\n\t"
        "movl $0x100007, 0x30(%rdi)\n\t"   /* ContextFlags = CONTEXT_FULL */
        "movq %rax, 0x78(%rdi)\n\t"
        "movq %rcx, 0x80(%rdi)\n\t"
        "movq %rdx, 0x88(%rdi)\n\t"
        "movq %rbx, 0x90(%rdi)\n\t"
        "movq %rsi, 0xa8(%rdi)\n\t"
        "movq 0x8(%rsp), %rax\n\t"        /* the return address */
        "movq %rax, 0xf8(%rdi)\n\t"       /* Rip */
        "leaq 0x10(%rsp), %rax\n\t"       /* the caller's rsp */
        "movq %rax, 0x98(%rdi)\n\t"       /* Rsp */
        "movl (%rsp), %eax\n\t"           /* eflags (the one just pushed) */
        "movl %eax, 0x44(%rdi)\n\t"       /* EFlags */
        "stmxcsr 0x34(%rdi)\n\t"          /* MxCsr */
        "movq %rdi, 0xb0(%rdi)\n\t"       /* Rdi */
        "movq %rbp, 0xa0(%rdi)\n\t"       /* Rbp */
        "movq %r8, 0xb8(%rdi)\n\t"
        "movq %r9, 0xc0(%rdi)\n\t"
        "movq %r10, 0xc8(%rdi)\n\t"
        "movq %r11, 0xd0(%rdi)\n\t"
        "movq %r12, 0xd8(%rdi)\n\t"
        "movq %r13, 0xe0(%rdi)\n\t"
        "movq %r14, 0xe8(%rdi)\n\t"
        "movq %r15, 0xf0(%rdi)\n\t"
        "movw $0x33, 0x38(%rdi)\n\t"      /* SegCs (Linux's __USER_CS) */
        "movw $0x2b, 0x42(%rdi)\n\t"      /* SegSs (Linux's __USER_DS) */
        "addq $8, %rsp\n\t"
        ".cfi_adjust_cfa_offset -8\n\t"
        "ret\n\t"
    );
}

/* (the record parameter is ignored: every caller passes none) */
__attribute__((naked)) void RtlRestoreContext(CONTEXT *ctx, EXCEPTION_RECORD *record) {
    __asm__ __volatile__(
        "movq 0x98(%rdi), %rdx\n\t"       /* S = ctx->Rsp */
        "movq 0x88(%rdi), %rax\n\t"       /* Rdx */
        "movq %rax, -0x20(%rdx)\n\t"      /* [S-32] = Rdx */
        "movl 0x44(%rdi), %eax\n\t"       /* EFlags (zero-extended) */
        "movq %rax, -0x18(%rdx)\n\t"      /* [S-24] = EFlags */
        "movq 0xf8(%rdi), %rax\n\t"       /* Rip */
        "movq %rax, -0x10(%rdx)\n\t"      /* [S-16] = Rip */
        /* the registers (rdi is still the context) */
        "movq 0x90(%rdi), %rbx\n\t"
        "movq 0xa8(%rdi), %rsi\n\t"       /* (overwrites the record parameter) */
        "movq 0xa0(%rdi), %rbp\n\t"
        "movq 0xb8(%rdi), %r8\n\t"
        "movq 0xc0(%rdi), %r9\n\t"
        "movq 0xc8(%rdi), %r10\n\t"
        "movq 0xd0(%rdi), %r11\n\t"
        "movq 0xd8(%rdi), %r12\n\t"
        "movq 0xe0(%rdi), %r13\n\t"
        "movq 0xe8(%rdi), %r14\n\t"
        "movq 0xf0(%rdi), %r15\n\t"
        "ldmxcsr 0x34(%rdi)\n\t"
        "movq 0x78(%rdi), %rax\n\t"       /* Rax last (rax was scratch) */
        "movq 0x80(%rdi), %rcx\n\t"       /* Rcx */
        "movq 0xb0(%rdi), %rdi\n\t"       /* Rdi last (rdi was the context) */
        "movq %rdx, %rsp\n\t"             /* rsp = S */
        ".cfi_def_cfa %rsp, 0\n\t"        /* (the caller is the context's from here on: its rsp S, its Rip [S-16]) */
        ".cfi_offset %rip, -0x10\n\t"
        "subq $0x20, %rsp\n\t"            /* rsp = S-32 */
        ".cfi_adjust_cfa_offset 0x20\n\t"
        "popq %rdx\n\t"                   /* rdx = the restored Rdx */
        ".cfi_adjust_cfa_offset -8\n\t"
        "popfq\n\t"                       /* eflags = [S-24] */
        ".cfi_adjust_cfa_offset -8\n\t"
        "retq $8\n\t"                     /* rip = [S-16]; rsp = S */
    );
}
#elif !defined(__APPLE__)   /* (macOS: macos/fiber_arm64.S) */
/* (not x86-64: what can be said portably. The registers a suspended context holds cannot be
 * reached from C here, and RtlRestoreContext cannot resume one: it says so and stops, as
 * hle_rb_state.c's run_on_scratch expects a restore never to return.) */
void RtlCaptureContext(CONTEXT *ctx) {
    memset(ctx, 0, sizeof *ctx);
    ctx->ContextFlags = CONTEXT_FULL;
    ctx->Rsp = (ULONGLONG)(uintptr_t)__builtin_frame_address(0);
    ctx->Rip = (ULONGLONG)(uintptr_t)__builtin_return_address(0);
    ctx->Rdi = (ULONGLONG)(uintptr_t)ctx;   /* (the context is its first argument, as on x86-64) */
}

DECLSPEC_NORETURN void RtlRestoreContext(CONTEXT *ctx, EXCEPTION_RECORD *record) {
    (void)ctx; (void)record;
    fprintf(stderr, "RtlRestoreContext: not implemented on this architecture\n");
    abort();
}
#endif

/* The processors a thread is pinned to (hle_rb_core.c rb_pin's pin_apply). Linux has per-thread
 * CPU sets; macOS has none - its QoS classes are the lever - so there it is a no-op that
 * reports the mask it was given back, as if nothing changed. */
DWORD_PTR SetThreadAffinityMask(HANDLE thread, DWORD_PTR mask) {
#ifdef __APPLE__
    (void)thread; (void)mask;
    return (DWORD_PTR)-1;
#else
    pthread_t t;
    if (thread == PSEUDO_THREAD) t = pthread_self();   /* (GetCurrentThread: the calling thread) */
    else {
        Obj *o = obj_of(thread, H_THREAD);
        if (!o) { last_error = ERROR_INVALID_HANDLE; return 0; }
        t = o->thread;
    }
    cpu_set_t set, was;
    if (pthread_getaffinity_np(t, sizeof was, &was)) return 0;
    CPU_ZERO(&set);
    for (int i = 0; i < 64; i++) if (mask & (1ull << i)) CPU_SET(i, &set);
    if (pthread_setaffinity_np(t, sizeof set, &set)) { last_error = ERROR_INVALID_PARAMETER; return 0; }
    DWORD_PTR old = 0;
    for (int i = 0; i < 64; i++) if (CPU_ISSET(i, &was)) old |= 1ull << i;
    return old;   /* (Windows: the mask the thread had before) */
#endif
}

/* The processors the process may use (rb_pin asks before it places threads, and hle_rb_core.c
 * asks whether the process is limited at all): every online one, the process is not limited
 * here. */
BOOL GetProcessAffinityMask(HANDLE process, DWORD_PTR *process_affinity_mask, DWORD_PTR *system_affinity_mask) {
    (void)process;
    long n = sysconf(_SC_NPROCESSORS_ONLN);
    DWORD_PTR mask = 0;
    for (long i = 0; i < n && i < 64; i++) mask |= 1ull << i;
    if (process_affinity_mask) *process_affinity_mask = mask;
    if (system_affinity_mask) *system_affinity_mask = mask;
    return TRUE;
}

/* Vectored exception handlers: the handlers added, in the order they would be called (one
 * added with first=1 before the ones added after it, as Windows does). On Linux host.c's signal
 * handler hands them the writes that fault (rt_veh_fault, below) before it reports one: the
 * rollback's state map (hle_rb_state.c's sm_fault) is the one there is. Windows' own reports
 * (host.c, gpu_vk_landing.c) are not registered here. */
typedef struct VehNode {
    PVEH_FILTER fn;
    struct VehNode *next;
} VehNode;
static pthread_mutex_t veh_lock = PTHREAD_MUTEX_INITIALIZER;
static VehNode *veh_head, *veh_tail;

PVOID AddVectoredExceptionHandler(ULONG first, PVEH_FILTER handler) {
    if (!handler) return NULL;
    VehNode *node = malloc(sizeof *node);
    if (!node) return NULL;
    node->fn = handler;
    pthread_mutex_lock(&veh_lock);
    node->next = first ? veh_head : NULL;   /* (first: before the ones added after it) */
    if (first) { __atomic_store_n(&veh_head, node, __ATOMIC_RELEASE); if (!veh_tail) veh_tail = node; }   /* (the first one in an empty list is the tail too) */
    else {
        if (veh_tail) veh_tail->next = node;
        else veh_head = node;
        veh_tail = node;
    }
    pthread_mutex_unlock(&veh_lock);
    return node;
}

BOOL RemoveVectoredExceptionHandler(PVOID handle) {
    VehNode *node = handle;
    if (!node) return FALSE;
    pthread_mutex_lock(&veh_lock);
    VehNode **link = &veh_head;
    while (*link && *link != node) link = &(*link)->next;
    if (!*link) { pthread_mutex_unlock(&veh_lock); return FALSE; }
    *link = (*link)->next;
    VehNode *last = NULL;
    for (VehNode *v = veh_head; v; v = v->next) last = v;
    veh_tail = last;
    pthread_mutex_unlock(&veh_lock);
    free(node);
    return TRUE;
}

#ifndef __APPLE__
/* (from host.c's fault handler) A write to `address` faulted at `pc`: 1 if a handler took it (the
 * write goes again), 0 if none did - a real crash, reported as ever. It runs inside the signal, on
 * the thread that wrote, so nothing here locks or allocates (the list is only ever added to while
 * the game runs), and a handler may only take a lock that no thread holds while it writes guest
 * memory: sm_fault's sm_lock is one. errno and the last error are the interrupted code's. */
int rt_veh_fault(void *address, u64 pc, u64 sp) {
    VehNode *v = __atomic_load_n(&veh_head, __ATOMIC_ACQUIRE);
    if (!v) return 0;
    int e = errno, took = 0;
    DWORD le = last_error;
    CONTEXT cx;   /* (where it was, to read: nothing is put back from it) */
    memset(&cx, 0, sizeof cx);
    cx.ContextFlags = CONTEXT_CONTROL;
    cx.Rip = pc;
    cx.Rsp = sp;
    EXCEPTION_RECORD rec;
    memset(&rec, 0, sizeof rec);
    rec.ExceptionCode = EXCEPTION_ACCESS_VIOLATION;
    rec.ExceptionAddress = (void *)(uintptr_t)pc;
    rec.NumberParameters = 2;
    rec.ExceptionInformation[0] = 1;   /* (a write) */
    rec.ExceptionInformation[1] = (ULONG_PTR)address;
    EXCEPTION_POINTERS ep = {&rec, &cx};
    for (; v && !took; v = v->next) took = v->fn(&ep) == EXCEPTION_CONTINUE_EXECUTION;
    errno = e;
    last_error = le;
    return took;
}
#endif

/* No window system here: the message goes to stderr (hle_env.c's error dialog, hle_rb_core.c's
 * net_gone_box, host.c's fatal reports) and answers OK. */
int MessageBoxA(HWND owner, LPCSTR text, LPCSTR caption, UINT type) {
    (void)owner; (void)type;
    if (caption && caption[0]) fprintf(stderr, "%s: %s\n", caption, text ? text : "");
    else if (text) fprintf(stderr, "%s\n", text);
    return IDOK;
}

/* One UTF-16 string as UTF-8 (a pair of halves for one code point above the BMP; a lone half
 * is '?'), NUL-terminated, truncated at cap. */
static size_t utf16_to_utf8(const WCHAR *s, char *out, size_t cap) {
    size_t n = 0;
    if (cap) out[0] = 0;
    for (; *s && n + 4 < cap; ) {
        u32 u = *s++;
        if (u >= 0xD800 && u < 0xDC00 && *s >= 0xDC00 && *s <= 0xDFFF) u = 0x10000 + ((u - 0xD800) << 10) + (*s++ - 0xDC00);
        else if (u >= 0xD800 && u < 0xE000) u = '?';
        if (u < 0x80) out[n++] = (char)u;
        else if (u < 0x800) { out[n++] = (char)(0xC0 | (u >> 6)); out[n++] = (char)(0x80 | (u & 0x3F)); }
        else if (u < 0x10000) { out[n++] = (char)(0xE0 | (u >> 12)); out[n++] = (char)(0x80 | ((u >> 6) & 0x3F)); out[n++] = (char)(0x80 | (u & 0x3F)); }
        else { out[n++] = (char)(0xF0 | (u >> 18)); out[n++] = (char)(0x80 | ((u >> 12) & 0x3F)); out[n++] = (char)(0x80 | ((u >> 6) & 0x3F)); out[n++] = (char)(0x80 | (u & 0x3F)); }
    }
    if (cap) out[n] = 0;
    return n;
}

int MessageBoxW(HWND owner, PCWSTR text, PCWSTR caption, UINT type) {
    (void)owner; (void)type;
    char c[512], t[2048];
    utf16_to_utf8(caption ? caption : L"", c, sizeof c);
    utf16_to_utf8(text ? text : L"", t, sizeof t);
    if (c[0]) fprintf(stderr, "%s: %s\n", c, t);
    else fprintf(stderr, "%s\n", t);
    return IDOK;
}
