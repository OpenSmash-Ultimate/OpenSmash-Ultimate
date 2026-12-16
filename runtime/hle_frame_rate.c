/* display.ini's frame_rate (120 or 240): the game's logic kept at 60 frames a second while its main loop runs 2 or 4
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
/* The pictures a logic frame lasts at the game's speed now: refreshes a 60 Hz frame x 60 / the speed's step (4 at 240 at
 * normal speed, 8 at training's 1/2 speed). For gpu_motion.c's blending. */
volatile float rt_passes_per_logic = 1;

int frame_rate_fighters_on(void);
static int ok = -1;             /* the build and the table checked: 1 good, 0 not this game's */
static int written;             /* the step in the game's memory is ours (a write since the last put back) */
static u32 rest, mult_was = 1;  /* (the division's remainder, carried: the steps average the entry / refreshes exactly) */
static u64 missed;              /* (refreshes missed, short of a whole logic frame's) */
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
static int native_on(void) { static int v = -1; if (v < 0) { const char *e = getenv("SSBU_FRAME_RATE_NATIVE"); v = e && *e == '1'; } int display_frame_preview(void); return v && !display_frame_preview(); }   /* (frame preview wins) */
#define SLOW_DIV   0x71052c5188ull   /* u8: the divisor now (1: none) */
#define SLOW_WANT  0x71052c5189ull   /* u8: the divisor wanted */
#define SLOW_RATE  0x71052c5190ull   /* float: 1 / divisor */
#define SLOW_GUARD 0x71053144d8ull   /* (the static's init guard: set once it is made) */
static int nat_active;
static u32 nat_idx;   /* (the speed setting written: put back by its own value, whatever frame_rate is now - 2026-12-04: switching
                       * 240 to 60 or 120 looked for the new rate's setting, did not find it, and left 240's: the game at 4x for good) */
volatile int rt_frame_native;   /* (gpu_motion.c: no blending while the game makes every picture's pose itself) */
static void native_put(u32 idx, u8 div) {
    st32(FR_SPEED, idx);
    st8(SLOW_DIV, div); st8(SLOW_WANT, div);
    float r = 1.0f / div; u32 rb; memcpy(&rb, &r, 4); st32(SLOW_RATE, rb);
}
static void native_frame(u32 m) {
    if (!native_on() || !checked()) return;
    int net_match_now(void), frame_rate_fighters_on(void), rb_net_fight_now(void);
    extern volatile LONG rb_fast;
    u32 idx = m == 2 ? 4 : m == 4 ? 8 : m == 6 ? 11 : 0;
    int want = idx && (ld8(SLOW_GUARD) & 1) && frame_rate_fighters_on() && !net_match_now() && !rb_net_fight_now() && rb_fast <= 0;
    u32 sp = ld32(FR_SPEED);
    if (want && !nat_active && sp != 0) want = 0;                    /* (training's own speed in use: left alone) */
    if (want && nat_active && sp != nat_idx && sp != 0) want = 0;     /* (changed by the game meanwhile: its own) */
    if (want && nat_active && nat_idx != idx) {                       /* (frame_rate changed: the old setting off first) */
        native_put(0, 1); nat_active = 0; rt_frame_native = 0;
    }
    if (want) {
        if (!nat_active) fprintf(stderr, "[frame rate] native: the game steps every picture, each step 1/%u of a frame (speed setting %u, slow divisor %u)\n", m, idx, m);
        native_put(idx, (u8)m);
        nat_active = 1; rt_frame_native = 1; nat_idx = idx;
    } else if (nat_active) {
        if (ld32(FR_SPEED) == nat_idx) native_put(0, 1); else { st8(SLOW_DIV, 1); st8(SLOW_WANT, 1); float r = 1; u32 rb; memcpy(&rb, &r, 4); st32(SLOW_RATE, rb); }
        nat_active = 0; rt_frame_native = 0;
        fprintf(stderr, "[frame rate] native: off (the game's own 60 logic frames a second again)\n");
    }
}

/* ---- High frame rate online's step down (2026-12-06, the owner's rule) --------------------------------------------------
 * In an online fight at a frame rate above 60 (High frame rate online on in every game: kernel.c's rb_clock_logic >= 0),
 * a PC that has not held the rate set for 5 seconds in a row steps down to the next one - 360 to 240, 240 to 120, 120 to
 * 60 - for the rest of that fight; each game alone (the logic stays at 60 in every game, whatever the pictures). Held:
 * the passes of each second, a rollback's unshown catch-ups left out, at least 95% of the refreshes. Not judged in a
 * fight's first 3 s (its loading) nor for 3 s after a step. gpu_display.c's display_refresh_mult reads the cap. */
volatile LONG rt_online_cap;   /* (refreshes a 60 Hz frame at most now; 0: no cap) */
static void online_step_check(u32 m, u64 now) {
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
    if (!win_at) { win_at = now; win_passes = 0; grace_until = now + 3000000000ull; return; }
    if (rb_fast <= 0) win_passes++;
    if (now - win_at < 1000000000ull) return;
    double secs = (now - win_at) / 1e9, rate = win_passes / secs, want = 60.0 * m;
    win_at = now; win_passes = 0;
    if (now < grace_until) { bad = 0; return; }
    if (rate >= want * 0.95) { bad = 0; return; }
    if (++bad < 5) return;
    {   int display_online_hold_rate(void);   /* (Settings > Experimental: never step down) */
        if (display_online_hold_rate()) {
            static int said;
            if (!said++) fprintf(stderr, "[frame rate] online: %.0f pictures a second for 5 s, under the %u set: kept (Hold frame rate online)\n", rate, 60 * m);
            bad = 0; return; } }
    LONG next = m >= 6 ? 4 : m >= 4 ? 2 : 1;
    InterlockedExchange(&rt_online_cap, next);
    fprintf(stderr, "[frame rate] online: %.0f pictures a second for 5 s, under the %u set: %ld for the rest of this fight (this game only)\n",
            rate, 60 * m, 60 * next);
    bad = 0; grace_until = now + 3000000000ull;
}

volatile u32 rt_pass_no;   /* (the game's frame passes, counted at each one's end: hle_rb_core.c's rb_gc_step) */
static void frame_end_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    u32 m = (u32)rt_refresh_mult;
    if (m > 1 && !checked()) return;   /* (not this game's: nothing rewritten; display_refresh_mult goes back to 1) */
    u64 now = rt_now_ns(), took = last_ns ? now - last_ns : 0, reported = 0;
    last_ns = now;
    rt_pass_no++;
    online_step_check(m, now);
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
        if (m > 1 && ref_ns && now - moved_ns <= 150000000ull && !net_match_now()) {
            double ahead = (double)(lf - (u32)ref_lf) - (double)(now - ref_ns) * 60e-9;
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
            missed += n; if (missed > m) missed = m;   /* (kept for later, at most a logic frame's worth) */
            st64(p3, 0); reported = 0;
            if (p1 && (ld32(p1) == 0xF0044007u || ld32(p1) == 0xF0044005u)) st32(p1, 0);
        } else if (n) {
            missed += n;
            u64 frames = missed / m;
            missed %= m;
            st64(p3, frames);
            if (!frames && p1 && (ld32(p1) == 0xF0044007u || ld32(p1) == 0xF0044005u)) st32(p1, 0);
        }
    } else missed = 0;
    {   /* (2026-12-04, the motion research: the game's speed setting and how many logic frames it ran, every 2 s - at training's
         * 2/3 speed the fighters' palettes took a new pose every 2 pictures at 240, where a logic frame is every 6) */
        static u64 said_ns2, logic_n, passes_n;
        static u32 lf_was; static u64 lf_at;   /* (2026-12-06: the game's own logic frame counter, main + 0x52c5184, against the real clock) */
        static u32 speed_was = 99;
        logic_n += ld32(0x710523d000ull); passes_n++;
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
        if (rt_frame_preview && rb_preview_frame_end()) { written = 1; rest = 0; return; }
    }
    native_frame(m);   /* (SSBU_FRAME_RATE_NATIVE: the game's own sub-frame steps - before the step below reads the speed) */
    u32 own = game_step();
    {   extern volatile LONG rb_fast;
        extern volatile LONG64 rb_clock_logic;   /* (kernel.c: >= 0 only in a SSBU_RB_HIGH_FPS net fight) */
        if (m > 1 && rb_fast > 0 && rb_clock_logic >= 0) {   /* (SSBU_RB_HIGH_FPS: a rollback's catch-up, unseen and unpaced: no refresh timing) */
            last_ns = 0;
            if (rb_fast > 1) { st32(FR_STEP, own); written = 1; rest = 0; return; }   /* (the next pass runs again too: a whole logic frame) */
        }
    }
    if (m <= 1) {   /* back at 60: the game's own step, once */
        st32(FR_STEP, own);
        written = 0; rest = 0; mult_was = 1; rt_passes_per_logic = 1;
        fprintf(stderr, "[frame rate] the game's frame scheduler at its own step again (%u)\n", own);
        return;
    }
    if (m != mult_was) {
        fprintf(stderr, "[frame rate] %u refreshes a second: the game's frame scheduler steps %u / %u a refresh (its logic at 60 frames a second)\n",
                60 * m, own, m);
        mult_was = m; rest = 0;
    }
    rt_passes_per_logic = own ? (float)m * 60.0f / (float)own : (float)m;
    u32 refreshes = 1;   /* (the refreshes this pass stands for: 1 on time) */
    static int slowdown = -1;
    if (slowdown < 0) { const char *e = getenv("SSBU_FRAME_RATE_SLOWDOWN"); slowdown = e && *e == '1'; }
    static double late;   /* (refreshes the passes ran late in all, not made up yet) */
    if (!slowdown && took) {
        double period = 1e9 / (60.0 * m), r = (double)took / period;
        if (r > 1.2 || r < 0.8) late += r - 1;     /* (a pass on time, within a fifth of a refresh, changes nothing: no drift) */
        late -= (double)reported;                   /* (what the report made up already is not made up twice) */
        if (late < 0) late = 0;
        if (late > 4.0 * m) late = 4.0 * m;        /* (a load or a stall: not run as a burst of logic frames afterwards) */
        u32 k = ahead_gate ? 0 : (u32)late;        /* (ahead of 60 a second: nothing made up this pass, above) */
        int from_counter = !k && behind_gate;      /* (behind 60 a second by more than a frame and a half: a refresh made up) */
        if (from_counter) k = 1;
        if (k > m - 1) k = m - 1;                   /* (at most a whole 60 Hz frame a pass: one logic frame) */
        if (k) { refreshes += k; if (!from_counter) late -= k; made_up += k; slow_passes++; }
        if (r > 1.2 && busy_ns) { slow_n++; slow_wall += took; slow_busy += busy_ns; if (took > slow_max) slow_max = took; }
    }
    if (made_up && now - said_ns >= 10000000000ull) {
        fprintf(stderr, "[frame rate] the last 10 s: %llu passes slower than a refresh, %llu refreshes made up (the game kept its speed)\n",
                (unsigned long long)slow_passes, (unsigned long long)made_up);
        if (slow_n)
            fprintf(stderr, "[frame rate]   the slow passes: %llu, %.2f ms on average (at most %.2f; a refresh %.2f), the game's thread running %.2f ms of it, waiting %.2f\n",
                    (unsigned long long)slow_n, slow_wall / 1e6 / slow_n, slow_max / 1e6, 1e3 / (60.0 * m), slow_busy / 1e6 / slow_n,
                    (slow_wall > slow_busy ? slow_wall - slow_busy : 0) / 1e6 / slow_n);
        made_up = slow_passes = 0; said_ns = now; slow_n = slow_wall = slow_busy = slow_max = 0;
    }
    u32 total = rest + own * refreshes, step = total / m;
    rest = total % m;
    st32(FR_STEP, step ? step : 1);   /* (never 0: the scheduler would not run a logic frame again) */
    written = 1;
}

/* (hle_rb_core.c, SSBU_RB_HIGH_FPS) a load just came back for a catch-up: its first pass runs a whole logic frame (the
 * state loaded holds the step of a pass at 120/240) */
void frame_rate_whole_step(void) {
    if (rt_refresh_mult <= 1 || ok != 1) return;
    st32(FR_STEP, game_step()); written = 1; rest = 0; last_ns = 0;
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
