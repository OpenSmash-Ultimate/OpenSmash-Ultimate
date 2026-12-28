/* Where the game's skinned models get their bones, for drawing the pictures between two logic frames from the game's own poses
 * (as Super Odyssey's recomp does with nn::g3d's skeletons). gpu_motion.c hands over the palettes it reads.
 *
 * A fighter's bone palette, as the skinning launches read it, is written by memcpy called from main + 0x381df20 (13.0.5), on the
 * render worker threads (main + 0x3816730 < main + 0x35a4400). That function takes a render model (x0): when its byte at +0x128 is
 * set (a new pose), it maps the GPU buffer at +0x140 (vtable +0x10), writes the u32 count at the staging buffer +0x130, then
 * copies count * 128 bytes from staging + 0x10 to the GPU buffer + 0x10, and unmaps it (vtable +0x18). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "host.h"
#if defined(__APPLE__)
#include <mach/mach.h>
#include <mach/mach_vm.h>
#elif !defined(_WIN32)
#include <sys/uio.h>   /* (process_vm_readv: safe_read) */
#include <unistd.h>
#endif

/* ---- the skeleton behind a palette (2026-12-04) ----------------------------------------------------
 * main + 0x3818ed0 (13.0.5), on the game's main thread at each logic frame, fills a model's bone staging buffer (the one
 * main + 0x381df20 copies to the GPU): its u32 count at +0, then from +0x10 count skinning matrices M = A * B and count
 * normal matrices (A with its axes made unit length) * B, each a 4x4 by columns (64 bytes), where for bone i
 *   A = the bone's world matrix   at skeleton + 0x18 -> [i * 64]
 *   B = its inverse bind matrix   at skeleton + 0xc0 -> [i * 64]
 *   count = (skeleton + 0xb0 - skeleton + 0xa8) / 64 (at most 511),
 * the skeleton being the model's shared pointer at +0x678 (its count block at +0x680) of the object at x1 + 8.
 * The pictures between two logic frames blend A, about each bone's own joint, and are put back through B. */
static int guest_ok(u64 g, u64 n) {
    if (!((g >= HEAP_BASE && g + n <= HEAP_BASE + HEAP_LIMIT) || (g >= ALIAS_BASE && g + n <= ALIAS_BASE + ALIAS_SIZE))) return 0;
    MEMORY_BASIC_INFORMATION mi;
    u8 *h = (u8 *)G2H(g);
    return VirtualQuery(h, &mi, sizeof mi) && mi.State == MEM_COMMIT && !(mi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) &&
           h + n <= (u8 *)mi.BaseAddress + mi.RegionSize;
}
static void mat_mul(const float *a, const float *b, float *m) {   /* (4x4 by columns: m = a * b) */
    for (int j = 0; j < 4; j++)
        for (int r = 0; r < 4; r++) m[j * 4 + r] = a[r] * b[j * 4] + a[4 + r] * b[j * 4 + 1] + a[8 + r] * b[j * 4 + 2] + a[12 + r] * b[j * 4 + 3];
}
/* (the game's memory read so that a page it lets go of in the middle - a load maps and unmaps memory as it goes - is a
 * failed read here, not a crash: the finder's thread read a page the game had decommitted 64 ms before, 2026-12-04) */
static int safe_read(u64 guest, void *dst, size_t n) {
#if defined(_WIN32)
    SIZE_T got = 0;
    return ReadProcessMemory(GetCurrentProcess(), G2H(guest), dst, n, &got) && got == n;
#elif defined(__APPLE__)
    mach_vm_size_t got = 0;
    return mach_vm_read_overwrite(mach_task_self(), (mach_vm_address_t)(uintptr_t)G2H(guest), n, (mach_vm_address_t)(uintptr_t)dst,
                                  &got) == KERN_SUCCESS && got == n;
#else
    struct iovec local = {dst, n}, remote = {G2H(guest), n};
    return process_vm_readv(getpid(), &local, 1, &remote, 1, 0) == (ssize_t)n;
#endif
}
/* ==== The game's own skeletons, for the pictures between two logic frames (2026-12-04) ==================================
 * A skinned model's palette, as its skinning launches read it, is what main + 0x3818ed0 made of its nu::Skeleton at a
 * logic frame: count at word 0, then from word 4 count matrices M_i = A_i * B_i and count normal matrices
 * N_i = unit(A_i) * B_i (4x4, by columns; A_i the bone's world matrix, B_i its inverse bind matrix, unit(): the rotation
 * columns made unit length) - checked against the skeleton: all 31 bones of a model to 1e-7.
 *
 * B never changes, so from any palette A_i = M_i * inverse(B_i): the bone's world matrix - its joint's place and its turn
 * - as the game had it. A picture between two logic frames is drawn with each A_i taken f of the way from the palette
 * before to the newest (its rotation the shorter way round, its scale and joint's place straight), then M and N made
 * again as the game makes them. Every bone at once, every one about its own joint, nothing guessed: what Super
 * Odyssey's recomp does with nn::g3d's world matrices. (Until now the palette's M was blended as it is: M's translation
 * is not the joint, so turned as a pose limbs flew off, and blended word by word they shrank on fast turns.)
 *
 * Each model's B is the game's: found once by looking for its nu::Skeleton (the fields above) on a thread of its own, and
 * kept (a set of B for each skeleton found, by its bones' count); a palette takes the set with which every bone it is
 * checked on comes out a rotation, a scale and a place (a wrong set gives matrices no rotation makes). Until its set is
 * found, a model is drawn as before. SSBU_MOTION_GAME_SKEL=0: never (as before). */
typedef struct BSet { u32 count; float *b, *bind; i16 *parent; } BSet;   /* (parent: each bone's, -1 the root; NULL not known) */
enum { BSETS = 4096 };   /* (full, no fighter's set is ever added after and its models are drawn the old way: 96, then 512 - 495 of them taken - were too few) */
static BSet *bsets[BSETS];
static volatile LONG nbsets;
static int gskel_on(void) { static int v = -1; if (v < 0) { const char *e = getenv("SSBU_MOTION_GAME_SKEL"); v = !(e && *e == '0'); } return v; }

static int inv_affine(const float *m, float *o) {   /* (4x4 by columns, its last row 0 0 0 1) */
    float a = m[0], b = m[4], c = m[8], d = m[1], e = m[5], f = m[9], g = m[2], h = m[6], i = m[10];
    float A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
    float det = a * A + b * B + c * C;
    if (!(fabsf(det) > 1e-12f) || !isfinite(det)) return 0;
    float r = 1 / det;
    float n[9] = {A * r, -(b * i - c * h) * r, (b * f - c * e) * r,
                  B * r, (a * i - c * g) * r, -(a * f - c * d) * r,
                  C * r, -(a * h - b * g) * r, (a * e - b * d) * r};   /* (row-major inverse of [[a b c][d e f][g h i]]) */
    /* by columns: column j of the inverse is (n[0*3+j], n[1*3+j], n[2*3+j]) */
    for (int j = 0; j < 3; j++) { o[j * 4] = n[j]; o[j * 4 + 1] = n[3 + j]; o[j * 4 + 2] = n[6 + j]; o[j * 4 + 3] = 0; }
    for (int r2 = 0; r2 < 3; r2++) o[12 + r2] = -(o[r2] * m[12] + o[4 + r2] * m[13] + o[8 + r2] * m[14]);
    o[15] = 1;
    return 1;
}
static int is_affine(const float *m) { return fabsf(m[3]) < 1e-4f && fabsf(m[7]) < 1e-4f && fabsf(m[11]) < 1e-4f && fabsf(m[15] - 1) < 1e-4f; }
/* (A's rotation columns at right angles, of a size a bone has: a world matrix, not numbers made with another B) */
static int rigid(const float *a) {
    float l[3];
    for (int c = 0; c < 3; c++) {
        l[c] = sqrtf(a[c * 4] * a[c * 4] + a[c * 4 + 1] * a[c * 4 + 1] + a[c * 4 + 2] * a[c * 4 + 2]);
        if (!(l[c] > 1e-3f && l[c] < 1e3f)) return 0;
    }
    for (int x = 0; x < 3; x++)
        for (int y = x + 1; y < 3; y++) {
            float d = a[x * 4] * a[y * 4] + a[x * 4 + 1] * a[y * 4 + 1] + a[x * 4 + 2] * a[y * 4 + 2];
            if (fabsf(d) > 0.02f * l[x] * l[y]) return 0;
        }
    return isfinite(a[12]) && isfinite(a[13]) && isfinite(a[14]);
}
/* (most of the bones it is tried on, not all: a bone under a parent scaled unevenly - a squash, a stretch - is sheared in
 * the world, its matrix no rotation with a scale, and with "all" a fighter's palette took its set at some logic frames and
 * not at others: drawn one way, then the other, a glitch each time) */
static int set_fits(const BSet *s, const u32 *w, u32 count, int samples) {   /* (w: the palette from word 0) */
    if (s->count != count) return 0;
    int good = 0;
    for (int k = 0; k < samples; k++) {
        u32 i = (u32)((u64)k * count / samples);
        float m[16], a[16];
        memcpy(m, w + 4 + 16 * i, 64);
        if (!is_affine(m)) return 0;
        mat_mul(m, s->bind + 16 * i, a);
        good += rigid(a);
    }
    return good * 4 >= samples * 3;
}

/* the search, on a thread of its own: one palette's copy at a time */
static HANDLE req_event;
/* (the palettes asked for: all of them in one look, so a match's models are not found one look of seconds after the other) */
enum { ASKS = 12, STARTS = 1024, SHIFTED = 64 };
typedef struct Ask { u32 count, *words; int looked, fit, added, added_parents; } Ask;
static Ask asks[ASKS];
static int nasks;
static SRWLOCK asks_lock = SRWLOCK_INIT;
static u64 req_last[512];
/* (2026-12-06: a model whose skeleton is never found - none of the game's that size fits its palette - was looked for
 * again every 3 s for good: each look reads gigabytes, ~400 ms of a thread, and the owner's online waiting room fell
 * from 240 to ~220 at each one (passes slower than a refresh beside every look in the log). Each look that finds nothing
 * for a size doubles the wait before the next for that size - 3 s, 6, 12 ... up to 6 minutes - and one that finds a
 * skeleton starts it again at 3 s: a new fighter of a size seen before is still found, later.) */
static volatile LONG req_fails[512];
/* (2026-12-06: the skeletons found kept on disk, as the learned ones are (gpu_motion.c's motion_skeletons.bin): each model
 * is looked for once, ever - the next sessions take its set from here at once and never read the game's memory for it.
 * A set kept from another game version or mod that does not fit a palette is simply not taken: set_fits checks each.) */
#define GSKEL_FILE "build/motion_game_skeletons.bin"
static volatile LONG gskel_loaded;
static SRWLOCK gskel_file_lock = SRWLOCK_INIT;
static void gskel_load(void) {
    if (InterlockedExchange(&gskel_loaded, 1)) return;
    FILE *f = fopen(GSKEL_FILE, "rb");
    if (!f) return;
    u32 magic = 0, ver = 0, count;
    if (fread(&magic, 4, 1, f) == 1 && magic == 0x4B534753u && fread(&ver, 4, 1, f) == 1 && (ver == 1 || ver == 2)) {
        while (nbsets < BSETS && fread(&count, 4, 1, f) == 1 && count && count < 512) {
            BSet *b = calloc(1, sizeof *b);
            if (!b) break;
            b->count = count; b->b = malloc((size_t)count * 64); b->bind = malloc((size_t)count * 64);
            int ok = b->b && b->bind && fread(b->b, 64, count, f) == count;
            for (u32 i = 0; ok && i < count; i++) ok = is_affine(b->b + 16 * i) && inv_affine(b->b + 16 * i, b->bind + 16 * i);
            if (ok && ver == 2) {   /* (v2: a flag, then each bone's parent) */
                u32 has = 0;
                ok = fread(&has, 4, 1, f) == 1;
                if (ok && has) { b->parent = malloc((size_t)count * 2); ok = b->parent && fread(b->parent, 2, count, f) == count; }
            }
            if (!ok) { free(b->b); free(b->bind); free(b->parent); free(b); break; }
            bsets[nbsets] = b; InterlockedIncrement(&nbsets);
        }
    }
    fclose(f);
    fprintf(stderr, "[motion] %ld game skeletons kept from earlier sessions (%s)\n", (long)nbsets, GSKEL_FILE);
}
static void gskel_save(void) {   /* (the finder's thread, after a look that found some) */
    AcquireSRWLockExclusive(&gskel_file_lock);
    FILE *f = fopen(GSKEL_FILE ".tmp", "wb");
    if (f) {
        u32 magic = 0x4B534753u, ver = 2;
        fwrite(&magic, 4, 1, f); fwrite(&ver, 4, 1, f);
        for (LONG j = 0; j < nbsets; j++) { fwrite(&bsets[j]->count, 4, 1, f); fwrite(bsets[j]->b, 64, bsets[j]->count, f);
            u32 has = bsets[j]->parent != NULL; fwrite(&has, 4, 1, f);
            if (has) fwrite(bsets[j]->parent, 2, bsets[j]->count, f); }
        int ok = fclose(f) == 0;
        remove(GSKEL_FILE);
        if (ok) rename(GSKEL_FILE ".tmp", GSKEL_FILE);
    }
    ReleaseSRWLockExclusive(&gskel_file_lock);
}
int joints_on(void);   /* (motion_game_skel_blend's bones on their joints, below) */
/* (2026-12-12, the skeleton hunt's finds) A nu::Skeleton (its vtable at +0, 13.0.5's) keeps at +0x48 a pointer to each
 * bone's record (0x60 bytes): its own number at +0x30, its parent's at +0x34 (-1: the root), its name at +0x40. Read here
 * for the skeleton a palette's set came from, so that its pictures between two logic frames turn each bone on its own
 * joint (motion_game_skel_blend). NULL when it is not a skeleton's own start (the look found one shifted inside it), or a
 * record does not read right. */
static i16 *read_parents(u64 skel, u32 count) {
    u64 f[0x50 / 8];
    if (!safe_read(skel, f, sizeof f) || f[0] != 0x7105290d78ull || !guest_ok(f[0x48 / 8], (u64)count * 8)) return NULL;
    u64 *rec = malloc((size_t)count * 8);
    i16 *par = malloc((size_t)count * 2);
    int ok = rec && par && safe_read(f[0x48 / 8], rec, (size_t)count * 8);
    for (u32 i = 0; ok && i < count; i++) {
        i32 v[2];
        ok = safe_read(rec[i] + 0x30, v, 8) && v[0] == (i32)i && v[1] >= -1 && v[1] < (i32)count && v[1] != (i32)i;
        if (ok) par[i] = (i16)v[1];
    }
    for (u32 i = 0; ok && i < count; i++) {   /* (each bone's line of parents ends at a root) */
        i32 p = par[i];
        u32 steps = 0;
        while (p >= 0 && steps++ <= count) p = par[p];
        ok = p == -1;
    }
    free(rec);
    if (!ok) { free(par); return NULL; }
    return par;
}
/* One look through the game's memory for the skeletons of every size asked for. A skeleton's own start has its vtable at +0
 * (read_parents); fields that read as one at another place are such a start seen shifted, of use only where no true one
 * fits (another game version's vtable). They are kept apart: the first 64 of a size used to be all that was looked at, of
 * both kinds, and with many models of that size in memory the right one was not among them (2026-12-27, 111 bones: "64
 * looked at, 0 of them its", twice, and never looked for again). One of each set of B: a model there several times shares it. */
typedef struct Cand { u64 skel, ib; int ask; } Cand;
static void scan_asked(u64 base, u64 size, const Ask *a, int na, Cand *starts, int *ns, Cand *shifted, int *nsh) {
    enum { CHUNK = 0x10000, OVER = 0xd0 };
    u64 *buf = malloc(CHUNK + OVER);
    if (!buf) return;
    u8 *lo = (u8 *)G2H(base), *hi = lo + size, *p = lo;
    u32 since = 0;
    while (p < hi) {
        MEMORY_BASIC_INFORMATION mi;
        if (!VirtualQuery(p, &mi, sizeof mi)) break;
        u8 *rb = (u8 *)mi.BaseAddress, *end = rb + mi.RegionSize;
        if (end > hi) end = hi;
        if (mi.State == MEM_COMMIT && !(mi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) &&
            (mi.Protect & (PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE))) {
            for (u8 *c = (u8 *)(((uintptr_t)(p > rb ? p : rb) + 7) & ~(uintptr_t)7); c < end; c += CHUNK) {
                u64 g = base + (u64)(c - lo);
                size_t len = (size_t)(end - c) < CHUNK ? (size_t)(end - c) : CHUNK, got = len + OVER;
                if (!safe_read(g, buf, got)) { got = len; if (!safe_read(g, buf, got)) break; }
                if ((since += (u32)len) >= 0x100000) { since = 0; Sleep(1); }   /* (paced: read flat out it pushes the game's own data out of the processor's cache) */
                for (size_t k = 0; (k + 0xc8 / 8 + 1) * 8 <= got && k * 8 < len; k++) {
                    const u64 *w = buf + k;
                    u64 q = w[0xa8 / 8], span = w[0xb0 / 8] - q;
                    if (span < 8 * 64 || span >= 512 * 64 || (span & 63)) continue;
                    if (!((q >= HEAP_BASE && q < HEAP_BASE + HEAP_LIMIT) || (q >= ALIAS_BASE && q < ALIAS_BASE + ALIAS_SIZE))) continue;
                    u64 wm = w[0x18 / 8], ib = w[0xc0 / 8];
                    if (!wm || !ib || (wm & 15) || (ib & 15)) continue;
                    int start = w[0] == 0x7105290d78ull;
                    for (int i = 0; i < na; i++) {
                        if (span != (u64)a[i].count * 64) continue;
                        Cand *to = start ? starts : shifted;
                        int *n = start ? ns : nsh, max = start ? STARTS : SHIFTED * ASKS, same = 0, of = 0;
                        for (int j = 0; j < *n; j++) if (to[j].ask == i) { of++; if (to[j].ib == ib) { same = 1; break; } }
                        if (same || *n >= max || (!start && of >= SHIFTED)) continue;
                        to[*n].skel = g + 8 * k; to[*n].ib = ib; to[*n].ask = i; ++*n;
                    }
                }
            }
        }
        p = end > p ? end : p + 4096;
    }
    free(buf);
}
/* (a found one that fits the palette asked with: kept) */
static void take_cand(Ask *a, const Cand *c) {
    u32 count = a->count;
    if (!guest_ok(c->ib, (u64)count * 64)) return;
    a->looked++;
    BSet *s = calloc(1, sizeof *s);
    if (!s) return;
    s->count = count; s->b = malloc((size_t)count * 64); s->bind = malloc((size_t)count * 64);
    int ok = s->b && s->bind && safe_read(c->ib, s->b, (size_t)count * 64);
    for (u32 i = 0; ok && i < count; i++) ok = is_affine(s->b + 16 * i) && inv_affine(s->b + 16 * i, s->bind + 16 * i);
    if (ok) ok = set_fits(s, a->words, count, 32);
    for (LONG j = 0; ok && j < nbsets; j++)
        if (bsets[j]->count == count && !memcmp(bsets[j]->b, s->b, (size_t)count * 64)) {   /* (had already: its parents taken, if it had none) */
            if (!bsets[j]->parent && s->parent) { bsets[j]->parent = s->parent; s->parent = NULL; a->added_parents++; }
            ok = 0;
        }
    if (ok && nbsets < BSETS) { bsets[nbsets] = s; InterlockedIncrement(&nbsets); a->added++; }
    else { free(s->b); free(s->bind); free(s->parent); free(s); }
}
static DWORD WINAPI finder(LPVOID unused) {
    (void)unused;
    for (;;) {
        WaitForSingleObject(req_event, INFINITE);
        static Ask now[ASKS];
        static Cand starts[STARTS], shifted[SHIFTED * ASKS];
        AcquireSRWLockExclusive(&asks_lock);
        int na = nasks, ns = 0, nsh = 0, found = 0;
        memcpy(now, asks, sizeof now);
        nasks = 0;
        ReleaseSRWLockExclusive(&asks_lock);
        if (!na) continue;
        u64 t0 = rt_now_ns();
        scan_asked(HEAP_BASE, HEAP_LIMIT, now, na, starts, &ns, shifted, &nsh);
        scan_asked(ALIAS_BASE, ALIAS_SIZE, now, na, starts, &ns, shifted, &nsh);
        for (int k = 0; k < ns; k++) take_cand(&now[starts[k].ask], &starts[k]);
        int whole[ASKS];
        for (int i = 0; i < na; i++) whole[i] = now[i].fit > 0;
        for (int k = 0; k < nsh; k++) if (!whole[shifted[k].ask]) take_cand(&now[shifted[k].ask], &shifted[k]);   /* (no true start fits) */
        for (int i = 0; i < na; i++) {
            Ask *a = &now[i];
            fprintf(stderr, "[motion] the game's skeletons for a model of %u bones: %d looked at, %d of them its, %d new (%.0f ms, %ld kept)\n",
                    a->count, a->looked, a->fit, a->added, (rt_now_ns() - t0) / 1e6, (long)nbsets);
            if (a->added || a->added_parents) { InterlockedExchange(&req_fails[a->count], 0); found = 1; } else InterlockedIncrement(&req_fails[a->count]);
            free(a->words);
        }
        if (found) gskel_save();
    }
    return 0;
}
static void request(const u32 *w, u32 count) {
    u64 now = rt_now_ns();
    if (count >= 512 || count < 8) return;   /* (a model of a few bones - a prop, an item, the UI's - is not a character: not looked for) */
    {   LONG f = req_fails[count];
        /* (2026-12-07: a size looked for twice in vain is not looked for again this session. Each look reads the game's
         * memory for ~3.5 s, and the backed-off looks went on through the fights: on a particle stage a 47 ms pause came
         * as one ended, the drawing thread held up asking Windows for the written pages (watch_take_locked) while the
         * look asked it for the memory - the owner's hitch log. In every log so far a size found was found at its first
         * look; those never found - 82, 111, 154 bones - were looked for again and again for nothing.) */
        if (f >= 2) return;
        if (now - req_last[count] < (3000000000ull << (f < 7 ? f : 7))) return; }
    u32 *words = malloc(4ull * (4 + 16 * count));
    if (!words) return;
    memcpy(words, w, 4ull * (4 + 16 * count));
    int kept = 0;
    AcquireSRWLockExclusive(&asks_lock);
    for (int i = 0; i < nasks; i++) if (asks[i].count == count) kept = -1;   /* (asked already, waiting for the next look) */
    if (!kept && nasks < ASKS) { memset(&asks[nasks], 0, sizeof *asks); asks[nasks].count = count; asks[nasks++].words = words; kept = 1; }
    ReleaseSRWLockExclusive(&asks_lock);
    if (kept != 1) { free(words); return; }
    req_last[count] = now;
    if (!req_event) {   /* (the drawing thread alone asks) */
        req_event = CreateEventW(NULL, FALSE, FALSE, NULL);
        HANDLE t = req_event ? CreateThread(NULL, 0, finder, NULL, 0, NULL) : NULL;
        if (!t) return;
        SetThreadPriority(t, THREAD_PRIORITY_BELOW_NORMAL);
        CloseHandle(t);
    }
    SetEvent(req_event);
}

/* (gpu_motion.c, the renderer's thread) whether these n words are a game skeleton's palette: its set of B (kept in *set
 * between calls), or NULL - asked for, drawn as before meanwhile */
const void *motion_game_skel(const u32 *w, u32 n, const void *set) {
    if (!gskel_on() || n < 20) return NULL;
    u32 count = w[0];
    if (!count || count > 511 || 4 + 16 * count > n || (u64)n * 4 + 64 < 128ull * count) return NULL;   /* (count M, then most of N) */
    if (set && ((const BSet *)set)->count == count) return set;   /* (kept: the same model) */
    gskel_load();
    BSet *fits = NULL;
    for (LONG j = 0; j < nbsets; j++)   /* (one whose bones' parents are known first: only then does each bone turn on its own joint) */
        if ((!fits || bsets[j]->parent) && set_fits(bsets[j], w, count, 8)) { fits = bsets[j]; if (fits->parent) break; }
    if (!fits || (!fits->parent && joints_on())) request(w, count);   /* (kept from before its parents were known: looked for once more) */
    return fits;
}

/* (gpu_motion.c) the palette f of the way from `from` to `to` (f past 1: on past `to`, extrapolate), into out: every
 * bone's world matrix blended, M and N made again. 0: a bone jumped (a teleport, a respawn): drawn as the newest. */
static void quat_of(const float *r, float *q) {   /* (r: unit columns 0-2 of a 4x4 by columns) */
#define R(row, col) r[(col) * 4 + (row)]
    float tr = R(0, 0) + R(1, 1) + R(2, 2);
    if (tr > 0) { float s = sqrtf(tr + 1) * 2; q[3] = 0.25f * s; q[0] = (R(2, 1) - R(1, 2)) / s; q[1] = (R(0, 2) - R(2, 0)) / s; q[2] = (R(1, 0) - R(0, 1)) / s; }
    else if (R(0, 0) > R(1, 1) && R(0, 0) > R(2, 2)) { float s = sqrtf(1 + R(0, 0) - R(1, 1) - R(2, 2)) * 2; q[3] = (R(2, 1) - R(1, 2)) / s; q[0] = 0.25f * s; q[1] = (R(0, 1) + R(1, 0)) / s; q[2] = (R(0, 2) + R(2, 0)) / s; }
    else if (R(1, 1) > R(2, 2)) { float s = sqrtf(1 + R(1, 1) - R(0, 0) - R(2, 2)) * 2; q[3] = (R(0, 2) - R(2, 0)) / s; q[0] = (R(0, 1) + R(1, 0)) / s; q[1] = 0.25f * s; q[2] = (R(1, 2) + R(2, 1)) / s; }
    else { float s = sqrtf(1 + R(2, 2) - R(0, 0) - R(1, 1)) * 2; q[3] = (R(1, 0) - R(0, 1)) / s; q[0] = (R(0, 2) + R(2, 0)) / s; q[1] = (R(1, 2) + R(2, 1)) / s; q[2] = 0.25f * s; }
#undef R
}
static void decomp(const float *a, float *q, float *s, float *t) {
    float r[16];
    for (int c = 0; c < 3; c++) {
        s[c] = sqrtf(a[c * 4] * a[c * 4] + a[c * 4 + 1] * a[c * 4 + 1] + a[c * 4 + 2] * a[c * 4 + 2]);
        for (int k = 0; k < 3; k++) r[c * 4 + k] = a[c * 4 + k] / s[c];
    }
    float det = r[0] * (r[5] * r[10] - r[9] * r[6]) - r[4] * (r[1] * r[10] - r[9] * r[2]) + r[8] * (r[1] * r[6] - r[5] * r[2]);
    if (det < 0) { s[0] = -s[0]; r[0] = -r[0]; r[1] = -r[1]; r[2] = -r[2]; }   /* (a mirrored bone: its first axis taken the other way) */
    quat_of(r, q);
    float l = sqrtf(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
    for (int k = 0; k < 4; k++) q[k] /= l;
    for (int k = 0; k < 3; k++) t[k] = a[12 + k];
}
static void slerp(const float *a, const float *b0, float f, float *o) {
    float b[4] = {b0[0], b0[1], b0[2], b0[3]};
    float d = a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3];
    if (d < 0) { d = -d; for (int k = 0; k < 4; k++) b[k] = -b[k]; }
    float wa, wb;
    if (d > 0.9995f) { wa = 1 - f; wb = f; }
    else { float th = acosf(d), sn = sinf(th); wa = sinf((1 - f) * th) / sn; wb = sinf(f * th) / sn; }
    float l = 0;
    for (int k = 0; k < 4; k++) { o[k] = wa * a[k] + wb * b[k]; l += o[k] * o[k]; }
    l = sqrtf(l);
    for (int k = 0; k < 4; k++) o[k] /= l;
}
static void compose(const float *q, const float *s, const float *t, float *a) {
    float x = q[0], y = q[1], z = q[2], w = q[3];
    float r[9] = {1 - 2 * (y * y + z * z), 2 * (x * y + z * w), 2 * (x * z - y * w),     /* column 0 */
                  2 * (x * y - z * w), 1 - 2 * (x * x + z * z), 2 * (y * z + x * w),     /* column 1 */
                  2 * (x * z + y * w), 2 * (y * z - x * w), 1 - 2 * (x * x + y * y)};  /* column 2 */
    for (int c = 0; c < 3; c++) { for (int k = 0; k < 3; k++) a[c * 4 + k] = r[c * 3 + k] * s[c]; a[c * 4 + 3] = 0; }
    for (int k = 0; k < 3; k++) a[12 + k] = t[k];
    a[15] = 1;
}
/* (2026-12-12) Each bone turned on its own joint, as the game's skeleton puts it together: for each logic frame the bone's
 * pose on its parent is worked out from the two world matrices, L = A(parent)^-1 * A (the root: L = A) - whatever made
 * them, animation, the legs' placing, hair and cloth physics - and the picture between takes each L f of the way (its
 * rotation the shorter way round, its scale and place straight) and puts the skeleton together again from the root,
 * A = A(parent) * L. A limb swinging fast then goes round its joint, on an arc, and stays its length, as the game's own
 * in-between poses at training's slow speeds do (there the game samples its animations between their frames, which
 * holds each bone's pose on its parent, not its place in the world). Before, each bone's world matrix was blended alone:
 * its joint went straight across, and a fast swing drew the limb short in between. Needs the bones' parents (read_parents);
 * a set without them is blended as before. SSBU_MOTION_JOINTS=0: as before. */
int joints_on(void) { static int v = -1; if (v < 0) { const char *e = getenv("SSBU_MOTION_JOINTS"); v = !(e && *e == '0'); } return v; }
/* (bones that turned or moved between the two logic frames, and of them those taken at the newest at once - the snap
 * rule below: counted for the minute line, 2026-12-13, K. Rool's in-between pictures moving a third as much as his
 * logic frames' in the owner's clip) */
static long long joint_moved, joint_snaps, joint_snaps_scale, joint_snaps_place;
static volatile LONG64 joint_blends, joint_fails;
/* (Motion between frames = real, gpu_motion.c's lead: the two states are a picture apart, not a logic frame, and carried on
 * by several of those steps, each joint by at most LEAD_TURN. The renderer's thread alone) */
static float lead_steps;
static int lead_on;
static const float *lead_root;   /* (6 words: the root's step, and how far past where it is it goes: every bone on it with it) */
static float *lead_keep;   /* (given: the bones' world matrices before, now and carried on, 16 words each) */
#define LEAD_TURN 0.8f
static int blend_joints(const BSet *s, const float *A0, const float *A1, float f, float *Af) {
    u32 count = s->count;
    u8 *done = calloc(count, 1);
    u32 *stack = malloc((size_t)count * 4);
    if (!done || !stack) { free(done); free(stack); return 0; }
    int ok = 1;
    for (u32 r = 0; r < count && ok; r++) {
        u32 sp = 0, i = r;
        while (!done[i]) {   /* (up to the first parent already done, then back down) */
            stack[sp++] = i;
            i32 p = s->parent[i];
            if (p < 0 || sp > count) break;
            i = (u32)p;
        }
        while (sp && ok) {
            u32 b = stack[--sp];
            i32 p = s->parent[b];
            float l0[16], l1[16], lf[16], ip0[16], ip1[16];
            if (p < 0) { memcpy(l0, A0 + 16 * b, 64); memcpy(l1, A1 + 16 * b, 64); }
            else {
                if (!inv_affine(A0 + 16 * p, ip0) || !inv_affine(A1 + 16 * p, ip1)) { ok = 0; break; }
                mat_mul(ip0, A0 + 16 * b, l0); mat_mul(ip1, A1 + 16 * b, l1);
            }
            if (!memcmp(l0, l1, 64)) memcpy(lf, l1, 64);
            else if (rigid(l0) && rigid(l1)) {
                float q0[4], q1[4], s0[3], s1[3], t0[3], t1[3], q[4], sc[3], t[3];
                decomp(l0, q0, s0, t0); decomp(l1, q1, s1, t1);
                /* (a part shown or hidden, not moved - 2026-12-12: a 2D face's expressions, Kirby's eyes and mouth, are
                 * swapped by a bone's scale going to or from almost nothing, or its place jumping out of the way, at one
                 * logic frame; blended, both faces showed at once, half each, an outline round the face - in both modes, the
                 * owner's clip. Such a bone - not the root nor on it, where the fighter's own move is - takes the newest
                 * at once: its scale going to or from a tenth or less on an axis, or its place on its parent moved by more
                 * than how far it sits from it, and by a unit or more.
                 * 2026-12-14: those were "halved or doubled" and "a third of how far, 0.3 units": K. Rool's bones met them
                 * in his ordinary moves - 7-10% of all his moving bones a minute, the owner's log - and each such bone
                 * stepped at 60 inside a body drawn between, his arms and cape popping every fourth picture.) */
                int snap = 0;
                if (p >= 0 && s->parent[p] >= 0) {
                    for (int k = 0; k < 3 && !snap; k++) {
                        float a0 = fabsf(s0[k]), a1 = fabsf(s1[k]), lo = a0 < a1 ? a0 : a1, hi = a0 < a1 ? a1 : a0;
                        if (!(lo > 0.1f * hi)) { snap = 1; joint_snaps_scale++; }
                    }
                    float d2 = 0, r0 = 0, r1 = 0;
                    for (int k = 0; k < 3; k++) { d2 += (t1[k] - t0[k]) * (t1[k] - t0[k]); r0 += t0[k] * t0[k]; r1 += t1[k] * t1[k]; }
                    float rr = r0 > r1 ? r0 : r1;
                    if (!snap && d2 > 1.0f && d2 > rr) { snap = 1; joint_snaps_place++; }
                }
                joint_moved++;
                if (snap) { joint_snaps++; memcpy(lf, l1, 64); goto put; }
                float fb = f;
                if (lead_on) {
                    float d = fabsf(q0[0] * q1[0] + q0[1] * q1[1] + q0[2] * q1[2] + q0[3] * q1[3]);
                    float turn = 2 * acosf(d > 1 ? 1 : d);
                    if (turn * (f - 1) > LEAD_TURN) fb = 1 + LEAD_TURN / turn;
                } else if (f > 1) {   /* (extrapolate: carried on in full under 25 degrees a logic frame, less up to 60, not past it - a bone
                                * that turned far, Kirby's feet in a spin, was carried on the shorter way round and flipped about:
                                * the owner's clip, 2026-12-12) */
                    float d = fabsf(q0[0] * q1[0] + q0[1] * q1[1] + q0[2] * q1[2] + q0[3] * q1[3]);
                    float turn = 2 * acosf(d > 1 ? 1 : d), k = (1.047f - turn) / 0.611f;
                    fb = 1 + (f - 1) * (k < 0 ? 0 : k > 1 ? 1 : k);
                }
                slerp(q0, q1, fb, q);
                for (int k = 0; k < 3; k++) { sc[k] = s0[k] + (s1[k] - s0[k]) * fb; t[k] = t0[k] + (t1[k] - t0[k]) * fb; }
                if (lead_on)
                    for (int k = 0; k < 3; k++) {   /* (a stretch carried on: between a half and twice what it is, never turned over) */
                        float r = sc[k] / s1[k];
                        sc[k] = s1[k] * (!(r > 0.5f) ? 0.5f : r > 2 ? 2 : r);
                    }
                compose(q, sc, t, lf);
            } else for (int k = 0; k < 16; k++) lf[k] = l0[k] + (l1[k] - l0[k]) * f;
        put:
            if (p < 0 && lead_on && lead_root) {   /* (the fighter's own place: carried on by itself, gpu_motion.c lead_way) */
                float off = 0, step = 0;
                for (int k = 0; k < 3; k++) { off += fabsf(l1[12 + k] - l0[12 + k] - lead_root[k]); step += fabsf(lead_root[k]); }
                if (off <= 0.02f + 0.1f * step) for (int k = 0; k < 3; k++) lf[12 + k] = l1[12 + k] + lead_root[3 + k];
            }
            if (p < 0) memcpy(Af + 16 * b, lf, 64); else mat_mul(Af + 16 * p, lf, Af + 16 * b);
            done[b] = 1;
        }
    }
    free(done); free(stack);
    return ok;
}
void motion_joint_counts(long long *blends, long long *fails) { *blends = joint_blends; *fails = joint_fails; }
void motion_joint_snaps(long long *moved, long long *snaps) { *moved = joint_moved; *snaps = joint_snaps; }
void motion_joint_snap_kinds(long long *scale, long long *place) { *scale = joint_snaps_scale; *place = joint_snaps_place; }
int motion_game_skel_blend(const void *set, const u32 *from, const u32 *to, float f, u32 *out, u32 n) {
    const BSet *s = (const BSet *)set;
    if (s && s->parent && joints_on() && from[0] == to[0] && s->count == to[0]) {
        u32 count = s->count;
        float ff = lead_on ? 1 + lead_steps : f < 0 ? 0 : f > 2.0f ? 2.0f : f;   /* (extrapolate's 1 + a: up to 1.75 at 240, 1.83 at 360 - 1.5 held the last picture of each logic frame still: the owner's trace, Sora's dash) */
        float *A0 = malloc((size_t)count * 64 * 3), *A1 = A0 ? A0 + 16 * count : NULL, *Af = A0 ? A1 + 16 * count : NULL;
        int ok = A0 != NULL;
        for (u32 i = 0; ok && i < count; i++) {
            float m0[16], m1[16];
            memcpy(m0, from + 4 + 16 * i, 64); memcpy(m1, to + 4 + 16 * i, 64);
            mat_mul(m0, s->bind + 16 * i, A0 + 16 * i); mat_mul(m1, s->bind + 16 * i, A1 + 16 * i);
            const float *a0 = A0 + 16 * i, *a1 = A1 + 16 * i;
            float d[3] = {a1[12] - a0[12], a1[13] - a0[13], a1[14] - a0[14]};
            if (d[0] * d[0] + d[1] * d[1] + d[2] * d[2] > 40.0f * 40.0f) { free(A0); return 0; }   /* (a teleport: drawn as the newest) */
            ok = is_affine(a0) && is_affine(a1);
        }
        if (ok) ok = blend_joints(s, A0, A1, ff, Af);
        if (ok) {
            for (u32 i = 0; i < count; i++) {
                float m[16], u[16];
                const float *a = Af + 16 * i;
                mat_mul(a, s->b + 16 * i, m);
                memcpy(out + 4 + 16 * i, m, 64);
                memcpy(u, a, 64);
                for (int c2 = 0; c2 < 3; c2++) {
                    float l = sqrtf(u[c2 * 4] * u[c2 * 4] + u[c2 * 4 + 1] * u[c2 * 4 + 1] + u[c2 * 4 + 2] * u[c2 * 4 + 2]);
                    if (!(l > 1e-6f)) l = 1;
                    u[c2 * 4] /= l; u[c2 * 4 + 1] /= l; u[c2 * 4 + 2] /= l;
                }
                mat_mul(u, s->b + 16 * i, m);
                u32 at = 4 + 16 * (count + i);
                for (u32 k = 0; k < 16 && at + k < n; k++) memcpy(&out[at + k], &m[k], 4);
            }
            if (lead_keep) memcpy(lead_keep, A0, (size_t)count * 64 * 3);
            free(A0);
            InterlockedIncrement64(&joint_blends);
            return 1;
        }
        free(A0);
        InterlockedIncrement64(&joint_fails);   /* (a bone not affine, a parent with no inverse: blended as before) */
    }
    if (lead_on) return 0;   /* (without the joints: the game's own) */
    u32 count = to[0];
    if (!s || from[0] != count || s->count != count) return 0;
    if (f < 0) f = 0;
    if (f > 2.0f) f = 2.0f;
    for (u32 i = 0; i < count; i++) {
        float m0[16], m1[16], a0[16], a1[16];
        memcpy(m0, from + 4 + 16 * i, 64); memcpy(m1, to + 4 + 16 * i, 64);
        mat_mul(m0, s->bind + 16 * i, a0); mat_mul(m1, s->bind + 16 * i, a1);
        float d[3] = {a1[12] - a0[12], a1[13] - a0[13], a1[14] - a0[14]};
        if (d[0] * d[0] + d[1] * d[1] + d[2] * d[2] > 40.0f * 40.0f) return 0;   /* (a joint 40 units on in a logic frame: a teleport) */
    }
    for (u32 i = 0; i < count; i++) {
        float m0[16], m1[16], a0[16], a1[16], q0[4], q1[4], s0[3], s1[3], t0[3], t1[3], q[4], sc[3], t[3], a[16], m[16], u[16];
        memcpy(m0, from + 4 + 16 * i, 64); memcpy(m1, to + 4 + 16 * i, 64);
        if (!memcmp(m0, m1, 64)) continue;   /* (still: the game's own, already in out) */
        mat_mul(m0, s->bind + 16 * i, a0); mat_mul(m1, s->bind + 16 * i, a1);
        if (rigid(a0) && rigid(a1)) {   /* (a rotation and a scale: turned the shorter way about its joint) */
            decomp(a0, q0, s0, t0); decomp(a1, q1, s1, t1);
            slerp(q0, q1, f, q);
            for (int k = 0; k < 3; k++) { sc[k] = s0[k] + (s1[k] - s0[k]) * f; t[k] = t0[k] + (t1[k] - t0[k]) * f; }
            compose(q, sc, t, a);
        } else {   /* (sheared - under an uneven scale: its world matrix blended as it is, still about its joint) */
            for (int k = 0; k < 16; k++) a[k] = a0[k] + (a1[k] - a0[k]) * f;
            for (int c = 0; c < 3; c++) sc[c] = sqrtf(a[c * 4] * a[c * 4] + a[c * 4 + 1] * a[c * 4 + 1] + a[c * 4 + 2] * a[c * 4 + 2]);
        }
        mat_mul(a, s->b + 16 * i, m);
        memcpy(out + 4 + 16 * i, m, 64);
        memcpy(u, a, 64);   /* (the normals': the rotation columns unit length, as the game makes them) */
        for (int c = 0; c < 3; c++) { float l = fabsf(sc[c]); if (!(l > 1e-6f)) l = 1; u[c * 4] /= l; u[c * 4 + 1] /= l; u[c * 4 + 2] /= l; }
        mat_mul(u, s->b + 16 * i, m);
        u32 at = 4 + 16 * (count + i);
        for (u32 k = 0; k < 16 && at + k < n; k++) memcpy(&out[at + k], &m[k], 4);
    }
    return 1;
}
/* (gpu_motion.c's lead) the palette `steps` more of the step from `from` to `to`, past `to`; keep: 48 words a bone, its world
 * matrices at from, at to and as drawn. 0: not done (its bones' parents not known, a jump): the game's own */
int motion_game_skel_lead(const void *set, const u32 *from, const u32 *to, float steps, const float *root, u32 *out, u32 n, float *keep) {
    if (!set || !((const BSet *)set)->parent || !(steps >= 0)) return 0;
    lead_on = 1; lead_steps = steps; lead_keep = keep; lead_root = root;
    int ok = motion_game_skel_blend(set, from, to, 1 + steps, out, n);
    lead_on = 0; lead_steps = 0; lead_keep = NULL; lead_root = NULL;
    return ok;
}
/* (gpu_motion.c's virt_palette: motion = real in an online match) A picture made of the game's whole frames: old2, old, now -
 * the last three - and `at` of the way from old to now (past 1: a frame a picture late), each bone on its joint as in
 * blend_joints; then carried on by `steps` pictures' steps, `per` of which are a frame's. The step is the last frame's turning
 * into this one's, `turned` of the way: taken at once, a joint's new speed kicked it by the whole lead at every frame.
 * root: where the root is drawn past its place there. keep: 48 words a bone, its world matrices at old, at now and as drawn */
static void step_of(const float *q0, const float *q1, float *v) {   /* (the turn from q0 to q1, axis times angle) */
    float a[4] = {-q0[0], -q0[1], -q0[2], q0[3]}, q[4];
    q[0] = q1[3] * a[0] + q1[0] * a[3] + q1[1] * a[2] - q1[2] * a[1];
    q[1] = q1[3] * a[1] - q1[0] * a[2] + q1[1] * a[3] + q1[2] * a[0];
    q[2] = q1[3] * a[2] + q1[0] * a[1] - q1[1] * a[0] + q1[2] * a[3];
    q[3] = q1[3] * a[3] - q1[0] * a[0] - q1[1] * a[1] - q1[2] * a[2];
    float s = sqrtf(q[0] * q[0] + q[1] * q[1] + q[2] * q[2]), w = q[3] < 0 ? -q[3] : q[3], g = q[3] < 0 ? -1.0f : 1.0f;
    float k = s > 1e-7f ? g * 2 * atan2f(s, w) / s : 2 * g;
    for (int i = 0; i < 3; i++) v[i] = q[i] * k;
}
static void turn_by(const float *v, const float *q1, float *o) {
    float t = sqrtf(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]), k = t > 1e-7f ? sinf(t / 2) / t : 0.5f;
    float a[4] = {v[0] * k, v[1] * k, v[2] * k, cosf(t / 2)};
    o[0] = a[3] * q1[0] + a[0] * q1[3] + a[1] * q1[2] - a[2] * q1[1];
    o[1] = a[3] * q1[1] - a[0] * q1[2] + a[1] * q1[3] + a[2] * q1[0];
    o[2] = a[3] * q1[2] + a[0] * q1[1] - a[1] * q1[0] + a[2] * q1[3];
    o[3] = a[3] * q1[3] - a[0] * q1[0] - a[1] * q1[1] - a[2] * q1[2];
}
/* (a part shown or hidden, not moved: blend_joints' rule) */
static int step_snaps(const float *s0, const float *t0, const float *s1, const float *t1) {
    float d2 = 0, r0 = 0, r1 = 0;
    for (int k = 0; k < 3; k++) {
        float a0 = fabsf(s0[k]), a1 = fabsf(s1[k]), lo = a0 < a1 ? a0 : a1, hi = a0 < a1 ? a1 : a0;
        if (!(lo > 0.1f * hi)) return 1;
        d2 += (t1[k] - t0[k]) * (t1[k] - t0[k]); r0 += t0[k] * t0[k]; r1 += t1[k] * t1[k];
    }
    return d2 > 1.0f && d2 > (r0 > r1 ? r0 : r1);
}
int motion_game_skel_frames(const void *set, const u32 *old2, const u32 *old, const u32 *now, float at, float turned, float steps, float per,
                            const float *root, u32 *out, u32 n, float *keep) {
    const BSet *s = (const BSet *)set;
    if (!s || !s->parent || !joints_on() || old[0] != s->count || now[0] != s->count || old2[0] != s->count) return 0;
    u32 count = s->count;
    float *A = malloc((size_t)count * 64 * 4);
    u8 *done = calloc(count, 1);
    u32 *stack = malloc((size_t)count * 4);
    int ok = A && done && stack;
    float *A2 = A, *A0 = A + 16 * count, *A1 = A + 32 * count, *F = A + 48 * count;
    const u32 *from[3] = {old2, old, now};
    int have2 = 1;
    for (int j = 0; ok && j < 3; j++)
        for (u32 i = 0; ok && i < count; i++) {
            float m[16], *a = A + 16 * (count * (u32)j + i);
            memcpy(m, from[j] + 4 + 16 * i, 64);
            mat_mul(m, s->bind + 16 * i, a);
            if (!is_affine(a)) ok = 0;
            if (j) {
                const float *b = a - 16 * count;
                float d = (a[12] - b[12]) * (a[12] - b[12]) + (a[13] - b[13]) * (a[13] - b[13]) + (a[14] - b[14]) * (a[14] - b[14]);
                if (d > 40.0f * 40.0f) { if (j == 2) ok = 0; else have2 = 0; }   /* (a teleport: drawn as the newest) */
            }
        }
    for (u32 r = 0; r < count && ok; r++) {
        u32 sp = 0, i = r;
        while (!done[i]) {
            stack[sp++] = i;
            i32 p = s->parent[i];
            if (p < 0 || sp > count) break;
            i = (u32)p;
        }
        while (sp && ok) {
            u32 b = stack[--sp];
            i32 p = s->parent[b];
            float l2[16], l0[16], l1[16], lf[16], ip[16];
            const float *w[3] = {A2 + 16 * b, A0 + 16 * b, A1 + 16 * b};
            float *l[3] = {l2, l0, l1};
            for (int j = 0; j < 3; j++) {
                if (p < 0) { memcpy(l[j], w[j], 64); continue; }
                if (!inv_affine(A + 16 * (count * (u32)j + (u32)p), ip)) { ok = 0; break; }
                mat_mul(ip, w[j], l[j]);
            }
            if (!ok) break;
            int still = !memcmp(l0, l1, 64), was = have2 && steps > 0 && memcmp(l2, l0, 64) != 0;
            if (still && !was) memcpy(lf, l1, 64);
            else if (rigid(l0) && rigid(l1)) {
                float q0[4], q1[4], q2[4], s0[3], s1[3], s2[3], t0[3], t1[3], t2[3], q[4], sc[3], t[3];
                int inner = p >= 0 && s->parent[p] >= 0;
                decomp(l0, q0, s0, t0); decomp(l1, q1, s1, t1);
                int snap = inner && !still && step_snaps(s0, t0, s1, t1);
                if (snap) memcpy(lf, l1, 64);
                else {
                    slerp(q0, q1, at, q);
                    for (int k = 0; k < 3; k++) { sc[k] = s0[k] + (s1[k] - s0[k]) * at; t[k] = t0[k] + (t1[k] - t0[k]) * at; }
                    if (steps > 0) {
                        float v[3], v2[3] = {0}, o[4], a = steps * turned / per, a2 = steps * (1 - turned) / per, turn;
                        step_of(q0, q1, v);
                        if (was && rigid(l2)) { decomp(l2, q2, s2, t2); if (inner && step_snaps(s2, t2, s0, t0)) was = 0; } else was = 0;
                        if (was) step_of(q2, q0, v2);
                        for (int k = 0; k < 3; k++) {
                            v[k] = v[k] * a + v2[k] * a2;
                            t[k] += (t1[k] - t0[k]) * a + (was ? (t0[k] - t2[k]) * a2 : 0);
                            float z = sc[k] + (s1[k] - s0[k]) * a + (was ? (s0[k] - s2[k]) * a2 : 0), g = z / s1[k];
                            sc[k] = s1[k] * (!(g > 0.5f) ? 0.5f : g > 2 ? 2 : g);
                        }
                        turn = sqrtf(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
                        if (turn > LEAD_TURN) for (int k = 0; k < 3; k++) v[k] *= LEAD_TURN / turn;
                        turn_by(v, q, o);
                        memcpy(q, o, sizeof q);
                    }
                    compose(q, sc, t, lf);
                    if (p < 0 && root) for (int k = 0; k < 3; k++) lf[12 + k] = t0[k] + (t1[k] - t0[k]) * at;
                }
            } else for (int k = 0; k < 16; k++) lf[k] = l0[k] + (l1[k] - l0[k]) * at;
            if (p < 0 && root) for (int k = 0; k < 3; k++) lf[12 + k] += root[3 + k];
            if (p < 0) memcpy(F + 16 * b, lf, 64); else mat_mul(F + 16 * p, lf, F + 16 * b);
            done[b] = 1;
        }
    }
    for (u32 i = 0; ok && i < count; i++) {
        float m[16], u[16];
        mat_mul(F + 16 * i, s->b + 16 * i, m);
        memcpy(out + 4 + 16 * i, m, 64);
        memcpy(u, F + 16 * i, 64);
        for (int c = 0; c < 3; c++) {
            float g = sqrtf(u[c * 4] * u[c * 4] + u[c * 4 + 1] * u[c * 4 + 1] + u[c * 4 + 2] * u[c * 4 + 2]);
            if (!(g > 1e-6f)) g = 1;
            u[c * 4] /= g; u[c * 4 + 1] /= g; u[c * 4 + 2] /= g;
        }
        mat_mul(u, s->b + 16 * i, m);
        u32 w = 4 + 16 * (count + i);
        for (u32 k = 0; k < 16 && w + k < n; k++) memcpy(&out[w + k], &m[k], 4);
    }
    if (ok) memcpy(keep, A0, (size_t)count * 64 * 3);
    free(A); free(done); free(stack);
    return ok;
}
/* where a palette's root bone is: the fighter's place. 0: not known */
int motion_game_skel_root(const void *set, const u32 *w, float *at) {
    const BSet *s = (const BSet *)set;
    if (!s || !s->parent || w[0] != s->count) return 0;
    for (u32 i = 0; i < s->count; i++) {
        if (s->parent[i] >= 0) continue;
        float m[16], a[16];
        memcpy(m, w + 4 + 16 * i, 64);
        mat_mul(m, s->bind + 16 * i, a);
        memcpy(at, a + 12, 12);
        return isfinite(at[0]) && isfinite(at[1]) && isfinite(at[2]);
    }
    return 0;
}
