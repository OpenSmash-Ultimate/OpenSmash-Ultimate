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
/* (the bones' jumps by what made them one, and those judged against their parents: pose_step_m, bone_step_local) */
enum { J_TURN, J_MOVE, J_SCALE, J_LOCAL, J_N };
static u64 jump_why[J_N];
static int local_jumps_on(void);
/* (tests, 2026-12-04) SSBU_MOTION_SKEL=0: a learned skeleton's joints not used - each bone turned as its own pose;
 * SSBU_MOTION_DRAW_CUT=0: a draw's buffer never cut whole for its jumps - only the matrices and rows that jumped drawn as
 * they are (a fighter's rigid parts, Pac-Man's, were cut whole on fast moves: drawn at 60) */
static int env_flag(const char *name, int def) { const char *v = getenv(name); return v && *v ? *v != '0' : def; }
static int skel_on(void) { static int on = -1; if (on < 0) on = env_flag("SSBU_MOTION_SKEL", 1); return on; }
static int hunt_on(void) { static int on = -1; if (on < 0) on = env_flag("SSBU_MOTION_HUNT", 0); return on; }
static u64 game_skel_blends, gs_gap[10];   /* (launches drawn from a game skeleton, and its palettes' changes' spacing: the minute line) */
static u64 gs_early, gs_early_none, gs_early_bones, gs_early_of, gs_beside;   /* (a game skeleton's palette changed sooner than a logic frame) */
static int gskel_words_on(void) { static int on = -1; if (on < 0) on = env_flag("SSBU_MOTION_GSKEL_WORDS", 1); return on; }
static int draw_cut_on(void) { static int on = -1; if (on < 0) on = env_flag("SSBU_MOTION_DRAW_CUT", 1); return on; }
/* (2026-12-07) A draw's buffer the game rewrites at every picture - an effect's, a particle's: the game moves those at every
 * picture itself - with a few words beside them at the logic's pace, was read, compared and blended at every draw of every
 * picture: on a stage full of particles some 170 thousand draws' buffers a second, 180 MB read, the drawing thread the
 * picture's limit (~200 a second with 240 set; 240 with motion off). After FAST_RUN of its reads in a row changed so, it is
 * drawn as the game's for FAST_SKIP pictures, then read again from scratch. SSBU_MOTION_FAST_SKIP=0: blended as before. */
enum { FAST_RUN = 30, FAST_SKIP = 240 };
static int fast_skip_on(void) { static int on = -1; if (on < 0) on = env_flag("SSBU_MOTION_FAST_SKIP", 1); return on; }

enum { ENTRIES = 1 << 14, OCC = 1 << 14, MARKS = 64, MIN_SIZE = 48, MAX_SIZE = 0x10000, SWEEP_EVERY = 480, STALE = 240 };

typedef struct Entry {
    u64 key;
    u32 size, passes;        /* passes: pictures since the last change */
    int used, live, cut;     /* live: changes faster than the logic; cut: the last change was a jump */
    int moving;              /* the last change came a logic frame after the one before (extrapolate guesses on only then) */
    u64 seen;                /* the picture it was last read in */
    u8 *last, *prev, *older; /* (size bytes each; one allocation with at and fast. older: the bytes before the last change) */
    u32 changed_at;          /* (the picture of the last change) */
    u64 h_last, h_older;     /* (hashes of last and older, kept at each change: a skeleton's blend is known by them) */
    u32 *at;                 /* each word's picture of its last change (pictures, low 32 bits) */
    u8 *fl;                  /* each word's W_ flags, as of its last change */
    u32 slow_at;             /* the last picture a word of it changed at the logic's pace (blendable until a logic frame on) */
    u8 lay, lay_tries; u16 lay_stride, lay_off;   /* (a launch's: its bones' layout, found from its bytes - lay 0 none) */
    u8 dn, dm_known; u16 dm[8];   /* (a draw's: where its rotation matrices start, 3x4 by rows; dm_known: looked for) */
    struct Rig *rig;         /* (a launch's: its skeleton, learned from its bones - rig_step) */
    u32 skip_to;             /* (a draw's: not read until this picture - live_skip below) */
    u32 mat_slow_at;         /* (a draw's: the last picture one of its matrices moved at the logic's pace - fast_skip spares it) */
    u8 mat_ever;             /* (a draw's: one of its matrices has moved at the logic's pace - fast_skip spares it for good) */
    u16 live_run;            /* (pictures in a row it was left alone for changing faster than the logic) */
    u16 fast_run;            /* (a draw's: pictures in a row it changed sooner than a logic frame, blending or not - fast_skip) */
    u8 ever_blended, resync; /* (a word of it ever blended; its history to be taken afresh at its next read) */
    const void *gs;          /* (a launch's: the game skeleton's inverse binds its palette was made with - hle_motion_src.c) */
} Entry;
struct Rig;
static void rig_free(struct Rig **r);
enum { W_FAST = 1, W_MOVING = 2, W_POSE = 4 };   /* (W_POSE: this picture's output has its bone's pose) */
static Entry table[ENTRIES];
static u32 entries;
static u64 occ_key[OCC]; static u32 occ_n[OCC], occ_gen[OCC], gen = 1;
static u64 draw_now, draw_id_now, pictures;   /* (draw_id_now: the draw's kind, before its count in the picture) */
static int active;           /* this picture: blend (motion on and frame_rate above 60) */
static SRWLOCK marks_lock = SRWLOCK_INIT;
static u64 mark_at[MARKS], marks_in, marks_out;
static u8 scratch[MAX_SIZE], out[MAX_SIZE];
static u8 grp_ok[MAX_SIZE / 4 + 2];   /* (groups of 4 words or more) */   /* (motion_block: each matrix or row of the buffer, whether it blends) */
/* (per kind, [0] a draw's, [1] a launch's - the fighters' skinning: seen with a history, its history started, blended,
 * left alone as faster than the logic, as a cut, as still, and none of its words to blend; and the pictures with a launch) */
enum { K_SEEN, K_FRESH, K_BLEND, K_FAST, K_CUT, K_STILL, K_NONE, K_SKIP, K_N };
static u64 kind_stat[2][K_N], launch_pictures, launch_pic_was, gap_hist[10];   /* (gap_hist: launches' words, pictures between changes) */
static u64 stat_blended, stat_live, stat_cut, stat_words;
/* (the launches' buffers by bank and size, logged with the minute line: which are blended, which left alone and why, and
 * of their 16-word groups that changed, how many moved as a pose, were not a matrix, jumped, or changed too fast) */
enum { B_SEEN, B_BLEND, B_FAST, B_CUT, B_STILL, B_NONE, B_GCH, B_GPOSE, B_GNOTM, B_GJUMP, B_GFAST, B_OUTPOSE, B_N };
typedef struct BankStat { u32 bank, size, lay, stride, off; u64 v[B_N]; } BankStat;
static BankStat bank_stat[24];
static BankStat *bank_of(u32 bank, u32 size) {
    for (int i = 0; i < 24; i++) {
        if (bank_stat[i].size == size && bank_stat[i].bank == bank) return &bank_stat[i];
        if (!bank_stat[i].size) { bank_stat[i].bank = bank; bank_stat[i].size = size; return &bank_stat[i]; }
    }
    return NULL;
}
static BankStat bank_dummy;   /* (stat_words: blended though others in the buffer change faster) */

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
        if (pictures - e->seen > STALE) { free(e->last); rig_free(&e->rig); continue; }
        u32 j = (u32)(e->key >> 17) & (ENTRIES - 1);
        u32 run = 0;
        while (rebuilt[j].used && run < PROBES) { j = (j + 1) & (ENTRIES - 1); run++; }   /* (fewer than ENTRIES * 3 / 4 live: room) */
        if (run >= PROBES) { free(e->last); rig_free(&e->rig); continue; }   /* (find() would not reach it: its history starts again) */
        rebuilt[j] = *e;
        kept++;
    }
    memcpy(table, rebuilt, sizeof table);
    entries = kept;
}

static int in_match;
/* (which pictures carry the logic frames' changes: draws' buffers changing, counted by the picture's place in a logic frame
 * - its 2 or 4 pictures at 120 / 240 at normal speed - and the place most of them change at taken; -1: not known, every
 * buffer read) */
static u32 phase_hits[4], logic_period = 1;
static int logic_phase = -1;
static u64 fast_skips, fast_spared;   /* (draws' buffers rewritten at every picture, drawn as the game's for a while: fast_skip_on) */
static u64 block_ns[2], block_calls[2];   /* (the drawing thread's time in motion_block, draws' and launches': the minute line) */
static u64 read_bytes;   /* (the buffers read a 10 s: the memory line) */
static size_t rig_bytes(void);
static void picture_done(void) {
    pictures++;
    gen++;
    { int frame_rate_fighters_on(void); in_match = frame_rate_fighters_on(); }   /* (hle_frame_rate.c) */
    {
        float per = rt_passes_per_logic;
        u32 period = per > 3.99f && per < 4.01f ? 4 : per > 1.99f && per < 2.01f ? 2 : 1;
        if (period != logic_period) { logic_period = period; logic_phase = -1; memset(phase_hits, 0, sizeof phase_hits); }
        if (period > 1 && pictures % 32 == 0) {   /* (the place most changes came at, of the last pictures: 3 in 4 of them or none) */
            u32 best = 0, sum = 0;
            for (u32 i = 0; i < period; i++) { sum += phase_hits[i]; if (phase_hits[i] > phase_hits[best]) best = i; }
            logic_phase = sum >= 16 && phase_hits[best] * 4 >= sum * 3 ? (int)best : -1;
            for (u32 i = 0; i < period; i++) phase_hits[i] /= 2;
        }
    }
    if (pictures % SWEEP_EVERY == 0) {
        sweep();
        static u64 said;
        if (active && pictures - said >= 240 * 10) {
            said = pictures;
            fprintf(stderr, "[motion] %s: %llu buffers blended (%llu of them beside words faster than the logic), %llu left alone "
                            "(faster than the logic), %llu jumps drawn as they are; %u kept\n",
                    display_motion() == 2 ? "extrapolate" : "interpolate", (unsigned long long)stat_blended, (unsigned long long)stat_words,
                    (unsigned long long)stat_live, (unsigned long long)stat_cut, entries);
            {   /* (2026-12-06: the memory its histories hold - Hollow Bastion's intro ran the game's own thread ~40% slower with
                 * motion on, the same code each slower: the processor's cache shared with this is a suspect) */
                u64 hist = 0, rigs = 0, draws = 0, launches = 0;
                for (u32 i = 0; i < ENTRIES; i++) {
                    const Entry *q = &table[i];
                    if (q->used != 1 || !q->last) continue;
                    u64 b = (u64)q->size * 4 + q->size / 4;
                    hist += b;
                    if (q->rig) { rigs += rig_bytes(); launches++; } else draws++;
                }
                fprintf(stderr, "[motion] memory: %.1f MB of buffers' histories (%llu buffers, %llu with a skeleton), %.1f MB of skeletons, "
                                "%.1f MB of tables; the drawing thread read %.1f MB of buffers a second\n",
                        hist / 1048576.0, (unsigned long long)(draws + launches), (unsigned long long)launches, rigs / 1048576.0,
                        (sizeof table + sizeof rebuilt) / 1048576.0, read_bytes / 10.0 / 1048576.0);
                read_bytes = 0;
            }
            fprintf(stderr, "[motion] skinned models drawn from the game's own skeletons (every bone about its joint): %llu launches; "
                            "their palettes' new poses, pictures apart: 1:%llu 2:%llu 3:%llu 4:%llu 5:%llu 6:%llu 7:%llu 8:%llu 9+:%llu\n",
                    (unsigned long long)game_skel_blends, (unsigned long long)gs_gap[1], (unsigned long long)gs_gap[2], (unsigned long long)gs_gap[3],
                    (unsigned long long)gs_gap[4], (unsigned long long)gs_gap[5], (unsigned long long)gs_gap[6], (unsigned long long)gs_gap[7],
                    (unsigned long long)gs_gap[8], (unsigned long long)gs_gap[9]);
            game_skel_blends = 0; memset(gs_gap, 0, sizeof gs_gap);
            fprintf(stderr, "[motion]   palettes changed sooner than a logic frame: %llu, %llu of them with no bone moved (%llu such changes kept "
                            "out of the blend's states, SSBU_MOTION_GSKEL_WORDS); in the rest %.1f%% of the bones moved\n",
                    (unsigned long long)gs_early, (unsigned long long)gs_early_none, (unsigned long long)gs_beside,
                    gs_early_of ? 100.0 * gs_early_bones / gs_early_of : 0.0);
            gs_early = gs_early_none = gs_early_bones = gs_early_of = gs_beside = 0;
            {   void motion_joint_counts(long long *blends, long long *fails);
                static long long jb0, jf0;
                long long jb, jf;
                motion_joint_counts(&jb, &jf);
                fprintf(stderr, "[motion]   of them turned on each bone's joint (its parents known): %lld; not (a bone that would not turn): %lld\n", jb - jb0, jf - jf0);
                {   void motion_joint_snaps(long long *moved, long long *snaps);
                    static long long jm0, js0;
                    long long jm, js;
                    motion_joint_snaps(&jm, &js);
                    void motion_joint_snap_kinds(long long *scale, long long *place);
                    static long long jk0, jp0;
                    long long jk, jp;
                    motion_joint_snap_kinds(&jk, &jp);
                    fprintf(stderr, "[motion]   bones moved on their joints: %lld, %lld of them (%.1f%%) drawn at the newest at once (a part shown or hidden: "
                                    "%lld by its scale, %lld by its place)\n",
                            jm - jm0, js - js0, jm > jm0 ? 100.0 * (js - js0) / (jm - jm0) : 0.0, jk - jk0, jp - jp0);
                    jm0 = jm; js0 = js; jk0 = jk; jp0 = jp; }
                jb0 = jb; jf0 = jf; }
            for (int k = 0; k < 2; k++) {
                u64 *q = kind_stat[k];
                fprintf(stderr, "[motion] %s: %llu seen, %llu started, %llu blended; left alone %llu faster, %llu cut, %llu still, %llu nothing to blend, "
                        "%llu not read (changing every picture, never moving with the logic)%s",
                        k ? "skinning launches' buffers" : "draws' buffers", (unsigned long long)q[K_SEEN], (unsigned long long)q[K_FRESH],
                        (unsigned long long)q[K_BLEND], (unsigned long long)q[K_FAST], (unsigned long long)q[K_CUT],
                        (unsigned long long)q[K_STILL], (unsigned long long)q[K_NONE], (unsigned long long)q[K_SKIP], k ? "" : "\n");
                if (k) {
                    fprintf(stderr, " (in %llu pictures); their words' changes, pictures apart:", (unsigned long long)launch_pictures);
                    for (int g = 0; g < 10; g++) fprintf(stderr, " %d%s:%llu", g, g == 9 ? "+" : "", (unsigned long long)gap_hist[g]);
                    fprintf(stderr, "; bones' and matrices' jumps: %llu turns past 170 degrees, %llu moves, %llu scales (%llu bones that jumped in the model's space judged again on their parents%s)\n",
                            (unsigned long long)jump_why[J_TURN], (unsigned long long)jump_why[J_MOVE], (unsigned long long)jump_why[J_SCALE],
                            (unsigned long long)jump_why[J_LOCAL], local_jumps_on() ? "" : ", SSBU_MOTION_LOCAL_JUMPS=0");
                    memset(jump_why, 0, sizeof jump_why);
                    memset(gap_hist, 0, sizeof gap_hist);
                }
                memset(q, 0, sizeof kind_stat[k]);
            }
            launch_pictures = 0;
            fprintf(stderr, "[motion] the drawing thread's time in it: draws %.1f ms a second (%.2f us each), launches %.1f ms a second (%.2f us each)\n",
                    (double)block_ns[0] / 60e6, block_calls[0] ? (double)block_ns[0] / 1e3 / (double)block_calls[0] : 0,
                    (double)block_ns[1] / 60e6, block_calls[1] ? (double)block_ns[1] / 1e3 / (double)block_calls[1] : 0);
            fprintf(stderr, "[motion]   draws' buffers rewritten at every picture, drawn as the game's for %u pictures: %llu times (SSBU_MOTION_FAST_SKIP=%d); "
                            "spared for a matrix moving with the logic (a camera's, a model's): %llu pictures\n",
                    (unsigned)FAST_SKIP, (unsigned long long)fast_skips, fast_skip_on(), (unsigned long long)fast_spared);
            fast_skips = fast_spared = 0;
            block_ns[0] = block_ns[1] = block_calls[0] = block_calls[1] = 0;
            static int bank_lines = -1;   /* (SSBU_MOTION_STATS=1: a line for each launch buffer's bank and size) */
            if (bank_lines < 0) { const char *v = getenv("SSBU_MOTION_STATS"); bank_lines = v && *v == '1'; }
            for (int i = 0; bank_lines && i < 24 && bank_stat[i].size; i++) {
                u64 *v = bank_stat[i].v;
                if (v[B_SEEN] < 1000) continue;
                fprintf(stderr, "[motion]   launch bank %u size 0x%x (bones: layout %u, every %u words from %u): %llu seen, %llu blended (%llu bones posed), left alone %llu faster, %llu cut, %llu still, "
                                "%llu nothing; groups changed %llu: %llu poses, %llu jumps, %llu not matrices, %llu too fast\n",
                        bank_stat[i].bank, bank_stat[i].size, bank_stat[i].lay, bank_stat[i].stride, bank_stat[i].off, (unsigned long long)v[B_SEEN], (unsigned long long)v[B_BLEND],
                        (unsigned long long)v[B_OUTPOSE], (unsigned long long)v[B_FAST], (unsigned long long)v[B_CUT],
                        (unsigned long long)v[B_STILL], (unsigned long long)v[B_NONE], (unsigned long long)v[B_GCH],
                        (unsigned long long)v[B_GPOSE], (unsigned long long)v[B_GJUMP], (unsigned long long)v[B_GNOTM],
                        (unsigned long long)v[B_GFAST]);
            }
            memset(bank_stat, 0, sizeof bank_stat);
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
/* The menus' programs (2026-11-29): a draw by a vertex program the game used outside a match - the menus, the select
 * screens - is drawn as the game's own in a match too. Those are the 2D ones: the names and the damage shown over the
 * fighters, the HUD; their glyphs are drawn alike and in an order that changes as the text does, so blended each took
 * another's place between two logic frames and the numbers over the fighters flew about (the owner's clip). */
enum { MENU_VS = 4096 };
static u64 menu_vs[MENU_VS];
static int draw_menu;
static int menu_vs_has(u64 vs, int add) {
    u32 i = (u32)(vs >> 7) & (MENU_VS - 1);
    for (u32 k = 0; k < MENU_VS; k++, i = (i + 1) & (MENU_VS - 1)) {
        if (menu_vs[i] == vs) return 1;
        if (!menu_vs[i]) { if (add) menu_vs[i] = vs; return 0; }
    }
    return 0;
}
void motion_draw(u64 vs, u64 ps, u64 data, u32 count, u64 target) {
    if (!active) return;
    draw_menu = 0;
    if (ps != 0xC0C0 && vs) {   /* (not a launch) */
        /* (outside a match with no character skinned lately only: the results screen and the like show the fighters
         * themselves outside a match - taken as the menus', their draws were left at 60 in the next match while their
         * bones blended, and Steve's arms flew off as he ran) */
        if (!in_match && pictures - launch_pic_was > 120) menu_vs_has(vs, 1);
        else draw_menu = menu_vs_has(vs, 0);
    }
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
/* A launch's bones (2026-11-29): 3x4 matrices - three rows of four words, the translation in each row's 4th - one every
 * 12 or 16 words from some start, or 4x4 ones column by column (the translation in words 12-14). Which, is found from each
 * buffer's bytes (layout_find): taking them as 12 words from its start found one bone in four, and as 4x4 rows with a
 * (0 0 0 1) last row none - the log's "not matrices". lay 1: rows (12 words); 2: 16 words by columns. */
static int is_about(float v, float want) { return fabsf(v - want) < 1e-3f; }
static u32 lay_len(int lay) { return lay == 2 ? 16 : 12; }
static int m12_of(const u32 *w, int lay, float *m) {
    if (lay == 1) { memcpy(m, w, 48); return 1; }
    float f[16];
    memcpy(f, w, sizeof f);
    if (!(is_about(f[3], 0) && is_about(f[7], 0) && is_about(f[11], 0) && is_about(f[15], 1))) return 0;
    for (int r = 0; r < 3; r++) { for (int c = 0; c < 3; c++) m[r * 4 + c] = f[c * 4 + r]; m[r * 4 + 3] = f[12 + r]; }
    return 1;
}
static void m12_put(const float *m, int lay, const u32 *like, u32 *w) {
    if (lay == 1) { memcpy(w, m, 48); return; }
    float f[16];
    memcpy(f, like, sizeof f);
    for (int r = 0; r < 3; r++) { for (int c = 0; c < 3; c++) f[c * 4 + r] = m[r * 4 + c]; f[12 + r] = m[r * 4 + 3]; }
    memcpy(w, f, sizeof f);
}
static int pose_of(const float *m, Pose *p) {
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
/* (the bones' jumps by what made them one - a turn past 170 degrees, a move, a scale - and how many were judged against
 * their parents: the skinning launches' minute line) */
static int pose_step_m(const float *ma, const float *mb) {
    Pose a, b;
    if (!pose_of(ma, &a) || !pose_of(mb, &b)) return -1;
    float d = fabsf(pose_dot(&a, &b));
    if (d > 1) d = 1;
    if (2 * acosf(d) > 2.97f) { jump_why[J_TURN]++; return 0; }   /* (past 170 degrees the shorter way may be the wrong one: a jump) */
    for (int k = 0; k < 3; k++) {
        float m = fmaxf(fabsf(a.t[k]), fabsf(b.t[k]));
        if (fabsf(b.t[k] - a.t[k]) > fmaxf(0.25f * m, 8.0f)) { jump_why[J_MOVE]++; return 0; }
        if (fabsf(b.s[k] - a.s[k]) > 0.25f * fmaxf(a.s[k], b.s[k])) { jump_why[J_SCALE]++; return 0; }
    }
    return 1;
}
static int pose_step(const u32 *from, const u32 *to, int lay) {
    float ma[12], mb[12];
    if (!m12_of(from, lay, ma) || !m12_of(to, lay, mb)) return -1;
    return pose_step_m(ma, mb);
}
/* The pose f of the way from a to b (f past 1: carried on, extrapolate) into its 16 words; 0 when either is not a bone's. */
static int pose_blend(const u32 *from, const u32 *to, float f, u32 *outw, int lay) {
    Pose a, b;
    float ma[12], mb[12], m[12];
    if (!m12_of(from, lay, ma) || !m12_of(to, lay, mb) || !pose_of(ma, &a) || !pose_of(mb, &b)) return 0;
    float d = fabsf(pose_dot(&a, &b));
    if (d > 1) d = 1;
    float turn = 2 * acosf(d);
    /* (the matrices blended as they are, 2026-11-29: every vertex goes straight from where one logic frame put it to where
     * the next puts it, so bones that share vertices - a shoulder, an elbow, a wrist - always agree. Turned as a pose (a
     * quaternion, and the translation about the point that moved least) a fast swing kept each bone's shape but not its
     * place: Steve's arm flew off his body in his up tilt and as he ran, Sora's arm stretched - the owner's clips. The
     * price: a bone turning far in a logic frame is drawn a little smaller between the two, for a picture or two.
     * extrapolate: carried on in full under 25 degrees a logic frame, less up to 60, not past it - a matrix carried on
     * grows as it turns.) */
    if (f > 1) {
        float k = (1.047f - turn) / 0.611f;
        f = 1 + (f - 1) * (k < 0 ? 0 : k > 1 ? 1 : k);
    }
    for (int k = 0; k < 12; k++) m[k] = ma[k] + (mb[k] - ma[k]) * f;
    m12_put(m, lay, to, outw);
    return 1;
}

/* (once a picture for each set of bones: a fighter's skinning is several launches - a mesh each - with the same bones,
 * and each learned and blended the whole skeleton again: 9 to 18 times a picture, the drawing thread too slow for 240,
 * the owner's log full of slow passes. Kept by a hash of the bones' bytes, for this picture.) */
enum { MEMOS = 32 };
typedef struct Memo { u64 pic, key; u32 n; void *data; } Memo;
static Memo memos[MEMOS];
static u64 bytes_hash(const void *p, u32 n, u64 h) {
    const u8 *b = (const u8 *)p;
    for (u32 i = 0; i + 8 <= n; i += 8) { u64 v; memcpy(&v, b + i, 8); h = (h ^ v) * 0x100000001b3ull; h ^= h >> 29; }
    return h;
}
static void *memo_get(u64 key, u32 n) {
    for (int i = 0; i < MEMOS; i++)
        if (memos[i].pic == pictures && memos[i].key == key && memos[i].n == n) return memos[i].data;
    return NULL;
}
static void memo_put(u64 key, const void *data, u32 n) {
    Memo *m = &memos[key % MEMOS];
    if (m->n < n || !m->data) { free(m->data); m->data = malloc(n); if (!m->data) { m->n = 0; return; } }
    memcpy(m->data, data, n);
    m->pic = pictures; m->key = key; m->n = n;
}
/* ---- a launch's skeleton, learned from its bones (2026-11-29) ----------------------------------------------------------
 * Blending each bone's matrix on its own - as matrices, or as poses about a guessed point - cannot keep a skeleton whole on
 * a fast move: the bones are the game's finished matrices (the joint's world placement times its bind pose's inverse), and
 * which bone hangs from which, and where they meet, is gone. The owner's clips: arms off the body, coats in shreds. So it
 * is learned back. Of two bones p and c, the change Q = Mp^-1 Mc is the child's local motion seen from the parent, and for a
 * real parent it turns about one fixed point, the joint (the child's place in the bind pose) - whatever the parent and the
 * rest of the body do. For each bone, over its first frames in motion, the earlier bone whose change kept a fixed point
 * best is voted its parent, and the joint is solved for. Then a picture between two logic frames blends each bone's Q -
 * its turn about the joint, as a rotation - and puts it on its parent's blended matrix, root first: the joints stay
 * together, as the game's own skeleton would have them. A bone with no parent found is blended as a matrix, as before. */
enum { RIG_MAX = 512, RIG_LEARN = 48 };
typedef struct Rig {
    u32 nb, frames, ready, size, kept, stored;   /* (size: its buffer's; kept: changes since ready; stored: in the file) */
    i16 par[RIG_MAX], cand[RIG_MAX];
    u16 conf[RIG_MAX];
    u8 bad[RIG_MAX];   /* (changes in a row that did not turn about the joint: 3 and the parent is given up) */
    u32 dropped;
    float N[RIG_MAX][6], r[RIG_MAX][3], x[RIG_MAX][3];   /* (the joint's normal equations, kept with a decay, and the joint) */
} Rig;
static size_t rig_bytes(void) { return sizeof(Rig); }
static void rig_free(struct Rig **r) { free(*r); *r = NULL; }

static void aff_mul(const float *a, const float *b, float *o) {   /* o = a * b (3x4 affine, rows) */
    float t[12];
    for (int i = 0; i < 3; i++) {
        for (int j = 0; j < 3; j++) t[i * 4 + j] = a[i * 4] * b[j] + a[i * 4 + 1] * b[4 + j] + a[i * 4 + 2] * b[8 + j];
        t[i * 4 + 3] = a[i * 4] * b[3] + a[i * 4 + 1] * b[7] + a[i * 4 + 2] * b[11] + a[i * 4 + 3];
    }
    memcpy(o, t, sizeof t);
}
static int aff_inv(const float *m, float *o) {
    float a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
    float A = e * i - f * h, B = f * g - d * i, C = d * h - e * g, det = a * A + b * B + c * C;
    if (fabsf(det) < 1e-12f) return 0;
    float k = 1 / det, r[9] = {A * k, (c * h - b * i) * k, (b * f - c * e) * k, B * k, (a * i - c * g) * k, (c * d - a * f) * k,
                                 C * k, (b * g - a * h) * k, (a * e - b * d) * k};
    for (int x = 0; x < 3; x++) {
        for (int y = 0; y < 3; y++) o[x * 4 + y] = r[x * 3 + y];
        o[x * 4 + 3] = -(r[x * 3] * m[3] + r[x * 3 + 1] * m[7] + r[x * 3 + 2] * m[11]);
    }
    return 1;
}
/* (N += (R - I)'(R - I), r += -(R - I)' t: the joint x with Q x = x, by least squares) */
static void joint_add(float *N, float *r, const float *q, float w) {
    float A[9];
    for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) A[i * 3 + j] = q[i * 4 + j] - (i == j);
    int at = 0;
    for (int i = 0; i < 3; i++)
        for (int j = i; j < 3; j++) N[at++] += w * (A[i] * A[j] + A[3 + i] * A[3 + j] + A[6 + i] * A[6 + j]);
    for (int i = 0; i < 3; i++) r[i] -= w * (A[i] * q[3] + A[3 + i] * q[7] + A[6 + i] * q[11]);
}
static void joint_solve(const float *N, const float *r, float *x) {   /* (N packed 00 01 02 11 12 22, damped) */
    float tr = N[0] + N[3] + N[5], l = 1e-5f * tr + 1e-9f;
    float a = N[0] + l, b = N[1], c = N[2], e = N[3] + l, f = N[4], i = N[5] + l;
    float A = e * i - f * f, B = c * f - b * i, C = b * f - c * e, det = a * A + b * B + c * C;
    if (fabsf(det) < 1e-20f) { x[0] = x[1] = x[2] = 0; return; }
    float k = 1 / det;
    float m[9] = {A, B, C, B, a * i - c * c, b * c - a * f, C, b * c - a * f, a * e - b * b};
    for (int j = 0; j < 3; j++) x[j] = (m[j * 3] * r[0] + m[j * 3 + 1] * r[1] + m[j * 3 + 2] * r[2]) * k;
}
/* How far Q a and Q b are from turning about one point (0: a joint), and that point. */
static float joint_fit(const float *qa, const float *qb, float *x) {
    float N[6] = {0}, r[3] = {0};
    joint_add(N, r, qa, 1); joint_add(N, r, qb, 1);
    joint_solve(N, r, x);
    float res = 0, mag = 0;
    const float *q[2] = {qa, qb};
    for (int s = 0; s < 2; s++)
        for (int i = 0; i < 3; i++) {
            float v = q[s][i * 4] * x[0] + q[s][i * 4 + 1] * x[1] + q[s][i * 4 + 2] * x[2] + q[s][i * 4 + 3] - x[i];
            res += v * v; mag += q[s][i * 4 + 3] * q[s][i * 4 + 3];
        }
    return sqrtf(res) / (sqrtf(mag) + sqrtf(x[0] * x[0] + x[1] * x[1] + x[2] * x[2]) + 1e-2f);
}
static void bone_get(const u32 *w, u32 i, u32 O, u32 S, int lay, float *m) {
    if (!m12_of(w + O + i * S, lay, m)) memcpy(m, w + O + i * S, 48);
}
static float rig_a[RIG_MAX][12], rig_b[RIG_MAX][12], rig_ia[RIG_MAX][12], rig_ib[RIG_MAX][12];
/* Skeletons kept (2026-11-29, the owner's ask): each learned one is written to build/motion_skeletons.bin once its joints
 * have settled, and a launch's bones are first tried against the kept ones of the same size and bone count - the one whose
 * joints their first change turns about (85% of its bones or more) is taken at once, no second of learning in a match.
 * Its joints go on being kept up, and a bone that does not fit is given up as ever. */
#define SKEL_FILE "build/motion_skeletons.bin"
/* (2026-12-01: 256 at most before, and once full a new fighter's skeleton was never kept - learned again in every match,
 * its learning a hitch as the match starts - and never marked settled, so its joints were kept up from every change
 * instead of one in four, a skinning launch's motion work 2 us to 12 us. Now 1024, and once full the oldest kept one
 * makes room.) */
enum { SKEL_MAX = 1024 };
typedef struct Kept { u32 size, nb; i16 par[RIG_MAX]; float x[RIG_MAX][3]; } Kept;
static Kept *kept_skel[SKEL_MAX];
static u32 kept_n, kept_loaded;
static void skel_load(void) {
    if (kept_loaded) return;
    kept_loaded = 1;
    FILE *f = fopen(SKEL_FILE, "rb");
    if (!f) return;
    u32 magic = 0, ver = 0;
    if (fread(&magic, 4, 1, f) == 1 && magic == 0x4C4B534Du && fread(&ver, 4, 1, f) == 1 && ver == 1) {
        Kept k;
        while (kept_n < SKEL_MAX && fread(&k.size, 4, 1, f) == 1 && fread(&k.nb, 4, 1, f) == 1 && k.nb >= 2 && k.nb <= RIG_MAX &&
               fread(k.par, 2, k.nb, f) == k.nb && fread(k.x, 12, k.nb, f) == k.nb) {
            Kept *c = malloc(sizeof *c);
            if (!c) break;
            *c = k;
            kept_skel[kept_n++] = c;
        }
    }
    fclose(f);
    fprintf(stderr, "[motion] %u skeletons kept from earlier matches (%s)\n", kept_n, SKEL_FILE);
}
static void skel_save(void) {
    FILE *f = fopen(SKEL_FILE ".tmp", "wb");
    if (!f) return;
    u32 magic = 0x4C4B534Du, ver = 1;
    fwrite(&magic, 4, 1, f); fwrite(&ver, 4, 1, f);
    for (u32 i = 0; i < kept_n; i++) {
        Kept *k = kept_skel[i];
        fwrite(&k->size, 4, 1, f); fwrite(&k->nb, 4, 1, f); fwrite(k->par, 2, k->nb, f); fwrite(k->x, 12, k->nb, f);
    }
    int ok = fclose(f) == 0;
    remove(SKEL_FILE);
    if (ok) rename(SKEL_FILE ".tmp", SKEL_FILE);
}
/* (how well a kept skeleton fits this change of the bones: the share of its bones with a parent that turned about its joint) */
static float skel_fit(const Kept *k, u32 nb) {
    u32 tried = 0, fit = 0;
    for (u32 c = 0; c < nb; c++) {
        int p = k->par[c];
        if (p < 0 || p >= (int)c) continue;
        float ia[12], ib[12], qa[12], qb[12];
        if (!aff_inv(rig_a[p], ia) || !aff_inv(rig_b[p], ib)) continue;
        aff_mul(ia, rig_a[c], qa); aff_mul(ib, rig_b[c], qb);
        float res = 0, mag = 1e-2f + sqrtf(k->x[c][0] * k->x[c][0] + k->x[c][1] * k->x[c][1] + k->x[c][2] * k->x[c][2]);
        const float *qs[2] = {qa, qb};
        for (int s2 = 0; s2 < 2; s2++)
            for (int i = 0; i < 3; i++) {
                float v = qs[s2][i * 4] * k->x[c][0] + qs[s2][i * 4 + 1] * k->x[c][1] + qs[s2][i * 4 + 2] * k->x[c][2] + qs[s2][i * 4 + 3] - k->x[c][i];
                res += v * v; mag += fabsf(qs[s2][i * 4 + 3]);
            }
        tried++;
        fit += sqrtf(res) <= 0.03f * mag;
    }
    return tried >= 4 ? (float)fit / (float)tried : 0;
}
/* (a change of a launch's bones, from was to now: learning, once a picture for one launch, or the joints kept up) */
static u64 rig_learned_at;
static void rig_step(Entry *e, const u32 *was, const u32 *now, u32 nb, u32 O, u32 S, int lay, u32 size) {
    if (nb < 2 || nb > RIG_MAX) return;
    if (!e->rig) { e->rig = calloc(1, sizeof(Rig)); if (!e->rig) return; e->rig->nb = nb; }
    Rig *g = e->rig;
    if (g->nb != nb) { memset(g, 0, sizeof *g); g->nb = nb; }
    if (g->ready && g->stored && (++g->frames & 3)) return;   /* (settled: its joints kept up from one change in four) */
    static i16 best_of[RIG_MAX];
    u64 lkey = 0;
    int have = 0;
    if (!g->ready) {   /* (another launch of these bones learned from them this picture: its findings) */
        lkey = bytes_hash(now, (O + nb * S) * 4, bytes_hash(was, (O + nb * S) * 4, 0x1ea7ull));
        const i16 *m = memo_get(lkey, nb * 2);
        if (m) { memcpy(best_of, m, nb * 2); have = 1; }
        else if (rig_learned_at == pictures) return;   /* (one skeleton's learning a picture: the drawing thread's time) */
    }
    if (!have) for (u32 i = 0; i < nb; i++) { bone_get(was, i, O, S, lay, rig_a[i]); bone_get(now, i, O, S, lay, rig_b[i]); }
    if (!g->ready && !have && g->frames == 0 && !g->kept) {   /* (a kept skeleton that fits: taken, no learning) */
        g->kept = 1;   /* (tried once) */
        skel_load();
        float best = 0.85f;
        const Kept *take = NULL;
        for (u32 i = 0; i < kept_n; i++)
            if (kept_skel[i]->nb == nb && kept_skel[i]->size == size) { float fit = skel_fit(kept_skel[i], nb); if (fit >= best) { best = fit; take = kept_skel[i]; } }
        if (take) {
            for (u32 c = 0; c < nb; c++) {
                g->par[c] = take->par[c];
                for (int j = 0; j < 3; j++) g->x[c][j] = take->x[c][j];
                const float w = 0.05f;   /* (its joint as a prior, kept up from here as a learned one is) */
                g->N[c][0] = g->N[c][3] = g->N[c][5] = w; g->N[c][1] = g->N[c][2] = g->N[c][4] = 0;
                for (int j = 0; j < 3; j++) g->r[c][j] = w * take->x[c][j];
            }
            g->ready = 1; g->stored = 1; g->size = size; g->kept = 0;
            static int said;
            if (said++ < 8) fprintf(stderr, "[motion] a kept skeleton taken: %u bones, %.0f%% of them fit at once\n", nb, best * 100);
            return;
        }
        g->kept = 0;
    }
    if (!g->ready && have) {
        for (u32 c = 1; c < nb; c++) {
            int best = best_of[c];
            if (best < 0) continue;
            if (g->conf[c] == 0) { g->cand[c] = (i16)best; g->conf[c] = 1; }
            else if (g->cand[c] == best) { if (g->conf[c] < 60000) g->conf[c]++; }
            else g->conf[c]--;
        }
    }
    if (!g->ready && !have) {
        rig_learned_at = pictures;
        best_of[0] = -1;
        for (u32 i = 0; i < nb; i++) {
            if (!aff_inv(rig_a[i], rig_ia[i])) memset(rig_ia[i], 0, 48);
            if (!aff_inv(rig_b[i], rig_ib[i])) memset(rig_ib[i], 0, 48);
        }
        for (u32 c = 1; c < nb; c++) {
            float moved = 0;
            best_of[c] = -1;
            for (int k = 0; k < 12; k++) moved = fmaxf(moved, fabsf(rig_a[c][k] - rig_b[c][k]));
            if (moved < 1e-4f) continue;
            int best = -1;
            float best_res = 0.02f, x[3];
            for (u32 p = 0; p < c; p++) {
                if (rig_ia[p][0] == 0 && rig_ia[p][5] == 0) continue;
                float qa[12], qb[12];
                aff_mul(rig_ia[p], rig_a[c], qa); aff_mul(rig_ib[p], rig_b[c], qb);
                float turn = 0;   /* (the child turned against this bone: its joint can be seen) */
                for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) turn = fmaxf(turn, fabsf(qa[i * 4 + j] - qb[i * 4 + j]));
                if (turn < 2e-3f) continue;
                float res = joint_fit(qa, qb, x);
                if (res < best_res) { best_res = res; best = (int)p; }
            }
            best_of[c] = (i16)best;
            if (best < 0) continue;
            if (g->conf[c] == 0) { g->cand[c] = (i16)best; g->conf[c] = 1; }
            else if (g->cand[c] == best) { if (g->conf[c] < 60000) g->conf[c]++; }
            else g->conf[c]--;
        }
        memo_put(lkey, best_of, nb * 2);
    }
    if (!g->ready) {
        if (++g->frames >= RIG_LEARN) {
            u32 found = 0;
            for (u32 c = 0; c < nb; c++) { g->par[c] = c && g->conf[c] >= 4 ? g->cand[c] : -1; found += g->par[c] >= 0; }
            g->ready = 1;
            static int said;
            if (said++ < 8) fprintf(stderr, "[motion] a skeleton learned: %u bones, %u with their parent and joint found\n", nb, found);
        }
        return;
    }
    /* (ready: the joints kept up from one change in four - a fighter's launches each kept them up at every change, 8 us a
     * launch, a tenth of the drawing thread at 240 with its 300-bone skeletons) */
    for (u32 c = 0; c < nb; c++) {   /* (ready: each bone's joint, from its changes against its parent) */
        int p = g->par[c];
        if (p < 0) continue;
        float ia[12], ib[12], qa[12], qb[12];
        if (!aff_inv(rig_a[p], ia) || !aff_inv(rig_b[p], ib)) continue;
        aff_mul(ia, rig_a[c], qa); aff_mul(ib, rig_b[c], qb);
        /* (still a joint? a parent voted wrong - a sibling, a bone the physics moves - shows here as a change that does not
         * turn about the joint, and a bone blended about the wrong point flies off: three of those in a row and the bone
         * is blended as a matrix instead, as it was before the skeleton) */
        if (g->N[c][0] + g->N[c][3] + g->N[c][5] > 1e-6f) {
            float res = 0, mag = 1e-2f + sqrtf(g->x[c][0] * g->x[c][0] + g->x[c][1] * g->x[c][1] + g->x[c][2] * g->x[c][2]);
            const float *qs[2] = {qa, qb};
            for (int s2 = 0; s2 < 2; s2++)
                for (int i = 0; i < 3; i++) {
                    float v = qs[s2][i * 4] * g->x[c][0] + qs[s2][i * 4 + 1] * g->x[c][1] + qs[s2][i * 4 + 2] * g->x[c][2] + qs[s2][i * 4 + 3] - g->x[c][i];
                    res += v * v; mag += fabsf(qs[s2][i * 4 + 3]);
                }
            if (sqrtf(res) > 0.03f * mag) { if (++g->bad[c] >= 3) { g->par[c] = -1; g->dropped++; continue; } }
            else g->bad[c] = 0;
        }
        for (int k = 0; k < 6; k++) g->N[c][k] *= 0.97f;
        for (int k = 0; k < 3; k++) g->r[c][k] *= 0.97f;
        joint_add(g->N[c], g->r[c], qa, 1); joint_add(g->N[c], g->r[c], qb, 1);
        joint_solve(g->N[c], g->r[c], g->x[c]);
    }
    for (u32 c = 0; c < nb; c++) {   /* (a root: turned about the middle of its children's joints - on the body - moved straight) */
        if (g->par[c] >= 0) continue;
        float sum[3] = {0, 0, 0};
        u32 kids = 0;
        for (u32 k = c + 1; k < nb; k++)
            if (g->par[k] == (int)c) { for (int j = 0; j < 3; j++) sum[j] += g->x[k][j]; kids++; }
        for (int j = 0; j < 3; j++) g->x[c][j] = kids ? sum[j] / (float)kids : 0;
    }
    if (!g->stored && ++g->kept >= 120) {   /* (settled: kept for the next matches) */
        g->stored = 1;
        skel_load();
        for (u32 i = 0; i < kept_n; i++)   /* (one like it kept already - this fighter's other launches: not again) */
            if (kept_skel[i]->nb == nb && kept_skel[i]->size == size &&
                (!memcmp(kept_skel[i]->par, g->par, nb * sizeof *g->par) || skel_fit(kept_skel[i], nb) >= 0.85f)) return;
        /* (2026-12-01: the same parents as a kept one is the same skeleton - the fit alone, against bones another launch
         * may have left in rig_a/rig_b, let the same 28-bone skeleton be kept five times a match, the file written each time) */
        Kept *k = malloc(sizeof *k);
        if (k) {
            k->size = size; k->nb = nb;
            for (u32 c = 0; c < nb; c++) { k->par[c] = g->par[c]; for (int j = 0; j < 3; j++) k->x[c][j] = g->x[c][j]; }
            skel_load();
            if (kept_n >= SKEL_MAX) {   /* (full: the oldest kept one makes room) */
                free(kept_skel[0]);
                memmove(kept_skel, kept_skel + 1, (SKEL_MAX - 1) * sizeof *kept_skel);
                kept_n = SKEL_MAX - 1;
            }
            kept_skel[kept_n++] = k;
            skel_save();
            fprintf(stderr, "[motion] a skeleton kept (%u bones): %u in %s\n", nb, kept_n, SKEL_FILE);
        }
    }
}
/* Q blended f of the way from qa to qb as a turn about the joint x (scale blended, and what of Q is not a turn about x
 * blended straight, so both ends are exact). */
static void q_blend(const float *qa, const float *qb, const float *x, float f, float *o) {
    float m3[12] = {0};
    int ok = 0;
    {
        Pose pa, pb;
        if (pose_of(qa, &pa) && pose_of(qb, &pb)) {
            float d = pose_dot(&pa, &pb), sign = 1;
            if (d < 0) { d = -d; sign = -1; }
            if (d > 1) d = 1;
            float th = acosf(d), wa_, wb_;
            if (th < 1e-4f) { wa_ = 1 - f; wb_ = f; } else { float st = sinf(th); wa_ = sinf((1 - f) * th) / st; wb_ = sinf(f * th) / st; }
            float q[4], n = 0;
            for (int k = 0; k < 4; k++) { q[k] = wa_ * pa.q[k] + wb_ * sign * pb.q[k]; n += q[k] * q[k]; }
            if (n > 1e-8f) {
                n = 1 / sqrtf(n);
                float X = q[0] * n, Y = q[1] * n, Z = q[2] * n, W = q[3] * n;
                float r[3][3] = {{1 - 2 * (Y * Y + Z * Z), 2 * (X * Y - Z * W), 2 * (X * Z + Y * W)},
                                 {2 * (X * Y + Z * W), 1 - 2 * (X * X + Z * Z), 2 * (Y * Z - X * W)},
                                 {2 * (X * Z - Y * W), 2 * (Y * Z + X * W), 1 - 2 * (X * X + Y * Y)}};
                for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m3[i * 4 + j] = r[i][j] * (pa.s[j] + (pb.s[j] - pa.s[j]) * f);
                ok = 1;
            }
        }
    }
    if (!ok) for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m3[i * 4 + j] = qa[i * 4 + j] + (qb[i * 4 + j] - qa[i * 4 + j]) * f;
    for (int i = 0; i < 3; i++) {
        float ra = qa[i * 4] * x[0] + qa[i * 4 + 1] * x[1] + qa[i * 4 + 2] * x[2] + qa[i * 4 + 3] - x[i];
        float rb = qb[i * 4] * x[0] + qb[i * 4 + 1] * x[1] + qb[i * 4 + 2] * x[2] + qb[i * 4 + 3] - x[i];
        m3[i * 4 + 3] = x[i] - (m3[i * 4] * x[0] + m3[i * 4 + 1] * x[1] + m3[i * 4 + 2] * x[2]) + ra + (rb - ra) * f;
    }
    memcpy(o, m3, 48);
}
static float rig_out[RIG_MAX][12];
/* (a picture between two logic frames: every bone of a learned skeleton blended, root first, into o's words; f[i] each
 * bone's way from from-words to last-words, -1 for a bone not moving. 0: not done - the bones as before) */
static int rig_blend(const Entry *e, const u32 *from, const u32 *last, const float *f, u32 O, u32 S, int lay, u32 *o) {
    const Rig *g = e->rig;
    u32 nb = g->nb;
    for (u32 i = 0; i < nb; i++) {
        float a[12], b[12];
        bone_get(from, i, O, S, lay, a); bone_get(last, i, O, S, lay, b);
        int p = g->par[i];
        if (f[i] < 0) { memcpy(rig_out[i], b, 48); continue; }   /* (not moving: the game's own, as its world matrix is) */
        if (p < 0) { for (int k = 0; k < 12; k++) rig_out[i][k] = a[k] + (b[k] - a[k]) * f[i]; continue; }   /* (a root, or a bone without
                    * its parent: as a matrix - turned about a guessed point, one hanging from a parent not found swung about the
                    * model's origin, and Richter's and Sora's parts flew off) */
        float pa[12], pb[12], ia[12], ib[12], qa[12], qb[12], q[12];
        bone_get(from, (u32)p, O, S, lay, pa); bone_get(last, (u32)p, O, S, lay, pb);
        if (!aff_inv(pa, ia) || !aff_inv(pb, ib)) { if (f[i] >= 0) for (int k = 0; k < 12; k++) rig_out[i][k] = a[k] + (b[k] - a[k]) * f[i]; continue; }
        aff_mul(ia, a, qa); aff_mul(ib, b, qb);
        q_blend(qa, qb, g->x[i], f[i], q);
        aff_mul(rig_out[p], q, rig_out[i]);   /* (on its parent's blended matrix: the joint where the parent puts it) */
    }
    for (u32 i = 0; i < nb; i++) m12_put(rig_out[i], lay, last + O + i * S, o + O + i * S);
    return 1;
}

/* A bone's step judged against its parent (2026-11-30): a learned skeleton's bone i, as it sits on its parent before and
 * after the change. Judged in the model's own space, a fast swing - Pac-Man's smash attacks, a spin - can move a hand's or
 * a foot's matrix more than 8 units in a logic frame though each joint turned only a little: a jump, and the whole
 * skeleton drawn at 60 for that frame, while at training's 2/3 speed the same moves were two thirds of the step and
 * blended (the owner's test, 2026-11-30). On its parent a joint's turn is what it is, and a bone's place moves only by
 * its own joint; a real jump (a respawn, a model swapped) still shows at the root, which has no parent and is judged as
 * before. Only a bone the model's-space test calls a jump is judged again here (2026-12-01: judging every bone on its
 * parent made a skinning launch 4.5 times the work, 2 us to 9 us). SSBU_MOTION_LOCAL_JUMPS=0: every bone judged in the
 * model's space only, as before. */
static int bone_step_local(const Entry *e, const u32 *last, const u32 *now, u32 i, u32 O, u32 S, int lay) {
    const Rig *g = e->rig;
    int p = g->par[i];
    if (p < 0 || (u32)p >= g->nb) return pose_step(last + O + i * S, now + O + i * S, lay);
    float a[12], b[12], pa[12], pb[12], ia[12], ib[12], qa[12], qb[12];
    bone_get(last, i, O, S, lay, a); bone_get(now, i, O, S, lay, b);
    bone_get(last, (u32)p, O, S, lay, pa); bone_get(now, (u32)p, O, S, lay, pb);
    if (!aff_inv(pa, ia) || !aff_inv(pb, ib)) return pose_step(last + O + i * S, now + O + i * S, lay);
    aff_mul(ia, a, qa); aff_mul(ib, b, qb);
    jump_why[J_LOCAL]++;
    return pose_step_m(qa, qb);
}
static int local_jumps_on(void) {
    static int on = -1;
    if (on < 0) { const char *v = getenv("SSBU_MOTION_LOCAL_JUMPS"); on = !(v && *v == '0'); }
    return on;
}

/* A launch buffer's bones: the layout, stride and start under which most of its first 64 places hold a rotation matrix. */
static void layout_find(Entry *e, const u32 *w, u32 n) {
    u32 best = 0;
    e->lay = 0;
    for (int lay = 1; lay <= 2; lay++)
        for (u32 stride = lay == 1 ? 12 : 16; stride <= 16; stride += 4)
            for (u32 off = 0; off < stride; off += 4) {
                u32 found = 0, places = 0;
                for (u32 k0 = off; k0 + lay_len(lay) <= n && places < 64; k0 += stride) {
                    float m[12];
                    Pose p;
                    places++;
                    if (m12_of(w + k0, lay, m) && pose_of(m, &p)) found++;
                }
                if (found > best && found >= 4 && found * 10 >= places * 6) {
                    best = found; e->lay = (u8)lay; e->lay_stride = (u16)stride; e->lay_off = (u16)off;
                }
            }
}

/* A skinning launch's buffer: the history it continues (2026-11-29). Launches of the same program on the same mesh - the
 * same fighter more than once (a ditto, a Steve against three Steves) - are told apart only by their order in the picture,
 * and that order changes: each bank of such a launch takes, of the histories of its kind not read yet this picture, the
 * one its bytes are nearest (a sample of its words), or a new one. Draws keep their order's: theirs stays put. */
enum { CANDIDATES = 16, SAMPLE = 64 };
static Entry *pick(u32 bank, u32 size) {
    const u32 *now = (const u32 *)scratch;
    u32 n = size / 4, step = n > SAMPLE ? n / SAMPLE : 1;
    Entry *best = NULL, *best_gs = NULL;
    u64 fresh = 0;
    float best_d = 3e38f, best_gs_d = 3e38f;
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
        if (e->gs && e->size == size && e->last && now[0] == ((const u32 *)e->last)[0] && d < best_gs_d) { best_gs_d = d; best_gs = e; }
    }
    /* (2026-12-12, the owner's 240 fps clip: in a fast swing of Sora's the in-between pictures showed his Keyblade and arms
     * barely moving, then the whole swing at once at the logic frame. A palette that changed a lot in one logic frame was
     * taken for another launch's - each sampled word off by more than a quarter - and given a new history: drawn as the
     * game's newest, nothing to blend from, the fastest moves at 60. A palette from a game skeleton we know (its count the
     * same, the set's bones still fitting it) keeps its history however far it moved: the nearest such one.) */
    if (best_gs) {
        const void *motion_game_skel(const u32 *w, u32 n, const void *set);
        if (motion_game_skel(now, n, best_gs->gs) == best_gs->gs) return best_gs;
    }
    /* (none near enough - each sampled word off by a quarter of itself on average: not this launch's history, whichever
     * it is; continued anyway, its bones blended toward another mesh's - Sephiroth's coat drawn in shreds, the owner's
     * clip. A new history, or none: drawn as the game's own) */
    u32 samples = (n + step - 1) / step;
    if (best && best_d < 1e30f && best_d <= 0.25f * (float)samples) return best;
    if (best && !fresh && best_d >= 1e30f) return best;
    return fresh ? find(fresh, 1) : NULL;
}

/* The unit a word blends with: a launch's bone (its layout), a draw's matrix (e->dm), or else its row of 4 words. */
static u32 unit_of(const Entry *e, u32 k, u32 slots, u32 L, u32 O, u32 S) {
    if (L) return slots && k >= O && (k - O) / S < slots && (k - O) % S < L ? (k - O) / S : slots + k / 4;
    for (u32 i = 0; i < e->dn; i++) if (k >= e->dm[i] && k < e->dm[i] + 12u) return i;
    return slots + k / 4;
}

/* (the GPU thread) one constant buffer of the current draw (compute 0) or launch (compute 1): the bytes to draw with
 * instead of the game's (valid until the next call), or NULL for the game's own. */
#define LIVE_RUN 60    /* (reads: a draw's buffers that are not moving are read about once a logic frame) */
#define LIVE_SKIP 48   /* (pictures) */
static const void *motion_block_(int compute, u32 bank, u32 tex_bank, u64 va, u32 size, void (*read)(u64, u32, void *));
const void *motion_block(int compute, u32 bank, u32 tex_bank, u64 va, u32 size, void (*read)(u64, u32, void *)) {
    if (!active) return NULL;
    /* (timed one call in 32, the time scaled up: two clock reads at every call - millions a second on a busy stage - were
     * half the time this line measured, Final Destination's background, 2026-11-29) */
    static u32 n;
    block_calls[compute ? 1 : 0]++;
    if (++n & 31) return motion_block_(compute, bank, tex_bank, va, size, read);
    u64 t0 = rt_clock_ns();
    const void *r = motion_block_(compute, bank, tex_bank, va, size, read);
    block_ns[compute ? 1 : 0] += (rt_clock_ns() - t0) * 32;
    return r;
}
static const void *motion_block_(int compute, u32 bank, u32 tex_bank, u64 va, u32 size, void (*read)(u64, u32, void *)) {
    { extern volatile int rt_frame_native; if (rt_frame_native) return NULL; }   /* (SSBU_FRAME_RATE_NATIVE: every picture is the game's own) */
    if (!compute && draw_menu) return NULL;   /* (a menus' program: drawn as it is) */
    /* (a draw's big buffers - 4 KB and up: a stage's light and shadow tables, its instances' lists - are drawn as they are:
     * read and compared at every draw of every picture, they were most of the blending's time on a busy stage (the drawing
     * thread 99% busy on the Galaxy stage at 240, the owner's log), and the renderer keeps them on the card, checked once
     * a submission. What moves - the camera, a model's matrices - is in the small ones.) */
    /* (build/motion_debug with "big", a test 2026-12-12: a draw's buffers up to 64 KB blended too - Steve's blocks moved at
     * 60 against a camera at 240 in the owner's clip, 7 pixels every logic frame while the grid behind went 3 a picture) */
    static int big = -1;
    if (big < 0) { FILE *f = fopen("build/motion_debug", "rb"); char b[16] = {0}; if (f) { fread(b, 1, 15, f); fclose(f); } big = strstr(b, "big") != NULL;
                   if (big) fprintf(stderr, "[motion] debug (build/motion_debug): draws' buffers up to 64 KB blended\n"); }
    if (!compute && size >= 0x1000 && !big) return NULL;
    if (compute && !display_motion_fighters()) return NULL;   /* (motion_fighters = off: the characters at the game's 60) */
    if (!active || !va || bank == 0 || (!compute && bank == tex_bank) || size < MIN_SIZE || size > (compute || big ? MAX_SIZE : 0x4000u) || (size & 3)) return NULL;   /* (draws: as before; launches' bones may be larger) */
    Entry *e;
    if (compute) {   /* (its bytes first: they choose its history) */
        read(va, size, scratch); read_bytes += size;
        if (!(e = pick(bank, size))) return NULL;
    } else {
        if (!(e = find(mix(draw_now, (u64)compute << 8 | bank), 1))) return NULL;
        /* (a draw's buffer the game rewrites every picture that has never had a word move at the logic's pace - an effect's
         * or a stage's clock, a scrolling texture's offset - is left alone every time: read and compared at every draw of
         * every picture, those were most of the blending's time on a busy stage (Hollow Bastion, 2026-11-29). After
         * LIVE_RUN pictures of that in a row it is not read for LIVE_SKIP pictures, then read again from scratch (its
         * history taken afresh: no blend from the bytes before the gap). A buffer that ever blended - a fighter's, whose
         * matrices move with the logic beside its clock - is read every time, as before.) */
        if ((int32_t)(e->skip_to - (u32)pictures) > 0) { e->seen = pictures; kind_stat[0][K_SKIP]++; return NULL; }
        /* (a draw's buffer not blending now, at a picture without a logic frame: not read - the game changes what moves at
         * its logic frames, and a step from rest is not blended anyway, so its next change is taken at the next one. Reading
         * every buffer of every draw at every picture was the blending's most time: 0.4 s a second of the drawing thread on
         * a busy stage at 240, 99% busy, the owner's log. The renderer reads it as ever.) */
        if (logic_phase >= 0 && (u32)(pictures % logic_period) != (u32)logic_phase && e->last && e->size == size &&
            (float)((u32)pictures - e->slow_at) >= rt_passes_per_logic) {
            e->seen = pictures; e->passes++;
            return NULL;
        }
        read(va, size, scratch); read_bytes += size;
        if (e->resync && e->last && e->size == size) {   /* (back from not being read: its history from here) */
            u32 n = size / 4, pic = (u32)pictures;
            memcpy(e->last, scratch, size); memcpy(e->prev, scratch, size); memcpy(e->older, scratch, size);
            for (u32 k = 0; k < n; k++) { e->at[k] = pic; e->fl[k] = W_FAST; }
            e->resync = 0; e->passes = 0; e->seen = pictures;
            return NULL;
        }
        e->resync = 0;
    }
    e->seen = pictures;
    u32 n = size / 4, pic = (u32)pictures;
    u64 *ks = kind_stat[compute ? 1 : 0];
    if (compute && launch_pic_was != pictures) { launch_pic_was = pictures; launch_pictures++; }
    if (e->size != size || !e->last) {   /* new, or another size: its history starts here */
        free(e->last);
        rig_free(&e->rig);
        e->last = malloc((size_t)size * 4 + n);
        if (!e->last) { e->prev = NULL; e->at = NULL; e->fl = NULL; e->size = 0; return NULL; }
        e->prev = e->last + size; e->older = e->prev + size; e->at = (u32 *)(e->older + size); e->fl = (u8 *)(e->at + n);
        memcpy(e->older, scratch, size); e->changed_at = pic - 0x10000u;
        e->h_last = e->h_older = 0;
        memcpy(e->last, scratch, size); memcpy(e->prev, scratch, size);
        for (u32 k = 0; k < n; k++) { e->at[k] = pic; e->fl[k] = W_FAST; }
        e->size = size; e->passes = 0; e->live = 1; e->cut = 0; e->moving = 0; e->slow_at = pic - 0x10000u; e->lay = 0; e->lay_tries = 0; e->dn = 0; e->dm_known = 0;
        e->live_run = 0; e->fast_run = 0; e->ever_blended = 0; e->resync = 0; e->skip_to = pic; e->gs = NULL; e->mat_slow_at = pic - 0x10000u; e->mat_ever = 0;
        ks[K_FRESH]++;
        return NULL;
    }
    ks[K_SEEN]++;
    BankStat *bs = compute ? bank_of(bank, size) : NULL;
    if (!bs) bs = &bank_dummy;
    bs->v[B_SEEN]++;
    float per = rt_passes_per_logic > 1 ? rt_passes_per_logic : (float)rt_refresh_mult;
    const u32 *now = (const u32 *)scratch;
    u32 *last = (u32 *)e->last, *prev = (u32 *)e->prev;
    /* Each word on its own (2026-11-29): until then a buffer that changed sooner than a logic frame after its last change
     * was left alone whole - and a character's buffers carry, beside the bones and matrices that move with the logic,
     * words the game changes every picture (a shader's clock, a blink): every fighter drawn at 60 while the camera and
     * the stage moved at 240. Now a word that changed sooner than a logic frame after its own last change is drawn as it
     * is (W_FAST), and the rest blend between their own last two values, each from its own change. */
    /* (2026-12-13, the owner's log at 1x, 240: Falco's, K. Rool's and Greninja's palettes changed 1 and 2 pictures apart,
     * not 4 - each change began the blend again from a state the same as the newest, so their bones stepped at 60 - while
     * Steve's, Sora's and Zelda's changed 4 apart. A game skeleton's palette whose bones' matrices (M: its count of 16 words
     * from word 4) are as they were changed only in the words beside them: no new pose. Those words are taken as the
     * game's newest and the blend goes on from the logic frames' states. Counted for the minute line, with how many bones
     * moved in the changes that came sooner than a logic frame - if it is the bones themselves, the line shows it.) */
    if (compute && e->gs && memcmp(scratch, e->last, size)) {
        u32 cnt = now[0], mb = 0;
        if (cnt && cnt == last[0] && 4 + 16 * cnt <= n) {
            for (u32 i = 0; i < cnt; i++) if (memcmp(now + 4 + 16 * i, last + 4 + 16 * i, 64)) mb++;
            float g = (float)(pic - e->changed_at);
            if (g < per * 0.75f) { gs_early++; gs_early_bones += mb; gs_early_of += cnt; if (!mb) gs_early_none++; }
            if (!mb && gskel_words_on()) {
                for (u32 k = 0; k < n; k++) if (now[k] != last[k]) { prev[k] = now[k]; last[k] = now[k]; e->at[k] = pic; e->fl[k] = W_FAST; }
                gs_beside++;
            }
        }
    }
    if (memcmp(scratch, e->last, size)) {   /* a change: the game's newest state */
        if (!compute && logic_period > 1) phase_hits[pic % logic_period]++;
        if (compute && e->gs) { u32 g = pic - e->changed_at; gs_gap[g < 9 ? g : 9]++; }   /* (a game skeleton's palette: pictures between its logic frames) */
        memcpy(e->older, e->last, size); e->changed_at = pic;   /* (the whole state before it: a skeleton blends from there) */
        if (compute && e->rig && e->rig->ready) { e->h_older = e->h_last; e->h_last = bytes_hash(now, size, 0x9a57ull); }
        /* (SSBU_MOTION_HUNT=1, research for the game's own skeletons: a fighter's bone palette, as a launch reads it, handed
         * to host.c's write hunt - which game function writes it, with its callers - and its place logged) */
        int motion_src_on(void); void motion_src_find(const void *bone, u32 index, u32 bones, u64 palette);   /* (hle_motion_src.c) */
        if (compute && motion_src_on() && e->lay_stride == 16 && e->lay_off == 4) {
            void motion_src_recheck(u64 palette); u64 gpu_va_to_guest(u64 v);
            motion_src_recheck(gpu_va_to_guest(va));
        }
        if (compute && e->rig && e->rig->ready && (hunt_on() || motion_src_on())) {
            static u64 hunted[32];
            static int nhunted;
            int dup = 0;
            for (int i = 0; i < nhunted; i++) dup |= hunted[i] == va;
            if (!dup && nhunted < 32) {
                hunted[nhunted++] = va;
                u64 gpu_va_to_guest(u64 v); void camera_hunt_watch(u64 guest);
                u64 g = gpu_va_to_guest(va);
                fprintf(stderr, "[motion hunt] bones: %u in bank %u, %#x bytes, %u words a bone from word %u: GPU %#llx, guest %#llx\n",
                        e->rig->nb, bank, size, (unsigned)e->lay_stride, (unsigned)e->lay_off, (unsigned long long)va, (unsigned long long)g);
                if (g && hunt_on()) camera_hunt_watch(g + 4ull * e->lay_off);
                if (g && motion_src_on() && e->lay_stride == 16 && e->lay_off == 4) {   /* (the skeleton behind it: hle_motion_src.c) */
                    void motion_src_skeleton(u64 palette);
                    motion_src_skeleton(g);
                }
            }
        }
        if (compute && e->rig && e->rig->ready) e->slow_at = pic;
        u32 changed = 0, jumps = 0, unit_changed = 0, unit_jumps = 0;
        if (compute && !e->lay && e->lay_tries < 8) { e->lay_tries++; layout_find(e, now, n); }
        u32 L = compute && e->lay ? lay_len(e->lay) : 0, S = e->lay_stride, O = e->lay_off;
        u32 slots = L && n >= O + L ? (n - O - L) / S + 1 : 0;
        bs->lay = e->lay; bs->stride = S; bs->off = O;
        /* (a draw's matrices too, 2026-11-29: its buffers were taken by 4-word rows, and a fighter turning round - a
         * matrix's rows changing by more and less than a step - had some rows blended and others drawn as they were: a
         * matrix no rotation makes, and Steve drawn pale for a picture or two as he turned, the owner's clip. Each 3x4 of
         * rotation in a draw's buffer, as it is now and was, is one unit, turned as a pose like a bone.) */
        /* (looked for once - again only when one of them is a matrix no more: the KO sparks' hundreds of draws looked
         * through at each change cost the drawing thread its 240) */
        if (L) e->dn = 0;
        if (!L && !e->dm_known) {
            e->dn = 0; e->dm_known = 1;
            for (u32 k = 0; k + 12 <= n && k < 192 && e->dn < 8; k += 4) {   /* (the first 768 bytes: a draw's own matrices are there) */
                float ma[12], mb[12];
                Pose pa, pb;
                memcpy(ma, last + k, 48); memcpy(mb, now + k, 48);
                if (pose_of(ma, &pa) && pose_of(mb, &pb)) { e->dm[e->dn++] = (u16)k; k += 8; }
            }
        }
        if (!L) slots = e->dn;
#define UNIT(k) unit_of(e, k, slots, L, O, S)
        for (u32 u = 0; u < slots + n / 4 + 1; u++) grp_ok[u] = 1;
        int on_parents = L && e->rig && e->rig->ready && e->rig->nb == slots && local_jumps_on();
        for (u32 i = 0; i < slots; i++) {   /* (a launch's bone, a draw's matrix: a step if its pose moved by one) */
            u32 k0 = L ? O + i * S : e->dm[i], len = L ? L : 12, ch = 0;
            for (u32 k = k0; k < k0 + len; k++) ch += now[k] != last[k];
            if (!ch) continue;
            u64 before[J_LOCAL];   /* (the jump counts before this bone: the minute line counts each bone's last verdict once) */
            if (on_parents) memcpy(before, jump_why, sizeof before);
            int step = pose_step(last + k0, now + k0, L ? e->lay : 1);
            if (step == 0 && on_parents) {   /* (a jump in the model's space only: judged again on its parent) */
                memcpy(jump_why, before, sizeof before);
                step = bone_step_local(e, last, now, i, O, S, e->lay);
            }
            u32 bad = 0;
            if (step == 0) bad = ch;
            else if (step < 0) {
                for (u32 k = k0; k < k0 + len; k++) bad += now[k] != last[k] && !bone_smooth(last[k], now[k]);
                if (!L) e->dm_known = 0;   /* (a draw's matrix no more: looked for again at its next change) */
            }
            bs->v[B_GCH]++;
            bs->v[step == 1 ? B_GPOSE : step == 0 ? B_GJUMP : B_GNOTM]++;
            changed += ch; jumps += bad; unit_changed += ch; unit_jumps += bad;
            if (bad) grp_ok[i] = 0;
        }
        if (L && slots >= 2) rig_step(e, last, now, slots, O, S, e->lay, size);   /* (the skeleton: learned, or its joints kept up) */
        for (u32 k = 0; k < n; k++) {   /* (the rest: by rows of 4 words) */
            if (now[k] == last[k] || UNIT(k) < slots) continue;
            changed++;
            if (!bone_smooth(last[k], now[k])) { jumps++; grp_ok[UNIT(k)] = 0; }
        }
        e->live = (float)(e->passes + 1) < per * 0.75f;   /* (the buffer changed again sooner than a logic frame lasts) */
        e->moving = (float)(e->passes + 1) <= per * 1.25f;  /* (and changed a logic frame before too: in motion, not a step from rest) */
        /* (2026-12-13, the owner's 240 fps clip of K. Rool: the whole stage - sky, rocks, floor - moved on 1 picture of every 4
         * for seconds at a time, evenly for a quarter second about every two: the camera at 60. Its buffer has a word the
         * game changes every picture beside the camera's matrices, so fast_skip drew it as the game's for FAST_SKIP pictures
         * after every FAST_RUN. A draw's buffer one of whose matrices moved at the logic's pace within the last two logic
         * frames - a camera's, a model's - is not skipped; a particle's, whose matrices the game moves every picture, still is.) */
        /* (2026-12-14, the owner's 240 fps clip on the training stage: the grid behind K. Rool still moved on 1 picture of 4
         * most of the time. The camera stands still for a moment between moves; two logic frames of that and its buffer
         * was no longer spared, and FAST_RUN reads later drawn as the game's for a whole second, in which it moved again.
         * A buffer whose matrices have ever moved at the logic's pace is spared for good.) */
        int mat_slow = !compute && (e->mat_ever || (float)(pic - e->mat_slow_at) <= per * 2.25f);
        if (!compute && e->live && e->ever_blended && fast_skip_on() && !mat_slow) {   /* (one never blended: live_run's, below) */
            if (++e->fast_run >= FAST_RUN) { e->fast_run = 0; e->skip_to = pic + FAST_SKIP; e->resync = 1; fast_skips++; }
        } else { if (mat_slow && e->live && e->ever_blended && fast_skip_on()) fast_spared++; e->fast_run = 0; }
        /* (a launch with bones found: cut by its bones alone - the words beside them, jumping as they will, cut a third of one
         * fighter's 52-bone buffer whole, drawn at 60 for that frame with every bone in it a pose: the minute line's 0xd00) */
        /* (and any bone of it jumping cuts it whole: one bone drawn as the game's newest beside others blended tears the
         * mesh they share - a coat, a sleeve - in shreds for a picture or two) */
        e->cut = L ? unit_jumps > 0 : draw_cut_on() && jumps * 3 > changed;
        /* (a matrix blends whole or not at all, 2026-11-29: each word deciding alone, a fast turn - Sora's hands - blended
         * some entries of a bone's matrix and drew others as they were, a matrix no rotation makes: the hands warped. A
         * launch's bones are found as layout_find says; the rest is taken by 4-word rows.) */
        for (u32 k = 0; k < n; k++)
            if (now[k] != last[k] && (float)(pic - e->at[k]) < per * 0.75f && UNIT(k) >= slots && grp_ok[UNIT(k)]) { grp_ok[UNIT(k)] = 0; bs->v[B_GFAST]++; }
        for (u32 k = 0; k < n; k++) {
            if (now[k] == last[k]) continue;
            u32 gap = pic - e->at[k];
            u8 fl = 0;
            if (compute && k % 4 == 0) gap_hist[gap < 9 ? gap : 9]++;   /* (the launches' words: 4 apart at 240, as they should) */
            if ((float)gap < per * 0.75f) fl |= W_FAST;
            if ((float)gap <= per * 1.25f) fl |= W_MOVING;
            int blendable = !e->cut && (!(fl & W_FAST) || UNIT(k) < slots) && grp_ok[UNIT(k)];
            prev[k] = blendable ? last[k] : now[k];   /* (a jump, a cut, a fast word: nothing to blend from) */
            last[k] = now[k];
            e->at[k] = pic;
            e->fl[k] = fl;
            if (blendable) { e->slow_at = pic; e->ever_blended = 1; }
            if (blendable && !compute && !(fl & W_FAST) && UNIT(k) < slots) { e->mat_slow_at = pic; e->mat_ever = 1; }
        }
        e->passes = 0;
#undef UNIT
        if (compute) { const void *motion_game_skel(const u32 *w, u32 n, const void *set); e->gs = motion_game_skel(last, n, e->gs); }
    } else { e->passes++; e->fast_run = 0; }
    /* (a skinned model's palette made from a game skeleton we know: every bone's world matrix blended about its own joint,
     * M and N made again - hle_motion_src.c. Before anything else here: none of the guesses below - layouts, learned
     * parents, jumps, words faster than the logic - is needed, and none cuts it.) */
    if (compute && e->gs) {
        int motion_game_skel_blend(const void *set, const u32 *from, const u32 *to, float f, u32 *out, u32 n);
        int ex = display_motion() == 2;
        float a = (float)(pic - e->changed_at) / per;
        if (a >= 1 || (ex && a <= 0)) { ks[K_STILL]++; return NULL; }   /* (a logic frame on: the game's own) */
        memcpy(out, e->last, size);
        if (!motion_game_skel_blend(e->gs, (const u32 *)e->older, last, ex ? 1 + a : a, (u32 *)out, n)) { ks[K_CUT]++; return NULL; }
        ks[K_BLEND]++; bs->v[B_BLEND]++; stat_blended++; game_skel_blends++;
        return out;
    }
    if ((float)(pic - e->slow_at) >= per) {   /* (nothing of it moving at the logic's pace now) */
        if (e->live) stat_live++;
        else if (e->cut) stat_cut++;
        if (!compute && e->live && !e->ever_blended) {
            if (e->live_run < LIVE_RUN) e->live_run++;
            if (e->live_run >= LIVE_RUN) { e->skip_to = pic + LIVE_SKIP; e->resync = 1; }   /* (and again after each read from scratch, while it stays so) */
        } else e->live_run = 0;
        ks[e->live ? K_FAST : e->cut ? K_CUT : K_STILL]++;
        bs->v[e->live ? B_FAST : e->cut ? B_CUT : B_STILL]++;
        return NULL;
    }
    int extrapolate = display_motion() == 2;
    u32 *o = (u32 *)out, blended = 0;
    u32 PL = compute && e->lay ? lay_len(e->lay) : 12, units = compute && e->lay ? (n >= e->lay_off + PL ? (n - e->lay_off - PL) / e->lay_stride + 1 : 0) : e->dn;
    if (compute && e->lay && e->rig && e->rig->ready && e->rig->nb == units && skel_on()) {   /* (a learned skeleton: every bone at once) */
        static u32 fromw[MAX_SIZE / 4];
        static float fb[RIG_MAX];
        u32 any = 0;
        /* (every bone from the whole skeleton's state before the change, all at the same point between the two - 2026-11-29:
         * each bone's own flags let some of them blend and drew the others as the game's newest, a logic frame ahead of the
         * rest with interpolate - Richter's parts torn apart, worse than extrapolate, where the newest is where all are) */
        float a = (float)(pic - e->changed_at) / per;
        memcpy(fromw, e->older, size);
        if (a < 1 && !(extrapolate && a <= 0))
            for (u32 i = 0; i < units; i++) { fb[i] = extrapolate ? 1 + a : a; any++; }
        if (!any) {   /* (a logic frame on, no change yet: the game's own) */
            for (u32 i = 0; i < units; i++)
                for (u32 k = e->lay_off + i * e->lay_stride; k < e->lay_off + i * e->lay_stride + PL; k++) { o[k] = last[k]; e->fl[k] |= W_POSE; }
        }
        /* (known by its two states' hashes, kept at its changes, and how far between them: hashing both states at every
         * picture was most of a launch's 8 us) */
        u32 fbits = 0;
        if (any) memcpy(&fbits, &fb[0], 4);
        u64 bkey = any ? mix(mix(mix(e->h_older, e->h_last), fbits), size) : 0;
        if (any && (!e->h_older || !e->h_last)) bkey = bytes_hash(fb, units * 4, bytes_hash(last, size, bytes_hash(fromw, size, 0xb1e4dull)));
        const void *was_done = any ? memo_get(bkey, size) : NULL;
        if (was_done) memcpy(o, was_done, size);   /* (these bones blended for another launch this picture) */
        if (any && (was_done || (rig_blend(e, fromw, last, fb, e->lay_off, e->lay_stride, e->lay, o) && (memo_put(bkey, o, size), 1)))) {
            blended++; bs->v[B_OUTPOSE] += any;
            for (u32 i = 0; i < units; i++)
                for (u32 k = e->lay_off + i * e->lay_stride; k < e->lay_off + i * e->lay_stride + PL; k++) e->fl[k] |= W_POSE;
        }
        units = 0;   /* (done) */
    }
    /* (a launch's bones and a draw's matrices turned as poses; what is not a matrix goes on word by word below) */
    for (u32 i = 0; i < units; i++) {
            u32 k0 = compute && e->lay ? e->lay_off + i * e->lay_stride : e->dm[i];
            u32 from[16], k1 = k0 + PL, moving = 0;
            float a = 0;
            for (u32 k = k0; k < k1; k++) {
                from[k - k0] = last[k];
                if (prev[k] == last[k] || !(e->fl[k] & (W_MOVING | W_FAST))) continue;
                float ak = (float)(pic - e->at[k]) / per;
                if (ak >= 1 || (extrapolate && ak <= 0)) continue;
                from[k - k0] = prev[k]; a = ak; moving++;
            }
            if (!moving) continue;
            if (pose_blend(from, last + k0, extrapolate ? 1 + a : a, o + k0, compute && e->lay ? e->lay : 1)) {
                blended++; bs->v[B_OUTPOSE]++;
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
    if (!blended) { ks[K_NONE]++; bs->v[B_NONE]++; return NULL; }
    ks[K_BLEND]++; bs->v[B_BLEND]++;
    stat_blended++;
    if (e->live) stat_words++;
    return out;
}
