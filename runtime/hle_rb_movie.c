/* (0.5.5) SSBU_RB_MOVIE_FRAMES (default 1 with SSBU_RB_CLOCK_STALL_SYNC; 0: off): in a fight with rollback's fixed
 * clock (online rollback, run-ahead), what the fighters' scripts learn about a Final Smash movie is a function of the
 * logic frame alone, never of how fast this PC decodes it.
 *
 * Four DLC fighters play a movie in their Final Smash (Hero, Sephiroth, Joker, Steve: lua2cpp_brave/edge/jack/pickel
 * import these). Their status scripts ask the fighter manager (app::lua_bind::FighterManager__*_impl, main):
 *   prepare_movie(hash)  0x7102141890  the movie object (mgr -> +0xb80 -> +0 -> obj) starts loading: its state (+0x20) 1
 *   is_prepared_movie    0x71021418a0  state == 4: loaded (the decoder's threads get there in their own time)
 *   start_movie(f)       0x71021418f0  plays it: state 5
 *   start_movie_on_rendering_2d(f)  0x7102141900  the same, drawn with the 2D pictures: Steve's, and only his
 *   is_end_movie         0x7102141910  state == 8: played to its end (again the decoder's time)
 * so with the real answers the frame a cinematic goes on from depends on the decoder: a relay pair (Sephiroth vs
 * Sephiroth, 100 ms) went apart at the cinematic's end (logic frames 2819 / 2854 / 2855) whenever one game's movie
 * was over before the status's own count (345 frames) and the other's was not - 1 clean run of 3 under load.
 *
 * Here, in such a fight, is_prepared_movie answers 1 from SSBU_RB_MOVIE_PREP_FRAMES (default 30) logic frames after
 * prepare_movie, and is_end_movie 1 from SSBU_RB_MOVIE_END_FRAMES (default 300) after start_movie; before that, 0. Both
 * frames are logic frames of the calls themselves (0x71052c5184, the same on both games and in a re-run). If the movie
 * is not loaded yet when is_prepared_movie turns 1 (seen in a catch-up, whose frames come faster than real time), it is
 * started all the same and plays once loaded (SSBU_RB_MOVIE_WAIT_MS=<ms>, default 0: wait that long for it first - a
 * 2 s wait there never saw it load, its loading goes on in the frames after: a 2 s hitch for nothing); a movie still playing when
 * is_end_movie turns 1 is cut by the script's exit_movie as the status ends (Sephiroth's ends at its own 345-frame
 * count either way, as with the real clock). The movie itself still plays on real time (SSBU_RB_CLOCK_MOVIE_REAL).
 *
 * Both frames are part of a state (hle_rb_movie.h). Without that, a prepare_movie of a frame run on a wrong guess while a movie played
 * stayed after the load that took its frame back: start_at was -1 on that PC alone, and there the movie never ended by the rule. */
#include "host.h"
#include "frame_hooks.h"
#include "hle_rb_movie.h"
#include <stdio.h>
#include <stdlib.h>

#if defined(_WIN32) || defined(__APPLE__) || defined(__linux__)
#include <windows.h>

int kernel_rb_switch(void);          /* (kernel.c: SSBU_RB, rollback online, or run-ahead) */
int kernel_rb_movie_now(void);       /* (kernel.c: the other threads on real time now, as while a movie plays) */
extern volatile int rb_clock_fixed;  /* (kernel.c: the fixed clock of a fight with savestates) */

#define MOVIE_LOGIC_FRAME 0x71052c5184ull   /* (the match's logic frame, as hle_fight_test.c's SSBU_DEBUG_FINAL_LOGIC) */
static int movie_frames = -1, prep_frames = 30, end_frames = 300, wait_ms = 0;
/* (2026-12-25) Steve's movie is started another way. Until this was seen here is_end_movie said 0 for good, and his Final Smash went on
 * to the script's own bound, 1,162 frames after prepare_movie, for both players. His script waits for the movie's end alone,
 * so this is the movie's length: over 328 frames after its start offline; online, where it starts later (it is loaded on real time while the
 * logic frames go on), 398 and 446 on the two sides of one match. One that takes longer is cut, one over sooner waits. */
static int end_2d_frames = 400;
static GuestFn *orig_prepare, *orig_prepared, *orig_start, *orig_start_2d, *orig_end;
static RbMovie movie = {-1, -1, 0};     /* (only the main thread's: the five hooks, a save and a load) */
void rb_movie_save(RbMovie *to) { *to = movie; }
void rb_movie_load(const RbMovie *from) { movie = *from; }
static long long said_prep, said_end, waits, waits_ms, waits_failed;

static int movie_switch(void) {
    if (movie_frames < 0) {
        const char *e = getenv("SSBU_RB_MOVIE_FRAMES"), *s = getenv("SSBU_RB_CLOCK_STALL_SYNC"), *p = getenv("SSBU_RB_MOVIE_PREP_FRAMES"),
                   *n = getenv("SSBU_RB_MOVIE_END_FRAMES"), *w = getenv("SSBU_RB_MOVIE_WAIT_MS"), *d = getenv("SSBU_RB_MOVIE_END_2D_FRAMES");
        movie_frames = !(e && *e == '0') && !(s && *s == '0');
        if (p && *p && atoi(p) >= 0) prep_frames = atoi(p);
        if (n && *n && atoi(n) >= 0) end_frames = atoi(n);
        if (w && *w && atoi(w) >= 0) wait_ms = atoi(w);
        if (d && *d && atoi(d) >= 0) end_2d_frames = atoi(d);
    }
    return movie_frames;
}
static long long logic_frame(void) { return (long long)ld32(MOVIE_LOGIC_FRAME); }
static int movie_state(u64 mgr) {   /* (the movie object's state, as the game's own getters read it; -1 if none) */
    u64 a = mgr ? ld64(mgr) : 0;
    a = a ? ld64(a + 0xb80) : 0;
    a = a ? ld64(a) : 0;
    return a ? (int)ld32(a + 0x20) : -1;
}

static void prepare_hook(Cpu *c) {
    if (rb_clock_fixed) {
        movie.prep_at = logic_frame(); movie.start_at = -1;
        kernel_rb_movie_now();   /* (its threads load it on real time: SSBU_RB_CLOCK_MOVIE_REAL) */
    }
    orig_prepare(c);
}
static void start_hook(Cpu *c) {
    if (rb_clock_fixed) { movie.start_at = logic_frame(); movie.start_2d = 0; }
    orig_start(c);
}
static void start_2d_hook(Cpu *c) {
    if (rb_clock_fixed) { movie.start_at = logic_frame(); movie.start_2d = 1; }
    orig_start_2d(c);
}
static void prepared_hook(Cpu *c) {
    u64 mgr = c->x[0];
    orig_prepared(c);
    if (!rb_clock_fixed) return;
    long long f = logic_frame(), at = movie.prep_at;
    int real = (int)(c->x[0] & 1), det = at >= 0 && f >= at && f - at >= prep_frames;
    if (det && !real) {   /* (not loaded yet on this PC: started all the same; SSBU_RB_MOVIE_WAIT_MS: wait for it first) */
        kernel_rb_movie_now();
        double t0 = (double)GetTickCount64();
        int st = movie_state(mgr);
        while (st != 4 && st >= 0 && st < 4 && (double)GetTickCount64() - t0 < wait_ms) { Sleep(1); st = movie_state(mgr); }
        long long ms = (long long)((double)GetTickCount64() - t0);
        waits++; waits_ms += ms; if (st != 4) waits_failed++;
        if (waits <= 8)
            fprintf(stderr, "[rb] movie frames: logic frame %lld, %lld after prepare_movie: not loaded yet here (state %d), %s (waited %lld ms; SSBU_RB_MOVIE_WAIT_MS=%d; %lld times)\n",
                    f, f - at, st, st == 4 ? "loaded meanwhile" : "started all the same", ms, wait_ms, waits);
    }
    if (det != real && said_prep < 8 && (said_prep++, 1))
        fprintf(stderr, "[rb] movie frames: is_prepared_movie at logic frame %lld (%lld after prepare_movie): %d here, %d by the logic frame (SSBU_RB_MOVIE_PREP_FRAMES=%d)\n",
                f, at >= 0 ? f - at : -1, real, det, prep_frames);
    c->x[0] = (u64)det;
}
static void end_hook(Cpu *c) {
    orig_end(c);
    if (!rb_clock_fixed) return;
    long long f = logic_frame(), at = movie.start_at;
    int real = (int)(c->x[0] & 1), end = movie.start_2d ? end_2d_frames : end_frames, det = at >= 0 && f >= at && f - at >= end;
    static int last_det = -1, last_real = -1;
    if ((det != last_det || real != last_real) && said_end < 32 && (said_end++, 1))
        fprintf(stderr, "[rb] movie frames: is_end_movie at logic frame %lld (%lld after start_movie): %d here, %d by the logic frame (%s=%d)\n",
                f, at >= 0 ? f - at : -1, real, det, movie.start_2d ? "SSBU_RB_MOVIE_END_2D_FRAMES" : "SSBU_RB_MOVIE_END_FRAMES", end);
    last_det = det; last_real = real;
    c->x[0] = (u64)det;
}

static GuestFn *hook(u64 at, GuestFn *fn, const char *name) {
    u64 o = rt_hook_function(at, rt_native(fn, name));
    return o ? rt_lookup(o) : NULL;
}
static volatile LONG installed;
static volatile int hooks_in;   /* (all five) */
/* (hle_rb_core.c, a match's set-up) 0: this game cannot answer by the logic frame - a hook is not in, or none was tried - and would go
 * out of step with the other game at a Final Smash movie. 1 when asked not to (the switches: tests, both games alike). */
int rb_movie_ready(void) { return hooks_in || !movie_switch(); }
static void movie_frame_end(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    if (installed || InterlockedExchange(&installed, 1)) return;
    if (!kernel_rb_switch() || !movie_switch()) return;
    orig_prepare = hook(0x7102141890ull, prepare_hook, "rb movie: prepare_movie");
    orig_prepared = hook(0x71021418a0ull, prepared_hook, "rb movie: is_prepared_movie");
    orig_start = hook(0x71021418f0ull, start_hook, "rb movie: start_movie");
    orig_start_2d = hook(0x7102141900ull, start_2d_hook, "rb movie: start_movie_on_rendering_2d");
    orig_end = hook(0x7102141910ull, end_hook, "rb movie: is_end_movie");
    hooks_in = orig_prepare && orig_prepared && orig_start && orig_start_2d && orig_end;
    if (!hooks_in)
        fprintf(stderr, "[rb] movie frames: NOT on - a fighter manager movie function is not where 13.0.5 has it: no rollback online in this session, the game's own netcode plays\n");
    else
        fprintf(stderr, "[rb] movie frames: on (SSBU_RB_MOVIE_FRAMES): in a fight with the fixed clock a Final Smash movie counts as loaded %d logic frames "
                        "after prepare_movie and over %d after start_movie (Steve's: %d), the same on every PC\n", prep_frames, end_frames, end_2d_frames);
}
__attribute__((constructor)) static void rb_movie_init(void) {
    const char *e = getenv("SSBU_RB_MOVIE_FRAMES"), *s = getenv("SSBU_RB_CLOCK_STALL_SYNC");
    if ((e && *e == '0') || (s && *s == '0')) return;   /* (off: nothing registered) */
    if (!frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_NETPLAY + 1, movie_frame_end, NULL, NULL))
        fprintf(stderr, "[rb] movie frames: NOT on - no room at the frame end: no rollback online in this session\n");
}
#endif
