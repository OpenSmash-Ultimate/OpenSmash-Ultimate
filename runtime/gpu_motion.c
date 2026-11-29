/* display.ini's motion (interpolate / extrapolate; the settings menu changes it at once): the in-between pictures of
 * frame_rate 120/240 drawn with the game's motion blended between its last two logic frames, so the characters and the
 * camera move at 120/240 frames a second while the logic, and every frame-exact timing with it, stays at 60.
 *
 * At 240 the game draws four pictures a logic frame (hle_frame_rate.c), and three of them from the same state: the
 * probe (gpu_interp_probe.c) showed that what moves with the logic is in a few of the constant buffers its draws and
 * compute launches read - each skeleton's bones (the skinning launches' palettes, 11-12 KiB), each object's and the
 * camera's matrices - and that almost all of it moves by small steps, while what changes every picture (a frame
 * counter, the UI, effects) is elsewhere. So the renderers (gpu_vk.c, gpu_d3d11.c) ask here for each such buffer:
 *
 *   - Each draw and launch is known by what it draws (its programs, its index or vertex data and count, its target, and
 *     the how-many-th such draw of the picture it is), so the same draw of the next picture finds its buffers'
 *     history here although the game writes them at new addresses and reorders its draws when the logic runs.
 *   - Each buffer's last two different contents are kept. A buffer that changed again before a logic frame's worth of
 *     pictures had passed changes faster than the logic (a counter, the UI, effects): it is left as it is.
 *   - On the pictures after a change, the buffer is drawn blended: interpolate shows prev + (last - prev) * a, a = the
 *     pictures since the change / the pictures a logic frame lasts (a quarter, a half, three quarters at 240), so the
 *     newest logic frame is fully shown one logic frame after it was made - as a picture at 60 shows it - and starts to
 *     show 4 ms after; extrapolate shows last + (last - prev) * a, no later than the game's own picture, guessing
 *     ahead (an overshoot on a sudden turn, put right at the next logic frame).
 *   - Only 32-bit words that are ordinary floats both times and moved by a small step blend; anything else (an
 *     integer, a flag, a jump: a teleport, a camera cut, a respawn) takes the newest value at once, and a change with
 *     many jumps is drawn as it is. Bank 0 (the storage buffers' addresses) and the bindless texture bank (texture
 *     handles) are never touched.
 *
 * The pictures are told apart as the probe does: the submissions the game had made when it queued each picture
 * (ipc_vi.c's QUEUE_BUFFER), reached on the GPU thread (gpu_queue.c). Only while frame_rate is above 60 now
 * (rt_refresh_mult: never online). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "host.h"
#include "display.h"

void motion_frame(u64 mark);
void motion_job_done(u64 jobs_done);
int motion_active(void);
void motion_draw(u64 vs, u64 ps, u64 data, u32 count, u64 target);
void motion_dispatch(u64 program);
void motion_dispatch_mesh(u64 program, u64 mesh);
const void *motion_block(int compute, u32 bank, u32 tex_bank, u64 va, u32 size, void (*read)(u64, u32, void *));

extern volatile LONG rt_refresh_mult;      /* (kernel.c) the refreshes a 60 Hz frame now */
extern volatile float rt_passes_per_logic; /* (hle_frame_rate.c) pictures a logic frame lasts at the game's speed now */

enum { ENTRIES = 1 << 14, OCC = 1 << 14, MARKS = 64, MIN_SIZE = 48, MAX_SIZE = 0x10000, SWEEP_EVERY = 480, STALE = 240 };

typedef struct Entry {
    u64 key;
    u32 size, passes;        /* passes: pictures since the last change */
    int used, live, cut;     /* live: changes faster than the logic; cut: the last change was a jump */
    int moving;              /* the last change came a logic frame after the one before (extrapolate guesses on only then) */
    u64 seen;                /* the picture it was last read in */
    u8 *last, *prev;         /* (size bytes each; one allocation with at and fast) */
    u32 *at;                 /* each word's picture of its last change (pictures, low 32 bits) */
    u8 *fl;                  /* each word's W_ flags, as of its last change */
    u32 slow_at;             /* the last picture a word of it changed at the logic's pace (blendable until a logic frame on) */
} Entry;
enum { W_FAST = 1, W_MOVING = 2, W_POSE = 4 };   /* (W_POSE: this picture's output has its bone's pose) */
static Entry table[ENTRIES];
static u32 entries;
static u64 occ_key[OCC]; static u32 occ_n[OCC], occ_gen[OCC], gen = 1;
static u64 draw_now, draw_id_now, pictures;   /* (draw_id_now: the draw's kind, before its count in the picture) */
static int active;           /* this picture: blend (motion on and frame_rate above 60) */
static SRWLOCK marks_lock = SRWLOCK_INIT;
static u64 mark_at[MARKS], marks_in, marks_out;
static u8 scratch[MAX_SIZE], out[MAX_SIZE];
static u8 grp_ok[MAX_SIZE / 16 + 1];   /* (motion_block: each matrix or row of the buffer, whether it blends) */
/* (per kind, [0] a draw's, [1] a launch's - the fighters' skinning: seen with a history, its history started, blended,
 * left alone as faster than the logic, as a cut, as still, and none of its words to blend; and the pictures with a launch) */
enum { K_SEEN, K_FRESH, K_BLEND, K_FAST, K_CUT, K_STILL, K_NONE, K_N };
static u64 kind_stat[2][K_N], launch_pictures, launch_pic_was, gap_hist[10];   /* (gap_hist: launches' words, pictures between changes) */
static u64 stat_blended, stat_live, stat_cut, stat_words;   /* (stat_words: blended though others in the buffer change faster) */

static u64 mix(u64 h, u64 v) { h ^= v + 0x9e3779b97f4a7c15ull + (h << 6) + (h >> 2); return h * 0xff51afd7ed558ccdull ^ (h >> 29); }

static void decide(void) { active = display_motion() != 0 && rt_refresh_mult > 1; }
int motion_active(void) { return active; }

/* (the game's thread, QUEUE_BUFFER) a picture queued */
void motion_frame(u64 mark) {
    AcquireSRWLockExclusive(&marks_lock);
    if (marks_in - marks_out < MARKS) mark_at[marks_in++ % MARKS] = mark;
    ReleaseSRWLockExclusive(&marks_lock);
}

/* Entries no draw has read for a while: freed, and the table built again from the rest. (Until 2026-11-28 a freed
 * entry stayed a tombstone, used -1, for good: find() stops a search only at a slot never used, so as the sweeps went on
 * the table filled with tombstones and every key not in it - each new effect's draw: a KO's confetti, the Smash Ball,
 * items, a zoomed-out camera's extra draws - looked at all 16384 slots, ~1 MB, for each of its constant buffers. A
 * play.log of an offline 240 fight: the drawing thread's constant-buffer work 1.3 us a buffer at the start, 16 us five
 * minutes on, the thread busy all the time and the pictures down to 78 a second - the logic, a quarter of them, in slow
 * motion. Rebuilt here every sweep: no tombstones, and a miss stops at the first empty slot again.) */
enum { PROBES = 64 };   /* (a search's longest run: past it the key is taken as not kept - drawn as the game's own) */
static Entry rebuilt[ENTRIES];
static void sweep(void) {
    u32 kept = 0;
    memset(rebuilt, 0, sizeof rebuilt);
    for (u32 i = 0; i < ENTRIES; i++) {
        Entry *e = &table[i];
        if (e->used != 1) continue;
        if (pictures - e->seen > STALE) { free(e->last); continue; }
        u32 j = (u32)(e->key >> 17) & (ENTRIES - 1);
        u32 run = 0;
        while (rebuilt[j].used && run < PROBES) { j = (j + 1) & (ENTRIES - 1); run++; }   /* (fewer than ENTRIES * 3 / 4 live: room) */
        if (run >= PROBES) { free(e->last); continue; }   /* (find() would not reach it: its history starts again) */
        rebuilt[j] = *e;
        kept++;
    }
    memcpy(table, rebuilt, sizeof table);
    entries = kept;
}

static void picture_done(void) {
    pictures++;
    gen++;
    if (pictures % SWEEP_EVERY == 0) {
        sweep();
        static u64 said;
        if (active && pictures - said >= 240 * 60) {
            said = pictures;
            fprintf(stderr, "[motion] %s: %llu buffers blended (%llu of them beside words faster than the logic), %llu left alone "
                            "(faster than the logic), %llu jumps drawn as they are; %u kept\n",
                    display_motion() == 2 ? "extrapolate" : "interpolate", (unsigned long long)stat_blended, (unsigned long long)stat_words,
                    (unsigned long long)stat_live, (unsigned long long)stat_cut, entries);
            for (int k = 0; k < 2; k++) {
                u64 *q = kind_stat[k];
                fprintf(stderr, "[motion] %s: %llu seen, %llu started, %llu blended; left alone %llu faster, %llu cut, %llu still, %llu nothing to blend%s",
                        k ? "skinning launches' buffers" : "draws' buffers", (unsigned long long)q[K_SEEN], (unsigned long long)q[K_FRESH],
                        (unsigned long long)q[K_BLEND], (unsigned long long)q[K_FAST], (unsigned long long)q[K_CUT],
                        (unsigned long long)q[K_STILL], (unsigned long long)q[K_NONE], k ? "" : "\n");
                if (k) {
                    fprintf(stderr, " (in %llu pictures); their words' changes, pictures apart:", (unsigned long long)launch_pictures);
                    for (int g = 0; g < 10; g++) fprintf(stderr, " %d%s:%llu", g, g == 9 ? "+" : "", (unsigned long long)gap_hist[g]);
                    fputc('\n', stderr);
                    memset(gap_hist, 0, sizeof gap_hist);
                }
                memset(q, 0, sizeof kind_stat[k]);
            }
            launch_pictures = 0;
        }
    }
    int was = active;
    decide();
    if (was != active) fprintf(stderr, "[motion] %s\n", active ? (display_motion() == 2 ? "on: the in-between pictures extrapolated" : "on: the in-between pictures interpolated")
                                                              : "off");
}

/* (the GPU thread, before submission number jobs_done) the pictures whose submissions have all run */
void motion_job_done(u64 jobs_done) {
    static int first = 1;
    if (first) { first = 0; decide(); }
    for (;;) {
        AcquireSRWLockExclusive(&marks_lock);
        int ready = marks_out < marks_in && (i64)(jobs_done - mark_at[marks_out % MARKS]) >= 0;
        if (ready) marks_out++;
        ReleaseSRWLockExclusive(&marks_lock);
        if (!ready) return;
        picture_done();
    }
}

/* (the GPU thread) a draw: the buffers asked for next are its */
void motion_draw(u64 vs, u64 ps, u64 data, u32 count, u64 target) {
    if (!active) return;
    u64 id = mix(mix(mix(mix(vs, ps), data), count), target);
    u32 i = (u32)(id >> 13) & (OCC - 1);
    for (u32 probes = 0; occ_gen[i] == gen && occ_key[i] != id && probes < OCC; probes++) i = (i + 1) & (OCC - 1);
    if (occ_gen[i] != gen) { occ_gen[i] = gen; occ_key[i] = id; occ_n[i] = 0; }
    draw_id_now = id;
    draw_now = mix(id, ++occ_n[i]);
}
void motion_dispatch(u64 program) { motion_draw(program, 0xC0C0, 0, 0, 0); }
/* (a launch known by the buffers it only reads, too: gpu_vk.c's skinning launches, the mesh each skins) */
void motion_dispatch_mesh(u64 program, u64 mesh) { motion_draw(program, 0xC0C0, mesh, 0, 0); }

static Entry *find(u64 key, int make) {
    u32 i = (u32)(key >> 17) & (ENTRIES - 1), free_at = ~0u;
    for (u32 probes = 0; probes < PROBES; probes++, i = (i + 1) & (ENTRIES - 1)) {
        Entry *e = &table[i];
        if (e->used == 1 && e->key == key) return e;
        if (e->used != 1 && free_at == ~0u) free_at = i;
        if (e->used == 0) break;   /* (never used: the key is not further on) */
    }
    if (!make || free_at == ~0u || entries >= ENTRIES * 3 / 4) return NULL;
    Entry *e = &table[free_at];
    memset(e, 0, sizeof *e);
    e->used = 1; e->key = key;
    entries++;
    return e;
}

/* A word moved by a small step: both ordinary floats (or zero), the difference small beside them. */
static __attribute__((unused)) int smooth(u32 a, u32 b) {
    if (((a & 0x7f800000u) == 0 && (a & 0x7fffffffu)) || ((b & 0x7f800000u) == 0 && (b & 0x7fffffffu))) return 0;   /* (an integer's bits) */
    float x, y;
    memcpy(&x, &a, 4); memcpy(&y, &b, 4);
    if (!isfinite(x) || !isfinite(y)) return 0;
    float m = fabsf(x) > fabsf(y) ? fabsf(x) : fabsf(y), d = fabsf(x - y);
    return m < 1e7f && (d <= 0.25f * m || d < 1e-3f);
}

/* (2026-11-29, later: the draws' buffers too - a fighter's own matrices are theirs, and with a third of their words through
 * zero a turning fighter's draw was a cut, drawn as the game's newest while the rest lagged it: with interpolate the parts
 * of one fighter a logic frame apart, the owner's "extrapolate looks better"; smooth() is no longer used.) */
/* A bone's word moved by a small step (a skinning launch's buffers: 3x4 matrices). smooth() asks a step of a quarter of
 * the value - and a rotation's entries pass through zero as a bone turns: at normal speed a fighter's bones turned far
 * enough in a logic frame that a third of the words read as jumps, the whole buffer as a cut, and fighters were drawn at
 * 60 (at training's 2/3 speed, smaller steps: blended - the owner's test, 2026-11-29). Here a step up to a quarter of the
 * value or of 1, whichever is more: a turn of up to ~15 degrees a logic frame, a move of a quarter of a unit near the
 * origin; a part shown by scaling it from 0 to 1 (Steve's faces) is still a jump. */
static int bone_smooth(u32 a, u32 b) {
    if (((a & 0x7f800000u) == 0 && (a & 0x7fffffffu)) || ((b & 0x7f800000u) == 0 && (b & 0x7fffffffu))) return 0;
    float x, y;
    memcpy(&x, &a, 4); memcpy(&y, &b, 4);
    if (!isfinite(x) || !isfinite(y)) return 0;
    float m = fabsf(x) > fabsf(y) ? fabsf(x) : fabsf(y), d = fabsf(x - y);
    return m < 1e7f && d <= 0.25f * (m > 1 ? m : 1);
}

/* A bone as a pose (2026-11-29): a skinning launch's 3x4 matrix taken apart - rotation (a quaternion), scale (each
 * column's length) and translation - so that a fast turn blends as a turn. Blended word by word, a matrix turning far in a
 * logic frame shrinks and skews between its two states, and until now such a turn was not blended at all (Mario's
 * backflip, his fingers: steps at 60 and warps, the owner's 240 fps clip). 0: not a bone's matrix (other data: blended
 * word by word, as before). */
typedef struct Pose { float q[4], s[3], t[3]; } Pose;
static int pose_of(const u32 *w, Pose *p) {
    float m[12];
    memcpy(m, w, sizeof m);
    for (int i = 0; i < 12; i++) if (!isfinite(m[i]) || fabsf(m[i]) > 1e6f) return 0;
    float r[3][3];
    for (int c = 0; c < 3; c++) {
        float s = sqrtf(m[c] * m[c] + m[4 + c] * m[4 + c] + m[8 + c] * m[8 + c]);
        if (s < 1e-4f || s > 1e4f) return 0;
        p->s[c] = s;
        for (int k = 0; k < 3; k++) r[k][c] = m[k * 4 + c] / s;
    }
    for (int a = 0; a < 3; a++)   /* (its columns at right angles: a rotation, not a shear or other numbers) */
        for (int b = a + 1; b < 3; b++)
            if (fabsf(r[0][a] * r[0][b] + r[1][a] * r[1][b] + r[2][a] * r[2][b]) > 0.03f) return 0;
    float det = r[0][0] * (r[1][1] * r[2][2] - r[1][2] * r[2][1]) - r[0][1] * (r[1][0] * r[2][2] - r[1][2] * r[2][0]) +
                r[0][2] * (r[1][0] * r[2][1] - r[1][1] * r[2][0]);
    if (det < 0.9f || det > 1.1f) return 0;
    float tr = r[0][0] + r[1][1] + r[2][2], *q = p->q;
    if (tr > 0) {
        float s = sqrtf(tr + 1) * 2;
        q[3] = 0.25f * s; q[0] = (r[2][1] - r[1][2]) / s; q[1] = (r[0][2] - r[2][0]) / s; q[2] = (r[1][0] - r[0][1]) / s;
    } else if (r[0][0] > r[1][1] && r[0][0] > r[2][2]) {
        float s = sqrtf(1 + r[0][0] - r[1][1] - r[2][2]) * 2;
        q[3] = (r[2][1] - r[1][2]) / s; q[0] = 0.25f * s; q[1] = (r[0][1] + r[1][0]) / s; q[2] = (r[0][2] + r[2][0]) / s;
    } else if (r[1][1] > r[2][2]) {
        float s = sqrtf(1 + r[1][1] - r[0][0] - r[2][2]) * 2;
        q[3] = (r[0][2] - r[2][0]) / s; q[0] = (r[0][1] + r[1][0]) / s; q[1] = 0.25f * s; q[2] = (r[1][2] + r[2][1]) / s;
    } else {
        float s = sqrtf(1 + r[2][2] - r[0][0] - r[1][1]) * 2;
        q[3] = (r[1][0] - r[0][1]) / s; q[0] = (r[0][2] + r[2][0]) / s; q[1] = (r[1][2] + r[2][1]) / s; q[2] = 0.25f * s;
    }
    for (int k = 0; k < 3; k++) p->t[k] = m[k * 4 + 3];
    return 1;
}
/* The turn between two poses (radians, the shorter way), and whether a logic frame's step from a to b is a move: a turn
 * under 100 degrees, a scale and a translation that change by a step and not a jump. -1: not both bones' matrices. */
static float pose_dot(const Pose *a, const Pose *b) { return a->q[0] * b->q[0] + a->q[1] * b->q[1] + a->q[2] * b->q[2] + a->q[3] * b->q[3]; }
static int pose_step(const u32 *from, const u32 *to) {
    Pose a, b;
    if (!pose_of(from, &a) || !pose_of(to, &b)) return -1;
    float d = fabsf(pose_dot(&a, &b));
    if (d > 1) d = 1;
    if (2 * acosf(d) > 1.745f) return 0;
    for (int k = 0; k < 3; k++) {
        float m = fmaxf(fabsf(a.t[k]), fabsf(b.t[k]));
        if (fabsf(b.t[k] - a.t[k]) > fmaxf(0.25f * m, 8.0f)) return 0;
        if (fabsf(b.s[k] - a.s[k]) > 0.25f * fmaxf(a.s[k], b.s[k])) return 0;
    }
    return 1;
}
/* The pose f of the way from a to b (f past 1: carried on, extrapolate) into 12 words; 0 when either is not a bone's. */
static int pose_blend(const u32 *from, const u32 *to, float f, u32 *outw) {
    Pose a, b;
    if (!pose_of(from, &a) || !pose_of(to, &b)) return 0;
    float d = pose_dot(&a, &b), sign = 1;
    if (d < 0) { d = -d; sign = -1; }
    if (d > 1) d = 1;
    float th = acosf(d), wa, wb;
    if (th < 1e-4f) { wa = 1 - f; wb = f; }
    else { float st = sinf(th); wa = sinf((1 - f) * th) / st; wb = sinf(f * th) / st; }
    float q[4], n = 0;
    for (int k = 0; k < 4; k++) { q[k] = wa * a.q[k] + wb * sign * b.q[k]; n += q[k] * q[k]; }
    if (n < 1e-8f) return 0;
    n = 1 / sqrtf(n);
    for (int k = 0; k < 4; k++) q[k] *= n;
    float x = q[0], y = q[1], z = q[2], w = q[3];
    float r[3][3] = {{1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)},
                     {2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)},
                     {2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)}};
    float m[12];
    for (int row = 0; row < 3; row++) {
        for (int c = 0; c < 3; c++) m[row * 4 + c] = r[row][c] * (a.s[c] + (b.s[c] - a.s[c]) * f);
        m[row * 4 + 3] = a.t[row] + (b.t[row] - a.t[row]) * f;
    }
    memcpy(outw, m, sizeof m);
    return 1;
}

/* A skinning launch's buffer: the history it continues (2026-11-29). Launches of the same program on the same mesh - the
 * same fighter more than once (a ditto, a Steve against three Steves) - are told apart only by their order in the picture,
 * and that order changes: each bank of such a launch takes, of the histories of its kind not read yet this picture, the
 * one its bytes are nearest (a sample of its words), or a new one. Draws keep their order's: theirs stays put. */
enum { CANDIDATES = 16, SAMPLE = 64 };
static Entry *pick(u32 bank, u32 size) {
    const u32 *now = (const u32 *)scratch;
    u32 n = size / 4, step = n > SAMPLE ? n / SAMPLE : 1;
    Entry *best = NULL;
    u64 fresh = 0;
    float best_d = 3e38f;
    for (u32 c = 1; c <= CANDIDATES; c++) {
        u64 key = mix(mix(draw_id_now, c), (u64)1 << 8 | bank);
        Entry *e = find(key, 0);
        if (!e) { if (!fresh) fresh = key; continue; }
        if (e->seen == pictures) continue;   /* (another launch's already, this picture) */
        float d = 1e30f;
        if (e->size == size && e->last) {
            const u32 *last = (const u32 *)e->last;
            d = 0;
            for (u32 k = 0; k < n; k += step) {
                if (now[k] == last[k]) continue;
                float x, y;
                memcpy(&x, &now[k], 4); memcpy(&y, &last[k], 4);
                d += isfinite(x) && isfinite(y) ? fabsf(x - y) / (1 + fabsf(y)) : 1;
            }
        }
        if (d < best_d) { best_d = d; best = e; }
    }
    if (best && (best_d < 1e30f || !fresh)) return best;
    return fresh ? find(fresh, 1) : NULL;
}

/* (the GPU thread) one constant buffer of the current draw (compute 0) or launch (compute 1): the bytes to draw with
 * instead of the game's (valid until the next call), or NULL for the game's own. */
const void *motion_block(int compute, u32 bank, u32 tex_bank, u64 va, u32 size, void (*read)(u64, u32, void *)) {
    if (!active || !va || bank == 0 || (!compute && bank == tex_bank) || size < MIN_SIZE || size > (compute ? MAX_SIZE : 0x4000u) || (size & 3)) return NULL;   /* (draws: as before; launches' bones may be larger) */
    Entry *e;
    if (compute) {   /* (its bytes first: they choose its history) */
        read(va, size, scratch);
        if (!(e = pick(bank, size))) return NULL;
    } else {
        if (!(e = find(mix(draw_now, (u64)compute << 8 | bank), 1))) return NULL;
        read(va, size, scratch);
    }
    e->seen = pictures;
    u32 n = size / 4, pic = (u32)pictures;
    u64 *ks = kind_stat[compute ? 1 : 0];
    if (compute && launch_pic_was != pictures) { launch_pic_was = pictures; launch_pictures++; }
    if (e->size != size || !e->last) {   /* new, or another size: its history starts here */
        free(e->last);
        e->last = malloc((size_t)size * 3 + n);
        if (!e->last) { e->prev = NULL; e->at = NULL; e->fl = NULL; e->size = 0; return NULL; }
        e->prev = e->last + size; e->at = (u32 *)(e->prev + size); e->fl = (u8 *)(e->at + n);
        memcpy(e->last, scratch, size); memcpy(e->prev, scratch, size);
        for (u32 k = 0; k < n; k++) { e->at[k] = pic; e->fl[k] = W_FAST; }
        e->size = size; e->passes = 0; e->live = 1; e->cut = 0; e->moving = 0; e->slow_at = pic - 0x10000u;
        ks[K_FRESH]++;
        return NULL;
    }
    ks[K_SEEN]++;
    float per = rt_passes_per_logic > 1 ? rt_passes_per_logic : (float)rt_refresh_mult;
    const u32 *now = (const u32 *)scratch;
    u32 *last = (u32 *)e->last, *prev = (u32 *)e->prev;
    /* Each word on its own (2026-11-29): until then a buffer that changed sooner than a logic frame after its last change
     * was left alone whole - and a character's buffers carry, beside the bones and matrices that move with the logic,
     * words the game changes every picture (a shader's clock, a blink): every fighter drawn at 60 while the camera and
     * the stage moved at 240. Now a word that changed sooner than a logic frame after its own last change is drawn as it
     * is (W_FAST), and the rest blend between their own last two values, each from its own change. */
    if (memcmp(scratch, e->last, size)) {   /* a change: the game's newest state */
        u32 changed = 0, jumps = 0;
        u32 G = compute ? 12 : 4;
        for (u32 g = 0; g * G < n; g++) grp_ok[g] = 1;
        for (u32 g = 0; g * G < n; g++) {   /* (a launch's bone: a step if its pose moved by one; other data word by word) */
            u32 k0 = g * G, k1 = k0 + G < n ? k0 + G : n, ch = 0, bad = 0;
            for (u32 k = k0; k < k1; k++) if (now[k] != last[k]) { ch++; bad += !bone_smooth(last[k], now[k]); }
            if (!ch) continue;
            int step = compute && k1 - k0 == 12 ? pose_step(last + k0, now + k0) : -1;
            if (step == 1) bad = 0;
            else if (step == 0) bad = ch;
            changed += ch; jumps += bad;
            if (bad) grp_ok[g] = 0;
        }
        e->live = (float)(e->passes + 1) < per * 0.75f;   /* (the buffer changed again sooner than a logic frame lasts) */
        e->moving = (float)(e->passes + 1) <= per * 1.25f;  /* (and changed a logic frame before too: in motion, not a step from rest) */
        e->cut = jumps * 3 > changed;
        /* (a matrix blends whole or not at all, 2026-11-29: each word deciding alone, a fast turn - Sora's hands - blended
         * some entries of a bone's matrix and drew others as they were, a matrix no rotation makes: the hands warped. A
         * launch's bones are 3x4 matrices from the buffer's start (12 words); a draw's buffers are taken by 4-word rows.) */
        for (u32 k = 0; k < n; k++)
            if (now[k] != last[k] && (float)(pic - e->at[k]) < per * 0.75f) grp_ok[k / G] = 0;
        for (u32 k = 0; k < n; k++) {
            if (now[k] == last[k]) continue;
            u32 gap = pic - e->at[k];
            u8 fl = 0;
            if (compute && k % 4 == 0) gap_hist[gap < 9 ? gap : 9]++;   /* (the launches' words: 4 apart at 240, as they should) */
            if ((float)gap < per * 0.75f) fl |= W_FAST;
            if ((float)gap <= per * 1.25f) fl |= W_MOVING;
            int blendable = !e->cut && !(fl & W_FAST) && grp_ok[k / G];
            prev[k] = blendable ? last[k] : now[k];   /* (a jump, a cut, a fast word: nothing to blend from) */
            last[k] = now[k];
            e->at[k] = pic;
            e->fl[k] = fl;
            if (blendable) e->slow_at = pic;
        }
        e->passes = 0;
    } else e->passes++;
    if ((float)(pic - e->slow_at) >= per) {   /* (nothing of it moving at the logic's pace now) */
        if (e->live) stat_live++;
        else if (e->cut) stat_cut++;
        ks[e->live ? K_FAST : e->cut ? K_CUT : K_STILL]++;
        return NULL;
    }
    int extrapolate = display_motion() == 2;
    u32 *o = (u32 *)out, blended = 0;
    if (compute)   /* (a launch's bones turned as poses; what is not a bone's matrix goes on word by word below) */
        for (u32 k0 = 0; k0 + 12 <= n; k0 += 12) {
            u32 from[12], k1 = k0 + 12, moving = 0;
            float a = 0;
            for (u32 k = k0; k < k1; k++) {
                from[k - k0] = last[k];
                if (prev[k] == last[k] || (e->fl[k] & W_FAST) || !(e->fl[k] & W_MOVING)) continue;
                float ak = (float)(pic - e->at[k]) / per;
                if (ak >= 1 || (extrapolate && ak <= 0)) continue;
                from[k - k0] = prev[k]; a = ak; moving++;
            }
            if (!moving) continue;
            if (pose_blend(from, last + k0, extrapolate ? 1 + a : a, o + k0)) {
                blended++;
                for (u32 k = k0; k < k1; k++) e->fl[k] |= W_POSE;   /* (done: the words below leave it) */
            }
        }
    for (u32 k = 0; k < n; k++) {
        if (e->fl[k] & W_POSE) { e->fl[k] &= ~W_POSE; continue; }
        o[k] = last[k];
        if (prev[k] == last[k] || (e->fl[k] & W_FAST)) continue;
        float a = (float)(pic - e->at[k]) / per;
        if (a >= 1) continue;   /* (the game's own value: a logic frame on) */
        /* (extrapolate: only a word in motion, and only until the next logic frame is due. Until 2026-11-28 a value that
         * stopped stayed drawn a whole step past its last state - a still Steve a few pixels above the block a nil2 put
         * under him, until he moved - and a single step from rest, as when a model shows one of its parts by moving it out
         * of another (Steve's face and eyes swapping expression in a taunt), was carried on past where the game put it:
         * two faces at once. Both draw the game's newest state - never an older one, so no delay is added.) */
        /* (interpolate too blends only a word in motion, 2026-11-29: a single step from rest - a select screen's tile, a
         * preview's pane, a label moved to its new place at once - was drawn sliding from its old place, the panes split
         * and smeared, the owner's video; extrapolate already drew those as they are, and looked right) */
        if (!(e->fl[k] & W_MOVING) || (extrapolate && a <= 0)) continue;
        float p, l, v;
        memcpy(&p, &prev[k], 4); memcpy(&l, &last[k], 4);
        v = extrapolate ? l + (l - p) * a : p + (l - p) * a;
        memcpy(&o[k], &v, 4);
        blended++;
    }
    if (!blended) { ks[K_NONE]++; return NULL; }
    ks[K_BLEND]++;
    stat_blended++;
    if (e->live) stat_words++;
    return out;
}
