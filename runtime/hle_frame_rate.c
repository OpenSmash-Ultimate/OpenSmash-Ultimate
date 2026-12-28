/* display.ini's frame_rate (any from 60 to 360; written when it was 120 or 240): the game's logic kept at 60 frames a second while its main loop runs 2 or 4
 * times as often (ipc_vi.c's vsync thread gives it 120 / 240 refreshes a second: display_refresh_mult).
 *
 * The game's frame scheduler (in the main loop, main + 0x374a0e8 in 13.0.5) counts in sixtieths of a refresh. Each
 * pass of the loop takes its step, a u32 at main + 0x523d004, off a counter, and runs one logic frame each time the
 * counter falls to 0 or below, putting 60 back. The step is 60 at normal speed: a logic frame every pass. The game's
 * speed settings set it from a table of eight (main + 0x4742e00, read-only: 60 30 40 90 120 150 180 210, its index at
 * main + 0x593b444 - training's 1/2 and 2/3 speed, Special Smash's fast speeds), always the table's entry for the index
 * written beside it. Smash Ultimate's 120/240 FPS mods for the console (Fl4sh's, for 13.0.5) do the same with a
 * cheat: the step written as 30 at 120 refreshes a second and 15 at 240, and the swap interval patched so that the
 * console's compositor - an emulator's - gives the game that many refreshes. Here the vsync thread gives them, and
 * this file writes the step after the graphics module's frame end (FRAME_END: early in each pass, before the
 * scheduler reads it): the speed's own entry divided by the refreshes per 60 Hz frame, so 15 at 240 at normal
 * speed - the mod's value - and the speed settings still work (training's 1/2 speed: 7 and 8 in turn at 240, 7.5 on
 * average). Back at 60 a second (an online match: display_refresh_mult) the game's own value is put back once.
 *
 * Its pads: hle_hid.c reads the controllers when the game asks, a new sample each time, but the game asks for player 1's
 * pad only in the passes that run a logic frame (measured 2026-11-24, plan/INPUT_LAG_2026-11-24.md 4: 0.50 / 0.25 reads a
 * pass at 120 / 240, all on the same phase), so input is still taken 60 times a second, as the logic that uses it. A
 * read in the other passes could not be used before the next logic frame anyway: frame_rate gives smoother pictures,
 * not less input delay (that is low_latency's and run-ahead's work). (The console mod is said to help Steve's NIL
 * techniques at 240 - the owner's emulator tests - which a 60 Hz read would not explain: open, see plan/TODO.md.)
 *
 * Refreshes the game missed: the frame end reports them (FRAME_END's third argument: refreshes counted since the last
 * frame, less one), and in the scenes that allow it the game catches up with one extra logic frame for each. At 60 a
 * second that is right - a refresh is a logic frame - but at 240 one missed refresh is a quarter of one, and the game
 * would run a whole logic frame for it: a pass of the loop slower than 4.2 ms made the game jump ahead. So the report
 * is counted in logic frames here: missed refreshes are summed, and the game told of one each time they make a whole
 * 60 Hz frame (4 at 240, 2 at 120), the rest carried. A PC that keeps up misses none, and the game sees none.
 *
 * Passes slower than a refresh (2026-11-28): the frame end's report does not cover them all - a pass the vsync thread
 * waited for is not counted as missed - and the step was a quarter of a logic frame a pass whatever the pass took. So
 * when the PC drew fewer than 240 pictures a second the game itself ran slower: a play.log at 240 with the select
 * screen's 3450 draws a picture at 162 a second, a match's effects and a Final Smash's movie at 78-185, all in slow
 * motion. Each pass's time is now measured, and the refreshes the passes ran late are summed (less those the report
 * made up already); each whole one is given to the next pass, up to a whole 60 Hz frame a pass - at most one logic
 * frame a pass, so the logic keeps 60 a second down to 60 pictures a second. A pass within a fifth of a refresh of on
 * time adds nothing, so a PC that keeps up runs exactly as it did (the same passes for each logic frame: the motion
 * blending and every frame-exact timing are unchanged). Lateness over 4 frames' worth (a load) is not made up.
 * SSBU_FRAME_RATE_SLOWDOWN=1: the old way (the game slows down with the pictures).
 *
 * Outside fights (2026-12-24, the character select at ~180 pictures a second with 240 set ran in slow motion): the game
 * runs the extra logic frames for the refreshes it reports missed only while its byte at main + 0x593b448 is set, which
 * the fights' scenes set as they begin and clear as they end (the end of its main loop, main + 0x374cbf0, reads it).
 * The reported refreshes were taken off the late ones all the same, as made up by the game: in the menus nothing made
 * them up. There they stay in the late ones, and are made up by the step as the rest.
 *
 * Checked once before the first write: the game's build is 13.0.5's (the addresses are its) and the table reads as
 * above; else this file does nothing and says so. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <intrin.h>   /* (__rdtsc: the slow passes' busy time, below) */
#endif

#include "host.h"
#include "frame_hooks.h"

#define FR_STEP  0x710523d004ull   /* u32: the frame scheduler's step, sixtieths of a refresh (60: a logic frame a refresh) */
#define FR_SPEED 0x710593b444ull   /* u32: the game speed's index into FR_TABLE (0: normal) */
#define FR_TABLE 0x7104742e00ull   /* u32[8], read-only data: each game speed's step at 60 refreshes a second */
#define FR_BUILD "21450C647B8C5940ED5B68218EA128FD3C5D597D"   /* (13.0.5's main) */

extern volatile LONG rt_refresh_mult;   /* (kernel.c; ipc_vi.c's vsync thread sets it) */
extern volatile LONG rt_refresh_hz;     /* (the same, a second: 144 is 2.4 a 60 Hz frame) */
/* (2026-12-23, any frame rate from 60 to 360) A rate 60 does not divide needs nothing else of the game's scheduler: its step
 * is 60 x 60 / the rate - 25 at 144 - with the remainder carried, so a logic frame comes after 2 or 3 pictures, 60 a second
 * exactly. What a picture shows then is not a whole number of quarters or halves of a logic frame on: how far on it is
 * stands in the scheduler's own counter, 60 as a logic frame is due and less by each step. frame_rate_phase gives it to
 * the blending (gpu_motion.c, host.c's 2D). */
static float step_part;   /* (the part of a sixtieth the counter is behind by, not a whole one) */
static volatile u32 logic_total;   /* (logic frames of the passes ended) */
int frame_rate_uneven(void) { return rt_refresh_hz % 60 != 0; }
/* on the game's thread, in a pass after its scheduler: the logic frames run so far, this pass's own, and how far past the
 * last one this picture is (0 to 1) */
float frame_rate_phase(u32 *frames, u32 *own) {
    u32 n = ld32(0x710523d000ull);
    i32 left = (i32)ld32(0x710593b454ull);
    if (frames) *frames = logic_total + n;
    if (own) *own = n;
    return left <= 0 ? 1 : (left >= 60 ? 0 : 60 - left) / 60.0f + step_part / 60;
}
/* The pictures a logic frame lasts at the game's speed now: refreshes a 60 Hz frame x 60 / the speed's step (4 at 240 at
 * normal speed, 8 at training's 1/2 speed). For gpu_motion.c's blending. */
volatile float rt_passes_per_logic = 1;

int frame_rate_fighters_on(void);
static int ok = -1;             /* the build and the table checked: 1 good, 0 not this game's */
static int written;             /* the step in the game's memory is ours (a write since the last put back) */
static u32 rest, mult_was = 60;  /* (the division's remainder, carried: the steps average the entry / refreshes exactly) */
#define FR_CATCHES_UP 0x710593b448ull   /* u8: the game runs extra logic frames for its missed refreshes (fights only) */
#define FR_RAN 0x710523d008ull          /* u32: the logic frames of the last pass, those extra ones too */
volatile int rt_passes_short;   /* (host.c's 2D blending: a logic frame came a picture or more early in the last second of passes, to make up for late ones) */
static u64 missed;              /* (refreshes missed, short of a whole logic frame's, each counted 60: a logic frame is the rate's worth) */
static u64 last_ns;             /* (the last pass's frame end: a pass's time) */
static u64 made_up, slow_passes, said_ns;   /* (refreshes made up for slow passes, and those passes: logged every 10 s) */
/* (2026-12-06: the slow passes measured - their time, and how much of it the game's thread was running rather than
 * waiting (its cycles, QueryThreadCycleTime): busy near all of it, the game's own work is too much for a refresh; busy
 * well under it, the thread waited - on the drawing thread, the GPU, a lock. Hollow Bastion's intro under 240.) */
static u64 slow_wall, slow_busy, slow_n, slow_max;

extern volatile int display_frame_rate_refused;   /* (gpu_display.c: display_refresh_mult stays 1 then) */
static int checked(void) {
    if (ok >= 0) return ok;
    ok = 0;
    display_frame_rate_refused = 1;   /* (until both checks pass) */
    if (!rt_module_main.build_id || strcmp(rt_module_main.build_id, FR_BUILD)) {
        fprintf(stderr, "[frame rate] the game's main module is not 13.0.5's (%s): frame_rate stays at the game's own 60\n",
                rt_module_main.build_id ? rt_module_main.build_id : "no build id");
        return 0;
    }
    /* (sixteen: the 240 and up are the native mode's, SSBU_FRAME_RATE_NATIVE) */
    static const u32 want[16] = {60, 30, 40, 90, 120, 150, 180, 210, 240, 270, 300, 360, 420, 480, 540, 600};
    for (int i = 0; i < 16; i++)
        if (ld32(FR_TABLE + 4 * (u64)i) != want[i]) {
            fprintf(stderr, "[frame rate] the game's speed table is not as expected (entry %d reads %u): frame_rate stays at 60\n", i,
                    ld32(FR_TABLE + 4 * (u64)i));
            return 0;
        }
    display_frame_rate_refused = 0;
    return ok = 1;
}

/* The game's own step for its speed now: the table's entry for the index beside it. */
static u32 game_step(void) {
    u32 speed = ld32(FR_SPEED);
    return speed < 16 ? ld32(FR_TABLE + 4 * (u64)speed) : 60;   /* (2026-12-04: 16, the native mode's 240 is the 9th) */
}

/* SSBU_FRAME_RATE_NATIVE=1 (experimental, offline, 2026-12-04): the game itself animates every picture, as it does at
 * training's slow speeds. Found from the motion research: training's 2/3 speed is not a slower clock but a faster one -
 * speed setting 4 (the table's 120: two logic frames a 60 Hz frame) - with the game's global slow divisor (a u8 at
 * main + 0x52c5188, its wanted value beside it at +0x189, the rate 1/divisor as a float at +0x190) at 3: each of the 120
 * steps a second moves the world a third of a frame, and at 240 refreshes a second the game made a new pose every 2
 * pictures - "perfectly smooth". The game's own speed multipliers are divided by that divisor (main + 0x5907a8), so the two
 * are made to go together.
 * Here: in a fight at frame_rate 120 / 240 / 360, the speed setting whose step is 60 x refreshes a 60 Hz frame (4: 120,
 * 8: 240, 11: 360) and the divisor at that many, so the game takes one step a picture and each step is 1/2, 1/4 or 1/6 of a
 * frame: the game's real speed, every picture its own pose - characters, effects, the camera, physics. Not frame-exact as
 * the 60 Hz logic is (input is read at each step; timings counted in steps are shorter): offline only, never in a networked
 * match or under rollback. Left alone while training's own speed setting is in use. */
/* (2026-12-27) Motion between frames = real asks for it too, and it no longer changes what the game decides. Read in the
 * game's code (13.0.5): while its divisor is above 1 it counts the part of the frame it is in (SLOW_PART, 0 to the divisor
 * less 1), and an object's own update (main + 0x3a7f70) reads its controller, changes its status and moves on the first
 * part alone, hits and damage are settled on the last part alone, and in between only its pose and its place go on. What
 * is not kept to whole frames is the ground: hle_real_steps.c does that. So:
 * - the divisor is taken off on a whole frame only: between two, the fighter's place is on the way from the last frame's to
 *   this one's, and the next frame would start from there;
 * - a slow motion of the game's own (it writes the divisor it wants) is kept, times ours;
 * - while nothing moves (a pause), the game's own speed is back: its menus count logic frames. */
static int native_on(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_FRAME_RATE_NATIVE"); v = e && *e ? *e == '1' : 2; }
    int display_motion(void), display_frame_preview(void);
    if (v != 2) return v && !display_frame_preview();   /* (the test switch: frame preview wins) */
    return display_motion() == 3;
}
#define SLOW_DIV   0x71052c5188ull   /* u8: the divisor now (1: none) */
#define SLOW_WANT  0x71052c5189ull   /* u8: the divisor wanted: taken as a whole frame ends */
#define SLOW_PART  0x71052c518aull   /* u8: the part of the frame the next step is, 0 to the divisor - 1 (a second one at + 1) */
#define SLOW_FRAME 0x71052c5184ull   /* u32: whole frames */
#define SLOW_RATE  0x71052c5190ull   /* float: 1 / divisor */
#define SLOW_GUARD 0x71053144d8ull   /* (the static's init guard: set once it is made) */
static int nat_active;
static u32 nat_idx;   /* (the speed setting written: put back by its own value, whatever frame_rate is now - 2026-12-04: switching
                       * 240 to 60 or 120 looked for the new rate's setting, did not find it, and left 240's: the game at 4x for good) */
static u32 nat_mult, nat_steps, nat_still;   /* (refreshes a frame as taken; the steps seen last, and the passes without one) */
static u8 nat_wrote, nat_game;               /* (the divisor written; the game's own under it) */
volatile int rt_frame_native;   /* (gpu_motion.c: no blending while the game makes every picture's pose itself) */
volatile int rt_real_steps;     /* (hle_real_steps.c: the divisor in the game is ours) */
enum { NAT_STILL = 8 };
static void slow_put(u8 div) {
    st8(SLOW_DIV, div); st8(SLOW_WANT, div);
    float r = 1.0f / div; u32 rb; memcpy(&rb, &r, 4); st32(SLOW_RATE, rb);
}
/* (the divisor the game itself asked for last: main + 0x135cad8 keeps it at +0x41 of the fight's object before it writes the
 * one wanted. By that and not by the one wanted: a slow motion of its own by 4 at 240 is the very number written here) */
#define SLOW_OWNER 0x71052c3610ull
static u8 game_div(void) { u64 o = ld64(SLOW_OWNER); u8 d = o ? ld8(o + 0x41) : 1; return d ? (d > 100 ? 100 : d) : 1; }
static u8 nat_div(u32 m) { u32 g = nat_game ? nat_game : 1; while (g * m > 250) g--; return (u8)(g * m); }
/* (hle_real_steps.c) which of the steps we make of one of the game's own this is, 0 to *of - 1; of 1: they are the game's own */
int real_step_part(int *of) {
    if (!nat_active || !rt_real_steps || nat_mult < 2 || ld8(SLOW_DIV) % nat_mult) { *of = 1; return 0; }
    *of = (int)nat_mult;
    return (int)(ld8(SLOW_PART) % nat_mult);
}
/* (an online match, held until its fight is over: the match's own flag can drop inside it - display_refresh_mult - and a step
 * of ours in what is left of it would put this game out of step with the others. gpu_motion.c reads it too) */
volatile int rt_real_net;
static void real_net_see(void) {
    int net_match_now(void), rb_net_fight_now(void), game_fight_on(void), frame_rate_fighters_on(void);
    if (net_match_now() || rb_net_fight_now()) rt_real_net = 1;
    else if (rt_real_net && !game_fight_on() && !frame_rate_fighters_on()) rt_real_net = 0;
}
static void native_frame(u32 m) {   /* (m: the refreshes a 60 Hz frame; 0: not a rate it can be done at) */
    if (!nat_active && !native_on()) return;
    if (!checked() || !(ld8(SLOW_GUARD) & 1)) return;
    int frame_rate_fighters_on(void);
    extern volatile LONG rb_fast;
    u32 idx = m == 2 ? 4 : m == 4 ? 8 : m == 6 ? 11 : 0, sp = ld32(FR_SPEED), part = ld8(SLOW_PART);
    extern int real_steps_ok;
    int fighters = frame_rate_fighters_on();
    int want = idx && real_steps_ok && native_on() && fighters && !rt_real_net && rb_fast <= 0;
    if (!nat_active) {
        extern volatile int rt_frame_preview; int rb_ra_predicting(void);
        if (!want || sp != 0 || part != 0) return;   /* (training's own speed in use: left alone) */
        if (rt_frame_preview || rb_ra_predicting()) return;   /* (frame preview's or run-ahead's frame not over: its load first) */
        nat_game = game_div();
        nat_idx = idx; nat_mult = m; nat_wrote = nat_div(m);
        slow_put(nat_wrote);
        st32(FR_SPEED, idx);
        nat_steps = (ld32(SLOW_FRAME) << 8 | ld8(SLOW_PART)); nat_still = 0;
        nat_active = 1; rt_frame_native = rt_real_steps = 1;
        fprintf(stderr, "[frame rate] real poses: the game steps every picture, each step 1/%u of a frame (speed setting %u); what it decides, on whole frames\n", m, idx);
        return;
    }
    u8 w = ld8(SLOW_WANT);
    nat_game = game_div();   /* (a slow motion of its own begun or over) */
    u32 steps = (ld32(SLOW_FRAME) << 8 | ld8(SLOW_PART));
    if (steps != nat_steps) { nat_steps = steps; nat_still = 0; } else if (nat_still < NAT_STILL) nat_still++;
    int still = nat_still >= NAT_STILL;
    if (want && idx == nat_idx && (sp == nat_idx || sp == 0)) {
        nat_wrote = nat_div(m);
        /* (a slow motion begun or over in the frame just ended: the game took its own divisor for this one already, without ours -
         * its first frame went by m times too fast) */
        if (part == 0 && ld8(SLOW_DIV) != nat_wrote) slow_put(nat_wrote);
        if (w != nat_wrote) st8(SLOW_WANT, nat_wrote);
        u32 speed = still ? 0 : nat_idx;   /* (paused: the menus at their own speed. The divisor stays: the frame begun is not over) */
        if (sp != speed) st32(FR_SPEED, speed);
        return;
    }
    if (part != 0 && fighters && !still) {   /* (this frame's end first: its steps go on as they are) */
        /* (the game takes the divisor wanted as the frame ends, also when a late picture runs that step and the next in one) */
        if (w != nat_game) st8(SLOW_WANT, nat_game);
        if (ld8(SLOW_DIV) == nat_wrote || nat_game == nat_wrote) return;
    } else if (part != 0 && fighters) return;   /* (paused inside a frame: when it goes on) */
    st32(SLOW_PART & ~3ull, (ld32(SLOW_PART & ~3ull) & 0x0000ffffu));   /* (its two part counts: a frame begins) */
    slow_put(nat_game ? nat_game : 1);
    if (sp == nat_idx) st32(FR_SPEED, 0);   /* (else the game's own, set meanwhile) */
    nat_active = 0; rt_frame_native = rt_real_steps = 0;
    unsigned long long real_steps_left_out(void);
    fprintf(stderr, "[frame rate] real poses: off (the game's own 60 logic frames a second again); ground checks left to whole frames so far: %llu\n", real_steps_left_out());
}

/* ---- High frame rate online's step down (2026-12-06, the owner's rule) --------------------------------------------------
 * In an online fight at a frame rate above 60 (High frame rate online on in every game: kernel.c's rb_clock_logic >= 0),
 * a PC that has not held the rate set for 5 seconds in a row steps down to the next one - 360 to 240, 240 to 120, 120 to
 * 60 - for the rest of that fight; each game alone (the logic stays at 60 in every game, whatever the pictures). Held:
 * the passes of each second, a rollback's unshown catch-ups left out, at least 95% of the refreshes. Not judged in a
 * fight's first 3 s (its loading) nor for 3 s after a step. gpu_display.c's display_refresh_mult reads the cap. */
volatile LONG rt_online_cap;   /* (refreshes a 60 Hz frame at most now; 0: no cap) */
static void online_step_check(u32 m, u32 hz, u64 now) {
    extern volatile LONG64 rb_clock_logic; extern volatile LONG rb_fast;
    int game_fight_on(void);
    static u64 win_at, grace_until; static u32 win_passes, bad;
    int on = rb_clock_logic >= 0 && game_fight_on();
    if (!on) {
        if (rt_online_cap) { InterlockedExchange(&rt_online_cap, 0); fprintf(stderr, "[frame rate] online: the fight is over: the frame rate set again\n"); }
        win_at = 0; bad = 0; grace_until = 0;
        return;
    }
    if (m <= 1) return;
    {   /* (motion replay, ipc_vi.c: 60 passes a second by design, the refreshes between drawn by the card - not judged; never on
         * online anyway, but this runs in every fight where High frame rate online is on) */
        extern volatile int gpu_replay_on;
        if (gpu_replay_on) { win_at = 0; bad = 0; return; }
    }
    if (!win_at) { win_at = now; win_passes = 0; grace_until = now + 3000000000ull; return; }
    if (rb_fast <= 0) win_passes++;
    if (now - win_at < 1000000000ull) return;
    double secs = (now - win_at) / 1e9, rate = win_passes / secs, want = hz;
    win_at = now; win_passes = 0;
    if (now < grace_until) { bad = 0; return; }
    if (rate >= want * 0.95) { bad = 0; return; }
    if (++bad < 5) return;
    {   int display_online_hold_rate(void);   /* (Settings > Experimental: never step down) */
        if (display_online_hold_rate()) {
            static int said;
            if (!said++) fprintf(stderr, "[frame rate] online: %.0f pictures a second for 5 s, under the %u set: kept (Hold frame rate online)\n", rate, hz);
            bad = 0; return; } }
    LONG next = m >= 6 ? 4 : m >= 3 ? 2 : 1;
    InterlockedExchange(&rt_online_cap, next);
    fprintf(stderr, "[frame rate] online: %.0f pictures a second for 5 s, under the %u set: %ld for the rest of this fight (this game only)\n",
            rate, hz, 60 * next);
    bad = 0; grace_until = now + 3000000000ull;
}

/* (the part of a logic frame this pass stands for, 1 at 60 a second: hle_ui_speed.c moves the 2D animations by it. From one
 * logic frame to the next the passes' parts make 1, as they are the scheduler's own steps) */
volatile float rt_ui_step = 1;
volatile u32 rt_logic_pass;   /* (the last pass ended that ran a logic frame: hle_ui_anim.c) */
volatile u32 rt_pass_no;   /* (the game's frame passes, counted at each one's end: hle_rb_core.c's rb_gc_step) */
/* (motion replay, 2026-12-22: ipc_vi.c gives the game one refresh a 60 Hz frame and the renderer draws the pictures between
 * from its last one, gpu_vk.c; here the game runs at its own step then, a logic frame a pass, as at 60. gpu_motion.c: its
 * buffers' histories count one picture a game pass) */
volatile int rt_replay_game;
static void frame_end_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    real_net_see();
    u32 m = (u32)rt_refresh_mult, hz = (u32)rt_refresh_hz;
    if (hz < 60 || (hz + 59) / 60 != m) hz = 60 * m;   /* (the vsync thread between the two: the next pass has both) */
    if (m <= 1) rt_ui_step = 1;
    if (m > 1 && !checked()) return;   /* (not this game's: nothing rewritten; display_refresh_mult goes back to 1) */
    if (m > 1) logic_total += ld32(0x710523d000ull);
    if (ld32(0x710523d000ull) || ld32(0x710593b44cull)) rt_logic_pass = rt_pass_no;   /* (its logic frames, and those it caught up) */
    u64 now = rt_now_ns(), took = last_ns ? now - last_ns : 0, reported = 0;
    last_ns = now;
    rt_pass_no++;
    online_step_check(m, hz, now);
    u64 busy_ns = 0;
#ifdef _WIN32   /* (the thread's own cycles: Windows' QueryThreadCycleTime; elsewhere the slow passes are not counted) */
    {   static u64 cyc_last, tsc0, ns0;
        ULONG64 cyc = 0;
        QueryThreadCycleTime(GetCurrentThread(), &cyc);
        u64 tsc = __rdtsc();
        if (!tsc0) { tsc0 = tsc; ns0 = now; }
        double tpn = now > ns0 + 1000000000ull ? (double)(tsc - tsc0) / (double)(now - ns0) : 0;   /* (cycles a ns, as counted) */
        if (cyc_last && tpn > 0) busy_ns = (u64)((double)(cyc - cyc_last) / tpn);
        cyc_last = cyc;
    }
#endif
    {   /* (motion replay, ipc_vi.c / gpu_vk.c: the game is given one refresh a 60 Hz frame - 60 passes a second, a logic frame
         * each at its own step, its missed refreshes its own as at 60 - and the pictures between are its last one drawn again,
         * motion-blended. The game's passes and its thread's running time in them, every 10 s: its share of a 60 Hz frame.) */
        extern volatile int gpu_replay_on;
        if (m > 1 && gpu_replay_on && checked()) {
            u32 own = game_step();
            if (!rt_replay_game) fprintf(stderr, "[frame rate] motion replay: the game at its own step (%u), a logic frame a pass; %u pictures a 60 Hz frame\n", own, m);
            rt_replay_game = 1;
            st32(FR_STEP, own); rt_ui_step = 1;
            written = 1; rest = 0; mult_was = 60; missed = 0;
            rt_passes_per_logic = own ? 60.0f / (float)own : 1.0f;
            static u64 rp_n, rp_wall, rp_busy, rp_over, rp_max, rp_said;
            if (took && took < 200000000ull) { rp_n++; rp_wall += took; rp_busy += busy_ns; if (took > rp_max) rp_max = took; if (took > 20000000ull) rp_over++; }
            if (!rp_said) rp_said = now;
            if (now - rp_said >= 10000000000ull && rp_n) {
                fprintf(stderr, "[frame rate] motion replay, the last 10 s: %llu game passes, %.2f ms apart on average (at most %.2f), the game's thread "
                                "running %.2f ms of each; %llu over 20 ms\n", (unsigned long long)rp_n, rp_wall / 1e6 / rp_n, rp_max / 1e6,
                        rp_busy / 1e6 / rp_n, (unsigned long long)rp_over);
                rp_n = rp_wall = rp_busy = rp_over = rp_max = 0; rp_said = now;
            }
            return;
        }
        if (rt_replay_game) {
            rt_replay_game = 0;
            fprintf(stderr, "[frame rate] motion replay: off, the game prepares every picture again\n");
        }
    }
    /* (2026-12-06) The game's own logic frame counter (main + 0x52c5184, counting in fights) against the real clock: the
     * catch-ups below - the game's own for the refreshes it reports missed, and the refreshes made up for late passes -
     * together ran 61-73 logic frames a second at 200-235 pictures with 240 set (Hollow Bastion: jumps fast and short).
     * While the counter moves, once it is more than a frame and a half ahead of 60 a second from where it was last
     * anchored, neither catches up in this pass (what they had counted is kept, not thrown away); otherwise both work as
     * before. (A quarter of a frame, the first try: the counter steps a whole frame at a time, so right after each logic
     * frame it read ahead - the catch-ups' counts were dropped at most logic frames and 120 fell to ~98 on every stage.) Anchored again when it stalls (a pause, a menu, a
     * load) or falls 6 frames behind (a hitch: not run back as a burst). */
    int ahead_gate = 0, behind_gate = 0;
    static int brake = -1;   /* (SSBU_FR_BRAKE=0: none - the build before it, to compare) */
    if (brake < 0) { const char *e = getenv("SSBU_FR_BRAKE"); brake = !(e && *e == '0');
                     fprintf(stderr, "[frame rate] the brake on the game's frame counter: %s\n", brake ? "on" : "off (SSBU_FR_BRAKE=0)"); }
    if (brake) {   static u32 lf_last; static u64 ref_ns, ref_lf, moved_ns;
        u32 lf = ld32(0x71052c5184ull);
        if (lf != lf_last) {
            if (lf < lf_last || lf - lf_last > 8 || !ref_ns || now - moved_ns > 150000000ull) { ref_ns = now; ref_lf = lf; }
            moved_ns = now; lf_last = lf;
        }
        int net_match_now(void);   /* (an online match: rollback keeps its own time - not governed here) */
        /* (2026-12-27) What the counter should count a second: a frame for each `divisor` steps, at the speed setting's steps.
         * It was 60 whatever they were, so training's 2/3 speed - 120 steps a second, each a third of a frame: 40 frames - was
         * always "behind", and made up to 60: full speed (the owner's log: 180 steps a second). */
        u32 div = ld8(SLOW_GUARD) & 1 ? ld8(SLOW_DIV) : 1;
        double rate = (double)game_step() / (div ? div : 1);
        static double rate_was;
        if (rate != rate_was) { rate_was = rate; ref_ns = now; ref_lf = lf; }
        if (m > 1 && ref_ns && now - moved_ns <= 150000000ull && !net_match_now()) {
            double ahead = (double)(lf - (u32)ref_lf) - (double)(now - ref_ns) * 1e-9 * rate;
            if (ahead < -6.0) { ref_ns = now; ref_lf = lf; ahead = 0; }
            ahead_gate = ahead > 1.5;
            behind_gate = ahead < -1.5;   /* (2026-12-07: passes a little slow, 1.0-1.2 refreshes, are not counted late below,
                                           * and at ~4.7 ms a picture with 240 set the counter ran 56-58 a second: the time
                                           * they lost is made up from the counter instead, a refresh a pass) */
        }
    }
    if (m > 1 && args[2]) reported = ld64(args[2]);
    if (m > 1 && args[2]) {   /* the missed refreshes in logic frames (as hle_rb_core.c reads the report: count at x2, result at x0) */
        u64 p1 = args[0], p3 = args[2], n = ld64(p3);
        if (n && ahead_gate) {   /* (ahead of 60 a second: none caught up) */
            missed += 60 * n; if (missed > hz) missed = hz;   /* (kept for later, at most a logic frame's worth) */
            st64(p3, 0); reported = 0;
            if (p1 && (ld32(p1) == 0xF0044007u || ld32(p1) == 0xF0044005u)) st32(p1, 0);
        } else if (n) {
            missed += 60 * n;
            u64 frames = missed / hz;
            missed %= hz;
            st64(p3, frames);
            if (!frames && p1 && (ld32(p1) == 0xF0044007u || ld32(p1) == 0xF0044005u)) st32(p1, 0);
        }
    } else missed = 0;
    {   /* (2026-12-04, the motion research: the game's speed setting and how many logic frames it ran, every 2 s - at training's
         * 2/3 speed the fighters' palettes took a new pose every 2 pictures at 240, where a logic frame is every 6) */
        static u64 said_ns2, logic_n, passes_n;
        static u32 lf_was; static u64 lf_at;   /* (2026-12-06: the game's own logic frame counter, main + 0x52c5184, against the real clock) */
        static u32 speed_was = 99;
        logic_n += ld32(FR_RAN); passes_n++;
        u32 sp = ld32(FR_SPEED);
        if (sp != speed_was || now - said_ns2 >= 2000000000ull) {
            if (sp != speed_was || logic_n) {
                u32 lf = ld32(0x71052c5184ull);
                double secs = lf_at ? (now - lf_at) / 1e9 : 0;
                fprintf(stderr, "[frame rate] speed setting %u (its step %u): %llu logic frames in %llu passes; the game's frame counter %d in %.2f s (%.1f a second)\n",
                        sp, sp < 16 ? ld32(FR_TABLE + 4ull * sp) : 0, (unsigned long long)logic_n, (unsigned long long)passes_n,
                        lf_at ? (int)(lf - lf_was) : 0, secs, secs > 0 ? (int)(lf - lf_was) / secs : 0.0);
                lf_was = lf; lf_at = now;
            }
            speed_was = sp; said_ns2 = now; logic_n = passes_n = 0;
        }
    }
    if (m <= 1 && !written) return;   /* (60 a second and nothing of ours in the game: the game's own, untouched) */
    if (!checked()) return;
    {   /* (SSBU_FRAME_PREVIEW, hle_rb_core.c: run-ahead's copy stepped on a fraction of a frame for the pictures between
         * logic frames - each segment's step is its own, written there) */
        extern volatile int rt_frame_preview; int rb_preview_frame_end(void);
        if (rt_frame_preview && rb_preview_frame_end()) { written = 1; rest = 0; if (m > 1) rt_ui_step = 60.0f / (float)hz; return; }
    }
    native_frame(hz == 60 * m ? m : 0);   /* (SSBU_FRAME_RATE_NATIVE: the game's own sub-frame steps - before the step below reads the speed) */
    u32 own = game_step();
    {   extern volatile LONG rb_fast;
        extern volatile LONG64 rb_clock_logic;   /* (kernel.c: >= 0 only in a SSBU_RB_HIGH_FPS net fight) */
        if (m > 1 && rb_fast > 0 && rb_clock_logic >= 0) {   /* (SSBU_RB_HIGH_FPS: a rollback's catch-up, unseen and unpaced: no refresh timing) */
            last_ns = 0;
            if (rb_fast > 1) { st32(FR_STEP, own); written = 1; rest = 0; rt_ui_step = 1; return; }   /* (the next pass runs again too: a whole logic frame) */
        }
    }
    if (m <= 1) {   /* back at 60: the game's own step, once */
        st32(FR_STEP, own);
        written = 0; rest = 0; mult_was = 60; rt_passes_per_logic = 1;
        fprintf(stderr, "[frame rate] the game's frame scheduler at its own step again (%u)\n", own);
        return;
    }
    if (hz != mult_was) {
        fprintf(stderr, "[frame rate] %u refreshes a second: the game's frame scheduler steps %.2f a refresh (its logic at 60 frames a second)\n",
                hz, 60.0 * own / hz);
        mult_was = hz; rest = 0;
    }
    rt_passes_per_logic = own ? (float)hz / (float)own : (float)hz / 60;
    u32 refreshes = 1;   /* (the refreshes this pass stands for: 1 on time) */
    static int slowdown = -1;
    if (slowdown < 0) { const char *e = getenv("SSBU_FRAME_RATE_SLOWDOWN"); slowdown = e && *e == '1'; }
    static double late;   /* (refreshes the passes ran late in all, not made up yet) */
    if (!slowdown && took) {
        double period = 1e9 / hz, r = (double)took / period;
        int game_fight_on(void), net_match_now(void);
        int fight = ld8(FR_CATCHES_UP) || game_fight_on() || net_match_now();
        /* (outside fights, no counter of the game's to go by as below: passes all a little slow, 4.3-5 ms at 240, ran the
         * menus at 50-58 a second, and a slow one made up by quick ones after it at 64. There the passes' lateness and
         * earliness are one sum, less 0.4% - a display a hair under the rate counts as on time - and what it has past half
         * a refresh, once it is one and a half, is late) */
        static double drift;
        if (fight) {
            drift = 0;
            if (r > 1.2 || r < 0.8) late += r - 1;     /* (a pass on time, within a fifth of a refresh, changes nothing: no drift) */
        } else {
            drift += r - 1;
            if (drift > 0) drift = drift > 0.004 ? drift - 0.004 : 0;
            if (drift < -1) drift = -1;
            if (drift > 4.0 * m) drift = 4.0 * m;      /* (as late, below) */
            if (drift >= 1.5) { double g = (double)(u32)(drift - 0.5); drift -= g; late += g; }
        }
        if (fight) late -= (double)reported;   /* (what the report made up already is not made up twice; outside fights it makes up nothing) */
        if (late < 0) late = 0;
        if (late > 4.0 * m) late = 4.0 * m;        /* (a load or a stall: not run as a burst of logic frames afterwards) */
        u32 k = ahead_gate ? 0 : (u32)late;        /* (ahead of 60 a second: nothing made up this pass, above) */
        int from_counter = !k && behind_gate;      /* (behind 60 a second by more than a frame and a half: a refresh made up) */
        if (from_counter) k = 1;
        if (k > m - 1) k = m - 1;                   /* (at most a whole 60 Hz frame a pass: one logic frame) */
        if (k) rt_passes_short = (int)hz; else if (rt_passes_short) rt_passes_short--;
        if (k) { refreshes += k; if (!from_counter) late -= k; made_up += k; slow_passes++; }
        if (r > 1.2 && busy_ns) { slow_n++; slow_wall += took; slow_busy += busy_ns; if (took > slow_max) slow_max = took; }
    }
    /* (2026-12-07, a stage full of particles at ~150 pictures a second: the game's thread per picture, split by whether
     * the picture ran a logic frame - its counter moved - or is one between, and the Lua collector's share; logged with
     * the slow passes) */
    static u64 pl_n[2], pl_busy[2]; static u32 pl_lf;
    if (busy_ns) {
        u32 lf_now = ld32(0x71052c5184ull);
        int logic = lf_now != pl_lf;
        pl_lf = lf_now;
        pl_n[logic]++; pl_busy[logic] += busy_ns;
    }
    if (made_up && now - said_ns >= 10000000000ull) {
        extern volatile u64 rt_gc_ns;   /* (hle_rb_core.c rb_gc_step: the main loop's Lua collector steps) */
        static u64 gc_last;
        u64 gc = rt_gc_ns - gc_last;
        gc_last = rt_gc_ns;
        if (pl_n[0] + pl_n[1])
            fprintf(stderr, "[frame rate]   the game's thread a picture: %.2f ms on the %llu with a logic frame, %.2f ms on the %llu between; "
                    "the Lua collector %.1f ms a second of it\n",
                    pl_n[1] ? pl_busy[1] / 1e6 / pl_n[1] : 0.0, (unsigned long long)pl_n[1],
                    pl_n[0] ? pl_busy[0] / 1e6 / pl_n[0] : 0.0, (unsigned long long)pl_n[0],
                    said_ns && now > said_ns ? gc / 1e6 / ((now - said_ns) / 1e9) : 0.0);
        pl_n[0] = pl_n[1] = pl_busy[0] = pl_busy[1] = 0;
        fprintf(stderr, "[frame rate] the last 10 s: %llu passes slower than a refresh, %llu refreshes made up (the game kept its speed)\n",
                (unsigned long long)slow_passes, (unsigned long long)made_up);
        if (slow_n)
            fprintf(stderr, "[frame rate]   the slow passes: %llu, %.2f ms on average (at most %.2f; a refresh %.2f), the game's thread running %.2f ms of it, waiting %.2f\n",
                    (unsigned long long)slow_n, slow_wall / 1e6 / slow_n, slow_max / 1e6, 1e3 / hz, slow_busy / 1e6 / slow_n,
                    (slow_wall > slow_busy ? slow_wall - slow_busy : 0) / 1e6 / slow_n);
        made_up = slow_passes = 0; said_ns = now; slow_n = slow_wall = slow_busy = slow_max = 0;
    }
    u32 total = rest + own * 60 * refreshes, step = total / hz;
    if (step > own) step = own;          /* (a slow pass's at a rate 60 does not divide: at most a logic frame, the rest kept) */
    rest = total - step * hz;
    if (rest > own * 60) rest = own * 60;
    if (own) rt_ui_step = (float)(step ? step : 1) / (float)own;
    st32(FR_STEP, step ? step : 1);   /* (never 0: the scheduler would not run a logic frame again) */
    written = 1;
    if (hz != 60 * m) {   /* (what the scheduler will do with it in this pass, for the picture it draws: gpu_motion.c) */
        void motion_next_picture(int logic, float past);
        i32 left = (i32)ld32(0x710593b454ull) - (i32)(step ? step : 1);
        step_part = (float)rest / (float)hz;   /* (the step's fraction, carried: the counter has whole sixtieths only) */
        motion_next_picture(left <= 0, left > 0 ? (60 - left + step_part) / 60 : left > -60 ? (step_part - left) / 60 : 0);
    }
}

/* (hle_rb_core.c, SSBU_RB_HIGH_FPS) a load just came back for a catch-up: its first pass runs a whole logic frame (the
 * state loaded holds the step of a pass at 120/240) */
void frame_rate_whole_step(void) {
    if (rt_refresh_mult <= 1 || ok != 1) return;
    st32(FR_STEP, game_step()); written = 1; rest = 0; last_ns = 0; rt_ui_step = 1;
}

/* A match's fighters are there (gpu_motion.c: their skeletons learned only then): their frame line ran in the last second
 * and a half, or a fight is on (its ready-go flag: a pause stops the line, not the fight). Any thread. */
int game_fight_on(void);   /* (hle_fight_test.c) */
static volatile u64 line_at;
static void line_seen(Cpu *c, const u64 args[8], void *ctx) { (void)c; (void)args; (void)ctx; line_at = rt_now_ns(); }
int frame_rate_fighters_on(void) {
    u64 at = line_at;
    return (at && rt_now_ns() - at < 1500000000ull) || game_fight_on();
}

__attribute__((constructor)) static void frame_rate_init(void) {
    frame_hook_add(FRAME_HOOK_LINE, 410, line_seen, NULL, NULL);
    /* (innermost on the frame end: its after runs first, before rollback's, which this does not touch) */
    frame_hook_add(FRAME_HOOK_END, 400, NULL, frame_end_after, NULL);
}
