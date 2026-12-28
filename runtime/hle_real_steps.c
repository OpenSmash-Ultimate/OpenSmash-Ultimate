/* Motion between frames = real (hle_frame_rate.c native_frame): the game steps every picture by a part of a frame, as it does
 * at training's slow speeds, and here the ground is kept to whole frames, as the rest of what it decides is.
 *
 * Read in the game's code (13.0.5). An object's passes at each step: its own update (main + 0x3a7f70), its place given to the
 * ground's collision (GroundModule's virtual 15, from main + 0x3a8410), the collision itself, and the place it leaves
 * (virtual 19, from main + 0x3a8430). The state they go by is at [main + 0x52b8550]: +0 the step (0 the frame's first, 1 one
 * between, 2 its last), +8 whether steps are parts of a frame at all. Status, hits, items wait for the last step; the two
 * ground virtuals do not, so a fighter in the air met the stage at a quarter, a half and three quarters of its way as well,
 * each a collision of its own with its own contacts kept for the next - where the console's fighter has one a frame. Landing
 * on a block that was just placed (Steve's) goes by exactly that.
 *
 * So in the air the two are left out until the last step. The collision passes a body over whose shape was not given again
 * (its byte +0x6ca), as it does one that rests. At the last step the place is first the game's own to the bit: it goes there
 * in parts, whose sum is off in its last digits, and the place it goes to is kept beside it (PostureModule +0x50, what its
 * virtual 45 puts back). On the ground nothing is changed: there the steps between carry it along with a moving floor. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"

#define STEP_STATE 0x71052b8550ull     /* -> the step's state */
#define POSTURE_VT 0x7104f72210ull     /* the fighters' PostureModule's virtuals */
#define POSTURE_VT_POS 13              /* (its pos(): a check that it is the class read here) */
#define POSTURE_POS 0x71004bc870ull
#define ON_THE_GROUND 0               /* SITUATION_KIND_GROUND */
#define IN_THE_AIR 2                   /* SITUATION_KIND_AIR */
extern volatile int rt_real_steps;
extern volatile int rt_real_shown;   /* (gpu_motion.c: real's pictures in an online match, the game's steps whole frames) */

/* 0: steps are whole frames, or not ours; 1: the frame is not over; 2: its last step */
static int step_now(void) {
    if (!rt_real_steps) return 0;
    u64 s = ld64(STEP_STATE);
    if (!s || !ld8(s + 8)) return 0;
    return ld32(s) == 2 ? 2 : 1;
}
/* whether this is the step a count of the game's steps goes by: of those we make of one of its own the first (last 0: what
 * runs before its decisions) or the last (last 1: what runs after). Always, when they are its own */
static int own_step(int last) {
    int real_step_part(int *of), of, part = real_step_part(&of);
    return part == (last ? of - 1 : 0);
}
static int situation(Cpu *c, u64 boma) {
    static u64 fn;
    if (!fn) fn = rt_symbol("_ZN3app8lua_bind33StatusModule__situation_kind_implEPNS_26BattleObjectModuleAccessorE");
    if (!fn) return -1;
    Cpu saved = *c;
    c->x[0] = boma;
    rt_call(c, fn);
    int kind = (int)(u32)c->x[0];
    *c = saved;
    return kind;
}
static int in_the_air(Cpu *c, u64 boma) { return situation(c, boma) == IN_THE_AIR; }

/* The floors fighters stand on: gpu_motion.c's lead_way draws none past one it falls onto. By the unit across, four heights
 * each, the newest kept; one not stood on for 20 s is forgotten (a platform that moved on). Written by the game's thread,
 * read by the renderer's: a height read half new is another floor for a picture. */
enum { FLOOR_CELLS = 1024, FLOOR_ROWS = 4, FLOOR_MS = 20000 };
static struct { float y; u32 ms; } floors[FLOOR_CELLS][FLOOR_ROWS];
static u32 floor_ms(void) { u32 t = (u32)(rt_now_ns() / 1000000); return t ? t : 1; }
static void floor_note(u64 boma) {
    u64 p = ld64(boma + 0x38);
    float at[3];
    if (!p || ld64(p) != POSTURE_VT) return;
    memcpy(at, G2H(p + 0x50), sizeof at);
    if (!(fabsf(at[0]) < FLOOR_CELLS / 2 - 4) || !(fabsf(at[1]) < 1000)) return;
    u32 now = floor_ms();
    for (int x = (int)floorf(at[0]) - 2; x <= (int)floorf(at[0]) + 2; x++) {
        int c = x + FLOOR_CELLS / 2, best = 0;
        for (int r = 0; r < FLOOR_ROWS; r++) {
            if (floors[c][r].ms && fabsf(floors[c][r].y - at[1]) < 1.5f) { best = r; break; }   /* (a slope: its height here now) */
            if ((i32)(floors[c][r].ms - floors[c][best].ms) < 0 || !floors[c][r].ms) best = r;
        }
        floors[c][best].y = at[1]; floors[c][best].ms = now;
    }
}
float real_floor_under(float x, float from, float to) {
    float most = -1e9f;
    if (!(fabsf(x) < FLOOR_CELLS / 2 - 1)) return most;
    u32 now = floor_ms();
    for (int r = 0, c = (int)floorf(x) + FLOOR_CELLS / 2; r < FLOOR_ROWS; r++) {
        float y = floors[c][r].y;
        if (floors[c][r].ms && now - floors[c][r].ms < FLOOR_MS && y <= from && y > to && y > most) most = y;
    }
    return most;
}
/* (the place this frame goes to, exactly; one the ground or a floor moved it to meanwhile is left) */
static void place_exact(u64 boma) {
    u64 p = ld64(boma + 0x38);
    if (!p || ld64(p) != POSTURE_VT || ld64(POSTURE_VT + 8 * POSTURE_VT_POS) != POSTURE_POS) return;
    float at[3], to[3];
    memcpy(at, G2H(p + 0x30), sizeof at);
    memcpy(to, G2H(p + 0x50), sizeof to);
    int same = 1;
    for (int i = 0; i < 3; i++) {
        float off = fabsf(at[i] - to[i]);
        if (!(off <= 1e-3f)) return;
        same &= off == 0;
    }
    if (!same) memcpy(G2H(p + 0x30), to, sizeof to);
}

static GuestFn *give_orig[2], *take_orig[2];
static volatile LONG64 left_out;
static void give(Cpu *c, int k) {   /* (its place given to the collision) */
    int s = step_now();
    u64 boma = s || rt_real_shown ? ld64(c->x[0] + 0x20) : 0;
    if (boma && !s) { if (!k && situation(c, boma) == ON_THE_GROUND) floor_note(boma); }   /* (online: whole frames, looked at only) */
    else if (boma) {
        if (s == 2) { place_exact(boma); if (!k && situation(c, boma) == ON_THE_GROUND) floor_note(boma); }
        else if (in_the_air(c, boma)) { InterlockedIncrement64(&left_out); return; }
    }
    give_orig[k](c);
}
static void take(Cpu *c, int k) {   /* (the place the collision left) */
    u64 boma = step_now() == 1 ? ld64(c->x[0] + 0x20) : 0;
    if (boma && in_the_air(c, boma)) return;
    take_orig[k](c);
}
/* (a count the fighters' ControlModule keeps while something waits on it (+0x7dc), one up at each step; the rest of its
 * update, buttons and stick against the frame before's, is the frame's first step's alone) */
static GuestFn *pad_between_orig;
static void pad_between(Cpu *c) { if (!own_step(0)) return; pad_between_orig(c); }

/* What the game counts at every step whatever part of a frame it is (2026-12-27, a finish zoom's freeze over at once: 53
 * pictures at 240, 13 frames, for the 50 it was given). While the game slows everything down itself - its step then a
 * part of a frame too - the time that lasts is counted in steps, sixty a second: ours made it a quarter as long. Those
 * counts go down at one of ours in each of the game's own. Read from its list of what a step runs, main + 0x134f5c0,
 * by name; the rest there goes by whole frames or by the step's part of one:
 *  - SlowModule's (the fighters' and the others'), the screen effects' (EffectScreenManager::update): how long the slow motion
 *    lasts, at +0x18 and +0x43c, +0x440, +0x450. Held by one up before the game takes its one off, and taken back if it did
 *    not: what else they do at each step goes on. (An item's, main + 0x15a7730, waits for the frame's last step as it is.)
 *  - FighterCutInManager::process_update, the finish zoom's: seven counts and the camera's way by them. Not run between.
 *  - SoundModule's wait between two sounds (+0x854); sudden death's and a spirit battle's clocks, which go up.
 *  - Steve's blocks: how long someone has stood on one (+3 of the item's status counts), one up each time the ground carries
 *    a fighter on it - at every step, on the ground. From some frames on a block wears faster under him: he fell out of an
 *    up smash on dirt before its last hit (2026-12-27). The touch is told at one of ours in each of the game's own; the
 *    block itself reads it at the frame's last step only. */
static i32 hold(u64 a) { i32 v = (i32)ld32(a); if (v > 0) st32(a, (u32)v + 1); return v; }
static void held(u64 a, i32 v) { if (v > 0 && (i32)ld32(a) == v + 1) st32(a, (u32)v); }
static GuestFn *slow_orig[2], *screen_orig, *cutin_orig, *sound_orig, *sudden_orig, *spirit_orig, *block_orig;
static void slow_exec(Cpu *c, int k) {
    u64 a = own_step(0) ? 0 : c->x[0] + 0x18;
    i32 v = a ? hold(a) : 0;
    slow_orig[k](c);
    if (a) held(a, v);
}
static void slow0(Cpu *c) { slow_exec(c, 0); }
static void slow1(Cpu *c) { slow_exec(c, 1); }
static void screen_update(Cpu *c) {
    static const u32 AT[3] = {0x43c, 0x440, 0x450};
    u64 m = own_step(1) ? 0 : ld64(c->x[0] + 8);
    i32 v[3];
    for (int i = 0; m && i < 3; i++) v[i] = hold(m + AT[i]);
    screen_orig(c);
    for (int i = 0; m && i < 3; i++) held(m + AT[i], v[i]);
}
static void block_stood_on(Cpu *c) { if (own_step(1)) block_orig(c); }
static void cutin_update(Cpu *c) { if (own_step(1)) cutin_orig(c); }
static void sound_exec(Cpu *c) {
    if (!own_step(0)) { u64 a = c->x[0] + 0x854; u8 v = ld8(a); if (v && v < 255) st8(a, (u8)(v + 1)); }
    sound_orig(c);
}
/* (counts that go up: put back after a step of ours between) */
static void up_step(Cpu *c, GuestFn *orig, u64 a) {
    u32 v = a && !own_step(1) ? ld32(a) : ~0u;
    orig(c);
    if (v != ~0u && ld32(a) == v + 1) st32(a, v);
}
static void sudden_step(Cpu *c) { u64 m = ld64(c->x[0] + 8), s = m ? ld64(m) : 0; up_step(c, sudden_orig, s ? s + 0x10c : 0); }
static void spirit_step(Cpu *c) { u64 m = ld64(c->x[0]); up_step(c, spirit_orig, m ? m + 0xc4 : 0); }
static void give0(Cpu *c) { give(c, 0); }
static void give1(Cpu *c) { give(c, 1); }
static void take0(Cpu *c) { take(c, 0); }
static void take1(Cpu *c) { take(c, 1); }

int real_steps_ok;   /* (hle_frame_rate.c: not without the ground's part) */
void real_steps_install(void) {
    static const u64 GIVE[2] = {0x71006c9ce0ull, 0x710045e800ull}, TAKE[2] = {0x71006c9e90ull, 0x710045ebc0ull};   /* (a fighter's, the others') */
    GuestFn *const g[2] = {give0, give1}, *const t[2] = {take0, take1};
    int n = 0;
    for (int k = 0; k < 2; k++) {
        u64 a = rt_hook_function(GIVE[k], rt_native(g[k], "real poses: a place given to the ground"));
        if (a) { give_orig[k] = rt_lookup(a); n++; }
        u64 b = rt_hook_function(TAKE[k], rt_native(t[k], "real poses: the place the ground leaves"));
        if (b) { take_orig[k] = rt_lookup(b); n++; }
    }
    u64 p = rt_hook_function(0x71006ba1c0ull, rt_native(pad_between, "real poses: a controller's count between frames"));
    if (p) { pad_between_orig = rt_lookup(p); n++; }
    static const struct { u64 at; GuestFn *fn, **orig; } COUNTS[] = {
        {0x71004ca720ull, slow0, &slow_orig[0]}, {0x71004cb680ull, slow1, &slow_orig[1]}, {0x710166b540ull, block_stood_on, &block_orig},
        {0x710045a200ull, screen_update, &screen_orig}, {0x71006ac5f0ull, cutin_update, &cutin_orig}, {0x71006e5cc0ull, sound_exec, &sound_orig},
        {0x71014a86a0ull, sudden_step, &sudden_orig}, {0x710151d740ull, spirit_step, &spirit_orig}};
    enum { NCOUNTS = sizeof COUNTS / sizeof *COUNTS };
    for (int i = 0; i < NCOUNTS; i++) {
        u64 a = rt_hook_function(COUNTS[i].at, rt_native(COUNTS[i].fn, "real poses: a count of the game's own steps"));
        if (a) { *COUNTS[i].orig = rt_lookup(a); n++; }
        else fprintf(stderr, "[frame rate] real poses: main + %#llx not hooked\n", (unsigned long long)(COUNTS[i].at - 0x7100000000ull));
    }
    real_steps_ok = n == 5 + NCOUNTS;
    fprintf(stderr, "[frame rate] real poses: the ground and the game's counts on whole frames: %s\n", real_steps_ok ? "ready" : "NOT hooked: the pictures between are blended instead");
}
unsigned long long real_steps_left_out(void) { return (unsigned long long)InterlockedExchangeAdd64(&left_out, 0); }
