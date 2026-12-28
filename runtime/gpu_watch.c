/* The write watch's stamps (gpu_watch.h): shared by the back end behind gpu_backend.h and by
 * rollback's savestates. Moved here from gpu_d3d11.c unchanged, so a second back end has them.
 * (macOS: macos/gpu_metal.m keeps its own; this file is left out of the Mac program.) */
#ifndef __APPLE__
#include <stdio.h>
#include <stdlib.h>

#include "gpu_watch.h"
#include "kernel_watch.h"   /* (kernel_write_watch) */

WatchChunk *watch_chunks[ALIAS_SIZE / (WATCH_CHUNK * 0x1000ull)];
u64 watch_clock;

static void watch_take_locked(u64 lo, u64 hi);
/* (rollback netplay, SSBU_RB: hle_rb_state.c's savestates ask too, from the game's main thread, so
 * one at a time: watch_rb_take and the others below) */
static SRWLOCK watch_lock = SRWLOCK_INIT;
void watch_take(u64 lo, u64 hi) {
    AcquireSRWLockExclusive(&watch_lock);
    watch_take_locked(lo, hi);
    ReleaseSRWLockExclusive(&watch_lock);
}
double watch_prof_ms[2][2]; long long watch_prof_n[2][3]; static int watch_who;   /* [0] the renderer's questions, [1] the savestates' */   /* (a test's profile: asking, resetting; calls, resets, pages reset) */
#ifdef __linux__
/* A question costs a system call (3.5 us with the pages of a texture), and a fight's picture asks some 280, mostly about textures
 * nobody writes. In a rollback fight the state map keeps every page not being written read-only (hle_rb_state.c, the cold pages):
 * a range asked about while all of it was cold, no page of which has left the cold set since, has no news - not asked again.
 * SSBU_WATCH_COLD=0: always asked; =2: asked all the same, and news found in one that would have been left out is counted. */
u64 rb_cold_key(u64 lo, u64 hi);
int rb_cold_all(u64 lo, u64 hi);
static struct { u64 lo, hi, key; } cold_asked[4096];
long long watch_cold_left, watch_cold_missed;
static int watch_cold = -1;
static int cold_slot(u64 lo, u64 hi) { return (int)(((lo >> 12) * 0x9E3779B97F4A7C15ull ^ (hi >> 12) * 0xC2B2AE3D27D4EB4Full) >> 52); }
static void watch_ask_locked(u64 lo, u64 hi);
static void watch_take_locked(u64 lo, u64 hi) {
    if (watch_cold < 0) { const char *e = getenv("SSBU_WATCH_COLD"); watch_cold = e && *e ? atoi(e) : 1; }
    u64 key = watch_cold ? rb_cold_key(lo, hi) : 0;
    if (!key) { watch_ask_locked(lo, hi); return; }
    int k = cold_slot(lo, hi), known = cold_asked[k].lo == lo && cold_asked[k].hi == hi && cold_asked[k].key == key;
    if (known) {
        watch_cold_left++;
        if (watch_cold != 2) return;
        u64 before = watch_clock;
        watch_ask_locked(lo, hi);
        if (watch_clock != before && rb_cold_key(lo, hi) == key && !watch_cold_missed++)
            fprintf(stderr, "[gpu] the write watch: news MISSED in %llx..%llx, all of it cold\n", (unsigned long long)lo, (unsigned long long)hi);
        return;
    }
    int cold = rb_cold_all(lo, hi);   /* (after the key, before the question) */
    watch_ask_locked(lo, hi);
    if (cold) { cold_asked[k].lo = lo; cold_asked[k].hi = hi; cold_asked[k].key = key; }
}
static void watch_ask_locked(u64 lo, u64 hi) {
#else
static void watch_take_locked(u64 lo, u64 hi) {
#endif
    static void *pages[65536];   /* (256 MB: the largest range asked about, in one call) */
    void *first;
    ULONG_PTR count = 1;
    ULONG granularity;
    u64 t0 = rt_now_ns();
    watch_prof_n[watch_who][0]++;
    /* (asking is cheap, resetting is not - even where nothing was written: so ask first) */
    UINT q = kernel_write_watch(WATCH_RENDERER, 0, (void *)lo, hi - lo, &first, &count, &granularity);
    watch_prof_ms[watch_who][0] += (double)(rt_now_ns() - t0) / 1e6;
    if (q != 0 || !count) return;
    for (u64 at = (u64)first; at < hi;) {
        count = 65536;
        u64 t1 = rt_now_ns();
        UINT r = kernel_write_watch(WATCH_RENDERER, WRITE_WATCH_FLAG_RESET, (void *)at, hi - at, pages, &count, &granularity);
        watch_prof_ms[watch_who][1] += (double)(rt_now_ns() - t1) / 1e6; watch_prof_n[watch_who][1]++; watch_prof_n[watch_who][2] += count;
        if (r != 0 || !count) return;
        u64 stamp = ++watch_clock;
        for (ULONG_PTR k = 0; k < count; k++) {
            u64 p = ((u64)pages[k] - ALIAS_BASE) >> 12;
            WatchChunk **c = &watch_chunks[p / WATCH_CHUNK];
            if (!*c && !(*c = calloc(1, sizeof **c))) continue;
            (*c)->page[p % WATCH_CHUNK] = (*c)->newest = stamp;
        }
        if (count < 65536) return;
        at = (u64)pages[count - 1] + 0x1000;
    }
}

void watch_stamp(const void *p, u64 n) {
    u64 lo = (u64)(uintptr_t)p, hi = lo + n;
    if (!n || hi <= ALIAS_BASE || lo >= ALIAS_BASE + ALIAS_SIZE) return;
    if (lo < ALIAS_BASE) lo = ALIAS_BASE;
    if (hi > ALIAS_BASE + ALIAS_SIZE) hi = ALIAS_BASE + ALIAS_SIZE;
    AcquireSRWLockExclusive(&watch_lock);
    u64 stamp = watch_clock + 1;   /* (the pages first, then the clock: one who reads the clock before looking sees them) */
    for (u64 pg = (lo - ALIAS_BASE) >> 12; pg <= (hi - 1 - ALIAS_BASE) >> 12; pg++) {
        WatchChunk **c = &watch_chunks[pg / WATCH_CHUNK];
        if (!*c && !(*c = calloc(1, sizeof **c))) continue;
        __atomic_store_n(&(*c)->page[pg % WATCH_CHUNK], stamp, __ATOMIC_RELAXED);
        __atomic_store_n(&(*c)->newest, stamp, __ATOMIC_RELAXED);
    }
    __atomic_store_n(&watch_clock, stamp, __ATOMIC_RELEASE);
    ReleaseSRWLockExclusive(&watch_lock);
}

/* (rollback netplay, SSBU_RB) The savestate's own questions about the alias area, through the same
 * stamps, so the textures' news stays theirs: take the news for [lo, hi) and say the clock; the
 * first page in [p, hi) stamped after `seen`. */
u64 watch_rb_take(u64 lo, u64 hi) {
    AcquireSRWLockExclusive(&watch_lock);
    watch_who = 1;
    watch_take_locked(lo, hi);
    watch_who = 0;
    u64 now = watch_clock;
    ReleaseSRWLockExclusive(&watch_lock);
    return now;
}
u64 watch_rb_next(u64 p, u64 hi, u64 seen) { return watch_next(p, hi, seen); }
/* (SSBU_RB_STAMPS=3) The same, its ranges asked on several threads at once: watch_rb_begin takes
 * the lock and the stamp, then watch_rb_scan from any thread (ranges whole watch chunks apart,
 * pages: room for 65536), then watch_rb_end. */
u64 watch_rb_begin(void) { AcquireSRWLockExclusive(&watch_lock); return ++watch_clock; }
void watch_rb_end(void) { ReleaseSRWLockExclusive(&watch_lock); }
/* (the savestates' state map, a load) The pages of [lo, hi) written since their bits were last reset,
 * asked without resetting them (their news stays for whoever takes it): a bit each set in `bits`, a
 * bit per page of the alias area. */
void watch_rb_dirty(u64 lo, u64 hi, u64 *bits) {
    static void *pages[65536];
    AcquireSRWLockExclusive(&watch_lock);
    for (u64 at = lo; at < hi;) {
        ULONG_PTR count = 65536;
        ULONG granularity;
        u64 t0 = rt_now_ns();
        UINT r = kernel_write_watch(WATCH_RENDERER, 0, (void *)at, hi - at, pages, &count, &granularity);
        watch_prof_ms[1][0] += (double)(rt_now_ns() - t0) / 1e6; watch_prof_n[1][0]++;
        if (r != 0 || !count) break;
        for (ULONG_PTR k = 0; k < count; k++) {
            u64 p = ((u64)pages[k] - ALIAS_BASE) >> 12;
            bits[p >> 6] |= 1ull << (p & 63);
        }
        if (count < 65536) break;
        at = (u64)pages[count - 1] + 0x1000;
    }
    ReleaseSRWLockExclusive(&watch_lock);
}
/* (hle_rb_state.c, a load's questions on several threads at once) watch_rb_dirty without the lock, which the caller
 * holds (watch_rb_begin .. watch_rb_end) for all of them: `bits` set with atomic ORs (two ranges may share a word),
 * `pages` the calling thread's own room for 65536. */
void watch_rb_dirty_scan(u64 lo, u64 hi, u64 *bits, void **pages) {
    for (u64 at = lo; at < hi;) {
        ULONG_PTR count = 65536;
        ULONG granularity;
        if (kernel_write_watch(WATCH_RENDERER, 0, (void *)at, hi - at, pages, &count, &granularity) != 0 || !count) return;
        for (ULONG_PTR k = 0; k < count; k++) {
            u64 p = ((u64)pages[k] - ALIAS_BASE) >> 12;
            __atomic_fetch_or(&bits[p >> 6], 1ull << (p & 63), __ATOMIC_RELAXED);
        }
        if (count < 65536) return;
        at = (u64)pages[count - 1] + 0x1000;
    }
}
/* (hle_rb_state.c, SSBU_RB_SM_PAR) The stamp chunks of [lo, hi) made now, on one thread, before watch_rb_scan
 * stamps ranges that may share one on several. */
void watch_rb_prepare(u64 lo, u64 hi) {
    for (u64 p = (lo - ALIAS_BASE) >> 12; p < (hi - ALIAS_BASE + 0xFFF) >> 12; p = (p / WATCH_CHUNK + 1) * WATCH_CHUNK) {
        WatchChunk **c = &watch_chunks[p / WATCH_CHUNK];
        if (!*c) *c = calloc(1, sizeof **c);
    }
}
void watch_rb_scan(u64 lo, u64 hi, u64 stamp, void **pages) {
    void *first;
    ULONG_PTR count = 1;
    ULONG granularity;
    if (kernel_write_watch(WATCH_RENDERER, 0, (void *)lo, hi - lo, &first, &count, &granularity) != 0 || !count) return;
    for (u64 at = (u64)first; at < hi;) {
        count = 65536;
        if (kernel_write_watch(WATCH_RENDERER, WRITE_WATCH_FLAG_RESET, (void *)at, hi - at, pages, &count, &granularity) != 0 || !count) return;
        for (ULONG_PTR k = 0; k < count; k++) {
            u64 p = ((u64)pages[k] - ALIAS_BASE) >> 12;
            WatchChunk **c = &watch_chunks[p / WATCH_CHUNK];
            if (!*c && !(*c = calloc(1, sizeof **c))) continue;
            (*c)->page[p % WATCH_CHUNK] = (*c)->newest = stamp;
        }
        if (count < 65536) return;
        at = (u64)pages[count - 1] + 0x1000;
    }
}
#endif
