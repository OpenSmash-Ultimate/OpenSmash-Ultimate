/* SSBU_ZSTD_NATIVE=1 (default off): the game's zstd block decoder run as native code.
 *
 * The game decompresses data.arc with zstd v1.3.5 (pinned on SSBU Arena, 13.0.4, by the DCtx offsets only 1.3.5 has:
 * litBuffer +0x71d0, entropy.rep +0x703c, litEntropy +0x70a8, litPtr +0x7118, litSize +0x7138, sizeof 0x271f0; the
 * literal wildcopy pad is 8 bytes). 13.0.5 has the same decoder, word for word but for the page offsets of its table
 * references, 0x5b0 later: ZSTD_decompressBlock_internal(dctx, dst, dstCapacity, src, srcSize, frame) at
 * main+0x39a1b30, and zstd 1.3.5's three default FSE tables (LL, OF, ML) in main's read-only data, once each. Its call
 * tree (literals: raw / RLE / 4-stream Huffman, the FSE / Huffman table builders, the sequences) is most of the CPU of
 * the game's file loading thread at a match load and the decompression part of the boot.
 *
 * The hook replaces that ONE function with the same function of zstd 1.3.5 compiled natively (runtime/zstd135, BSD
 * licence, its .c files renamed .inc, unchanged but for one marked line: see ZSTDN_DEFAULT_DTABLE). Why this level:
 *  - all its state is the game's DCtx in guest memory (no host state between calls): a rollback state taken or put
 *    back between two calls has the decoder with it, as before;
 *  - it allocates nothing (the stream level above it may allocate through the DCtx's customMem: that stays lifted);
 *  - it is a pure function of (DCtx, src) -> (DCtx, dst bytes, return value), so the CHECK mode below can run both on
 *    one snapshot and compare every byte.
 * Rollback: this runtime learns which guest pages changed from the system's write watch and, in a fight, from the
 * write faults of the fight's state map (hle_rb_state.c), both of which see a native write as they see a lifted one:
 * nothing to mark. In the predefined FSE mode zstd stores a pointer to its static default table in the DCtx: the
 * native code stores the address of the game's own copy instead, so the DCtx bytes are the lifted code's.
 *
 * Installed at start (host.c, before nninitStartup) only if the function's first 8 words and 8 words at +0x64 hash
 * to those of 13.0.5's decoder (a hash: CONTRIBUTING.md rule 1, no game words here) and the three tables in main are
 * byte for byte zstd 1.3.5's own (zstd135's, below). SSBU_ZSTD_CHECK=1 (test): every call runs the lifted function
 * and the native one on the same snapshot of the DCtx + destination window and compares the return value and every
 * byte; a mismatch is logged and the lifted result is kept. A "[zstd]" line every 4096 calls counts them.
 *
 * zstd is (c) Yann Collet, Facebook, Inc., BSD licence (runtime/zstd135/LICENSE; the files keep their headers). */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#else
#include <time.h>
#endif
#include "host.h"

/* ---------------------------------------------------------------- zstd 1.3.5, decompression side only, one unit */
static const void *zstdn_guest_table(const void *t);
#define ZSTDN_DEFAULT_DTABLE(t) ((const ZSTD_seqSymbol *)zstdn_guest_table(t))
#define ZSTD_STATIC_LINKING_ONLY
#define XXH_NAMESPACE ZSTDN_
#define DYNAMIC_BMI2 0   /* the game's code has no BMI2 variant; the DCtx's bmi2 field is 0 anyway */
#if defined(__clang__)
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wunused-function"
#pragma clang diagnostic ignored "-Wunused-parameter"
#pragma clang diagnostic ignored "-Wsign-compare"
#pragma clang diagnostic ignored "-Wimplicit-fallthrough"
#endif
#include "zstd135/error_private.inc"
#include "zstd135/entropy_common.inc"
#include "zstd135/fse_decompress.inc"
#include "zstd135/zstd_common.inc"
#include "zstd135/xxhash.inc"
#include "zstd135/huf_decompress.inc"
#include "zstd135/zstd_decompress.inc"
#if defined(__clang__)
#pragma clang diagnostic pop
#endif

/* ---------------------------------------------------------------- the hook */
#define ZN_FN_OFF 0x39a1b30ull                   /* ZSTD_decompressBlock_internal in 13.0.5's main */
#define ZN_SIG 0x4c6346cffb24ddccull             /* FNV-1a 64 of its first 8 words and the 8 at +0x64 */
#define ZN_DCTX_SIZE 0x271f0ull                  /* sizeof(ZSTD_DCtx) of 1.3.5 */
#define ZN_DST_REACH (ZSTD_BLOCKSIZE_MAX + 64)   /* a block writes at most 128 KB (+ the 8-byte wildcopy) from dst */
#define ZN_CHECK_WIN 0x40000ull                  /* CHECK: destination window snapshot (twice the reach: a write past it shows) */
static const u64 ZN_TABLES[3] = {0x4ad94d8ull, 0x4ad97e0ull, 0x4ad98e8ull};   /* LL / OF / ML default tables, main offsets */

static u64 g_zn_guest_tab[3];
static const void *zstdn_guest_table(const void *t) {
    if (t == LL_defaultDTable && g_zn_guest_tab[0]) return (const void *)(uintptr_t)g_zn_guest_tab[0];
    if (t == OF_defaultDTable && g_zn_guest_tab[1]) return (const void *)(uintptr_t)g_zn_guest_tab[1];
    if (t == ML_defaultDTable && g_zn_guest_tab[2]) return (const void *)(uintptr_t)g_zn_guest_tab[2];
    return t;
}
static u64 g_zn_orig;
static int g_zn_check;
static volatile int64_t g_zn_calls, g_zn_out, g_zn_ns, g_zn_err;
static volatile int64_t g_zc_bytes, g_zc_mism, g_zc_past, g_zc_lifted_ns;

static int64_t zn_now(void) {
#ifdef _WIN32
    static LARGE_INTEGER f;
    LARGE_INTEGER t;
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t);
    return (int64_t)((double)t.QuadPart * 1e9 / (double)f.QuadPart);
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000 + ts.tv_nsec;
#endif
}
#define ZN_ADD(v, n) __atomic_add_fetch(&(v), (int64_t)(n), __ATOMIC_RELAXED)

static void zn_report(int64_t k) {
    fprintf(stderr, "[zstd] native: %lld block calls, %.1f MB out, %lld errors, native %.1f ms", (long long)k, (double)g_zn_out / 1048576.0,
            (long long)g_zn_err, (double)g_zn_ns / 1e6);
    if (g_zn_check)
        fprintf(stderr, "; CHECK: %.1f MB compared, %lld MISMATCHES, %lld writes past the reach, lifted %.1f ms", (double)g_zc_bytes / 1048576.0,
                (long long)g_zc_mism, (long long)g_zc_past, (double)g_zc_lifted_ns / 1e6);
    fprintf(stderr, "\n");
}
static size_t zn_native(u64 dctx, u64 dst, u64 cap, u64 src, u64 n, u64 frame) {
    return ZSTD_decompressBlock_internal((ZSTD_DCtx *)RT_HOST(dctx), dst ? RT_HOST(dst) : NULL, (size_t)cap, RT_HOST(src), (size_t)n, (int)frame);
}
/* (store marks, rt_marks.h: what the native decoder may have written, after it) */
static void zn_wrote(u64 dctx, u64 dst, u64 bytes) { rt_wrote(dctx, ZN_DCTX_SIZE); if (dst) rt_wrote(dst, bytes); }
static void zn_count(size_t r, int64_t t0) {
    ZN_ADD(g_zn_ns, zn_now() - t0);
    if (ZSTD_isError(r)) ZN_ADD(g_zn_err, 1); else ZN_ADD(g_zn_out, r);
    int64_t k = ZN_ADD(g_zn_calls, 1);
    if ((k & 4095) == 0) zn_report(k);
}
static void zn_diff_log(const char *what, const u8 *a, const u8 *b, u64 n, u64 base) {
    u64 first = n, last = 0, cnt = 0;
    for (u64 i = 0; i < n; i++) if (a[i] != b[i]) { if (first == n) first = i; last = i; cnt++; }
    if (!cnt) return;
    fprintf(stderr, "[zstd] CHECK MISMATCH in %s %llx: %llu bytes differ, offsets 0x%llx..0x%llx (lifted %02x native %02x at the first)\n", what,
            (unsigned long long)base, (unsigned long long)cnt, (unsigned long long)first, (unsigned long long)last, a[first], b[first]);
}
static void zn_check(Cpu *c, u64 dctx, u64 dst, u64 cap, u64 src, u64 n, u64 frame) {
    u64 win = dst ? (cap < ZN_CHECK_WIN ? cap : ZN_CHECK_WIN) : 0, reach = cap < ZN_DST_REACH ? cap : ZN_DST_REACH;
    u8 *s0 = (u8 *)malloc((size_t)(2 * (ZN_DCTX_SIZE + win)));
    if (!s0) { rt_call(c, g_zn_orig); return; }
    u8 *sl = s0 + ZN_DCTX_SIZE + win;
    u8 *pd = (u8 *)RT_HOST(dctx), *pw = dst ? (u8 *)RT_HOST(dst) : NULL;
    memcpy(s0, pd, (size_t)ZN_DCTX_SIZE); if (win) memcpy(s0 + ZN_DCTX_SIZE, pw, (size_t)win);
    int64_t t0 = zn_now();
    rt_call(c, g_zn_orig);                                                                              /* 1. the lifted decoder */
    ZN_ADD(g_zc_lifted_ns, zn_now() - t0);
    u64 rl = c->x[0];
    memcpy(sl, pd, (size_t)ZN_DCTX_SIZE); if (win) memcpy(sl + ZN_DCTX_SIZE, pw, (size_t)win);
    memcpy(pd, s0, (size_t)ZN_DCTX_SIZE); if (win) memcpy(pw, s0 + ZN_DCTX_SIZE, (size_t)win);          /* 2. back to the snapshot */
    t0 = zn_now();
    size_t rn = zn_native(dctx, dst, cap, src, n, frame);                                               /* 3. the native decoder */
    ZN_ADD(g_zc_bytes, ZN_DCTX_SIZE + win);
    int bad = rn != rl || memcmp(sl, pd, (size_t)ZN_DCTX_SIZE) || (win && memcmp(sl + ZN_DCTX_SIZE, pw, (size_t)win));
    if (win > reach && memcmp(s0 + ZN_DCTX_SIZE + reach, pw + reach, (size_t)(win - reach))) {
        if (ZN_ADD(g_zc_past, 1) <= 10)
            fprintf(stderr, "[zstd] CHECK: the native decoder wrote past the block's reach (dst %llx cap %llu)\n", (unsigned long long)dst, (unsigned long long)cap);
    }
    if (bad) {
        if (ZN_ADD(g_zc_mism, 1) <= 40) {
            fprintf(stderr, "[zstd] CHECK MISMATCH: return lifted %llx native %llx, src %llu bytes, cap %llu, frame %d\n", (unsigned long long)rl,
                    (unsigned long long)rn, (unsigned long long)n, (unsigned long long)cap, (int)frame);
            zn_diff_log("DCtx", sl, pd, ZN_DCTX_SIZE, dctx);
            if (win) zn_diff_log("dst", sl + ZN_DCTX_SIZE, pw, win, dst);
        }
        memcpy(pd, sl, (size_t)ZN_DCTX_SIZE); if (win) memcpy(pw, sl + ZN_DCTX_SIZE, (size_t)win);      /* keep the lifted result */
        rn = (size_t)rl;
    }
    zn_wrote(dctx, dst, win > reach ? win : reach);
    free(s0);
    c->x[0] = rn;
    zn_count(rn, t0);
}
static void zn_hook(Cpu *c) {
    u64 dctx = c->x[0], dst = c->x[1], cap = c->x[2], src = c->x[3], n = c->x[4], frame = c->x[5];
    if (g_zn_check) { zn_check(c, dctx, dst, cap, src, n, frame); return; }
    int64_t t0 = zn_now();
    size_t r = zn_native(dctx, dst, cap, src, n, frame);
    zn_wrote(dctx, dst, cap < ZN_DST_REACH ? cap : ZN_DST_REACH);
    c->x[0] = r;
    zn_count(r, t0);
}

static u64 zn_fnv(u64 h, const u8 *p, size_t n) {
    for (size_t i = 0; i < n; i++) h = (h ^ p[i]) * 0x100000001b3ull;
    return h;
}
void zstd_native_install(void) {
    static int done;
    if (done) return;
    done = 1;
    const char *e = getenv("SSBU_ZSTD_NATIVE");
    if (!e || atoi(e) != 1) return;
    if (RT_MEMBASE) { fprintf(stderr, "[zstd] SSBU_ZSTD_NATIVE: the DCtx's pointers are guest addresses, not this system's: off\n"); return; }
    u64 base = rt_module_main.base, fn = base + ZN_FN_OFF;
    if (rt_module_main.text_size <= ZN_FN_OFF + 0x100) { fprintf(stderr, "[zstd] SSBU_ZSTD_NATIVE: main is too small: off\n"); return; }
    u64 h = zn_fnv(0xcbf29ce484222325ull, (const u8 *)RT_HOST(fn), 32);
    h = zn_fnv(h, (const u8 *)RT_HOST(fn + 0x64), 32);
    if (h != ZN_SIG) { fprintf(stderr, "[zstd] SSBU_ZSTD_NATIVE: not 13.0.5's zstd 1.3.5 block decoder at %llx: off\n", (unsigned long long)fn); return; }
    const void *ours[3] = {LL_defaultDTable, OF_defaultDTable, ML_defaultDTable};
    const size_t tsz[3] = {sizeof LL_defaultDTable, sizeof OF_defaultDTable, sizeof ML_defaultDTable};
    for (int i = 0; i < 3; i++)
        if (memcmp(RT_HOST(base + ZN_TABLES[i]), ours[i], tsz[i])) {
            fprintf(stderr, "[zstd] SSBU_ZSTD_NATIVE: main's default table %d is not zstd 1.3.5's: off\n", i);
            return;
        }
    for (int i = 0; i < 3; i++) g_zn_guest_tab[i] = (u64)(uintptr_t)RT_HOST(base + ZN_TABLES[i]);
    const char *ck = getenv("SSBU_ZSTD_CHECK");
    g_zn_check = ck && atoi(ck) == 1;
    g_zn_orig = rt_hook_function(fn, rt_native(zn_hook, "zstd 1.3.5 block decoder (native, SSBU_ZSTD_NATIVE)"));
    if (!g_zn_orig) { fprintf(stderr, "[zstd] SSBU_ZSTD_NATIVE: the hook could not be placed: off\n"); return; }
    fprintf(stderr, "[zstd] SSBU_ZSTD_NATIVE: the zstd block decoder main+%#llx runs as native zstd 1.3.5 code%s\n", (unsigned long long)ZN_FN_OFF,
            g_zn_check ? " (SSBU_ZSTD_CHECK=1: every call also runs the lifted decoder on the same snapshot and compares)" : "");
}
