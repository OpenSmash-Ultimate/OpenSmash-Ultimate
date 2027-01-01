/* Rollback netplay (SSBU_RB): the switch, the log and the frame safe point. docs/TECHNICAL.md,
 * "Rollback netplay (SSBU_RB)", has the design. Ported from Piaka11's WindowSmash PR #103 (GPL-3.0),
 * whose design follows ssbu-recomp PR #116 by Rsoto95.
 *
 * SSBU_RB unset: nothing in the rollback files does anything. Its wraps (hle_rb_wraps.c) only
 * call the game's function, and no frame hook is registered (frame_hooks.h).
 * SSBU_RB=1: on. SSBU_RB_LOG=1: more lines in the log. SSBU_RB_QUIET_MS=<ms> (default 4): how
 * long the safe point waits, in a fight, for every other guest thread to be at a wait (M1 only
 * watches; nothing is held yet).
 *
 * THE SAFE POINT (M1). The game's main loop (13.0.5 FUN 0x7103747820) submits the command
 * buffers recorded in the previous iteration, then kicks the task workers: the call at
 * 0x710374a0d0 to FUN 0x7103549720. Right after that call returns (return address
 * 0x710374a0d4) is where ssbu-recomp PR #116 saves and loads its states (its 13.0.4
 * 0x7103749b24, mapped to 13.0.5 by that project's verified table, hostrt.c g_code_13_0_5).
 * FUN 0x7103549720 is called from other places too; only that return address counts.
 *
 * M1 measures, per fight frame, at that point: the host stack pointer (a state that includes
 * the host stack above it needs it to be the same every frame), how long until every other
 * guest thread is asleep in kwait (kernel_rb_census), which threads were not, and the fibers. */
#if !defined(_WIN32) && !defined(__linux__) && !defined(__APPLE__)
/* Rollback netplay's savestates copy host stacks and the platform layer's fiber blocks: it is
 * built for Windows, Linux and macOS (on by default online there too since 0.6.4: kernel.c, kernel_rb_auto_allowed).
 * Elsewhere these stand-ins keep the other files and the wraps (hle_rb_wraps.c) as they are with
 * it off. */
#include <string.h>
#include "host.h"
#include "net_results.h"   /* (MatchMastery: rb_mastery_take) */
int rb_on, rb_log;
int rb_lite_skip(Cpu *c, int group) { (void)c; (void)group; return 0; }
int rb_vi_catchup(void) { return 0; }
int rb_dequeue_pick(u64 freemask, int dflt) { (void)freemask; return dflt; }
void rb_job_kick(Cpu *c, GuestFn *orig) { orig(c); }
void rb_tree_node(Cpu *c, GuestFn *orig) { orig(c); }
int rb_skipf(Cpu *c, int which) { (void)c; (void)which; return 0; }
void rb_gc_step(Cpu *c, GuestFn *orig) { orig(c); }
void rb_rand_draw(Cpu *c, GuestFn *orig, int which) { (void)which; orig(c); }
int rb_slot_remote(u32 id) { (void)id; return 0; }
int rb_slot_remote_gc(u32 id) { (void)id; return 0; }
u32 rb_slot_phys(u32 id) { return id; }
void rb_pad(u32 id, u64 *buttons, i32 *lx, i32 *ly, i32 *rx, i32 *ry, i32 *lt, i32 *rt) {
    (void)id; (void)buttons; (void)lx; (void)ly; (void)rx; (void)ry; (void)lt; (void)rt;
}
int rb_pad_sampling(u64 *sampling) { (void)sampling; return 0; }
int rb_ra_predicting(void) { return 0; }
void rb_guest_writing(void *p, u64 n) { (void)p; (void)n; }   /* (hle_rb_state.c's state map) */
int rb_page_cold(const void *p) { (void)p; return 0; }
int net_match_on(void) { return 0; }
void rb_shadow_note(u64 at, u64 size) { (void)at; (void)size; }
int rb_net_fixed_clock(void) { return 0; }
int rb_online_match_now(void) { return 0; }   /* (hle_online_delay.c) */
int rb_net_between_matches(void) { return 0; }   /* (hle_env.c) */
int rb_net_fight_now(void) { return 0; }      /* (ipc_vi.c: low_latency's hold) */
#include "net_ping.h"
int rb_net_ping_view(NetPingView *v) { memset(v, 0, sizeof *v); return 0; }   /* (gpu_overlay.c: no online rollback fight here) */
int rb_net_match_on(void) { return 0; }       /* (gpu_overlay.c: no rollback match here) */
int rb_sd_hold_now(void) { return 0; }        /* (hle_online_delay.c) */
int rb_online_match_reported(void) { return 0; }   /* (hle_online_delay.c) */
int rb_online_self_cut(void) { return 0; }    /* (hle_online_delay.c) */
int rb_online_arena_decided(void) { return 0; }   /* (hle_online_delay.c) */
int rb_mastery_take(MatchMastery *out, int me) { (void)me; memset(out, 0, sizeof *out); return 0; }   /* (hle_online_delay.c: no fight read here) */
int rb_gn_fight_over(void) { return -1; }   /* (hle_online_delay.c, #686: no fight read here) */
int rb_fight_counts(long long *frame, long long *rollbacks) { *frame = 0; *rollbacks = -1; return 0; }   /* (gpu_vk.c: a lost device's report) */
#else
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#ifdef _WIN32
#include <intrin.h>
#endif
#ifdef __APPLE__
#include <sys/sysctl.h>   /* (cpu_brand) */
#endif
#ifdef __linux__
#include <errno.h>
#include <sys/uio.h>   /* process_vm_readv (peek) */
#include <unistd.h>
#endif
#include <xmmintrin.h>
#include <time.h>
#include <stdarg.h>
#include <math.h>

#include "host.h"
#include "frame_hooks.h"
#include "fp_mode.h"
#include "kernel_watch.h"   /* (kernel_rb_switch) */
#include "runahead.h"
#include "perf_fight.h"   /* (a pre-release's fight by fight: debug_perf_session.c) */
#include "net_backend.h"
#include "net_results.h"   /* (the lobby's count of matches played: online_report_match) */
#include "mastery_tag.h"   /* (the results' tag shows mastery points: hle_mastery_tag.c) */
#include "hle_rb_autodelay.h"   /* (0.6.0: the Auto input delay rule, SSBU Arena's v5) */

void kernel_rb_census(const void *self, u32 *alive, u32 *waiting, u32 *sleeping, u64 *busy, u32 max, u32 *nbusy);
void fiber_rb_census(u32 *live, u32 *running);

/* ---- the log's [rb] lines, kept (2026-11-04: a "Lost player 1" box on the owner's PC came with a play.log of a later
 * start, the session's own lines overwritten). Every line this file writes to the log is also kept, the last
 * RB_KEEP of them, and a lost player or a desync writes them to reports\rollback_<date>_<time>.txt (rb_keep_dump),
 * with the link's figures: the report stays whatever happens to play.log. */
#define RB_KEEP 3000
#define RB_KEEP_LINE 800   /* (240 before 0.6.4-rc.4: the pace line lost the waits' ms and the other game's speed) */
static char (*rb_kept)[RB_KEEP_LINE];
static unsigned rb_kept_n;
static SRWLOCK rb_kept_lock = SRWLOCK_INIT;
static int rb_fprintf(FILE *f, const char *fmt, ...) {
    char t[2048];
    va_list a;
    va_start(a, fmt);
    int n = vsnprintf(t, sizeof t, fmt, a);
    va_end(a);
    fputs(t, f);
    if (f != stderr) return n;
    AcquireSRWLockExclusive(&rb_kept_lock);
    if (!rb_kept) rb_kept = calloc(RB_KEEP, RB_KEEP_LINE);
    if (rb_kept) {
        SYSTEMTIME st; GetLocalTime(&st);
        for (const char *p = t; *p;) {
            const char *e = strchr(p, '\n');
            size_t len = e ? (size_t)(e - p) : strlen(p);
            snprintf(rb_kept[rb_kept_n++ % RB_KEEP], RB_KEEP_LINE, "%02d:%02d:%02d.%03d %.*s", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
                     (int)(len < RB_KEEP_LINE ? len : RB_KEEP_LINE), p);
            p += len + (e ? 1 : 0);
        }
    }
    ReleaseSRWLockExclusive(&rb_kept_lock);
    return n;
}
#define fprintf rb_fprintf
static char rb_kept_path[MAX_PATH];
static void rb_keep_dump(const char *why) {
    static double last;
    double now = (double)GetTickCount64();
    if (last && now - last < 20000) return;   /* (one report per event, not one per frame) */
    last = now;
#ifndef _WIN32   /* (host.c: with this system's own separator; Windows' made a file called "reports\rollback_..." beside the folder) */
    void rt_report_path(char *path, size_t n, const char *kind, const char *ext);
    rt_report_path(rb_kept_path, sizeof rb_kept_path, "rollback", "txt");
#else
    SYSTEMTIME st; GetLocalTime(&st);
    CreateDirectoryA("reports", NULL);
    snprintf(rb_kept_path, sizeof rb_kept_path, "reports\\rollback_%04d%02d%02d_%02d%02d%02d.txt", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
#endif
    FILE *f = fopen(rb_kept_path, "w");
    if (!f) { rb_kept_path[0] = 0; return; }
    fputs("Rollback netplay report (hle_rb_core.c rb_keep_dump): the log's last [rb] lines, oldest first.\n", f);
    fprintf(f, "Why: %s\n\n", why);
    AcquireSRWLockShared(&rb_kept_lock);
    unsigned n = rb_kept_n < RB_KEEP ? rb_kept_n : RB_KEEP;
    for (unsigned i = rb_kept_n - n; rb_kept && i < rb_kept_n; i++) { fputs(rb_kept[i % RB_KEEP], f); fputc('\n', f); }
    ReleaseSRWLockShared(&rb_kept_lock);
    fclose(f);
    fprintf(stderr, "[rb] report: %s written (%s)\n", rb_kept_path, why);
}

static void savestates(Cpu *c, u64 frame);

#define SAFE_POINT 0x710374A0D4ull
#define WINDOW 600   /* fight frames per summary line (10 s) */

int rb_on, rb_log;
/* A rollback's load and catch-up under way (set before the load, so vi_rb_load sees it; off when caught up,
 * refused or the fight over). Run-ahead's hidden frames set rb_fast too but never this. */
static volatile int rb_catchup;
static int clock_on = 1;   /* SSBU_RB_CLOCK=0: the real clock in fights too (kernel.c rt_ticks) */
void rb_clock_frame(int fight, u64 gpu_now);   /* (kernel.c) */
static double quiet_limit_ms = 4;

static double now_ms(void) {
    static LARGE_INTEGER f;
    LARGE_INTEGER t;
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t);
    return (double)t.QuadPart * 1000.0 / (double)f.QuadPart;
}

static void frame_end_before(Cpu *c, const u64 args[8], void *ctx);
static void frame_end_after(Cpu *c, const u64 args[8], void *ctx);
static void mods_error_tick(Cpu *c);   /* (a match stopped for its mods: online_mods_differ) */
static void quit_held_tick(Cpu *c);   /* (the opponent-quit notice's held error: SSBU_QUIT_NOERR) */
static void record_before(Cpu *c, const u64 args[8], void *ctx);
static void record_after(Cpu *c, const u64 args[8], void *ctx);
static int rb_by_default;   /* (rollback netplay on because the game was started online: net.h's net_rollback_default) */
int net_rollback_default(void);   /* (net.h) */

__attribute__((constructor)) static void rb_init(void) {
    const char *log = getenv("SSBU_RB_LOG"), *q = getenv("SSBU_RB_QUIET_MS");
#ifdef __APPLE__
    {   void mac_folder(void); mac_folder(); }   /* (host.c: the settings files' folder, before the first of them is read) */
#endif
    /* (run-ahead, display.ini's runahead = 1-3, needs the savestates, with the write watch on from the first module;
     * SSBU_RUNAHEAD, which kernel_rb_switch reads itself, wins, 0 included) */
    {   extern int kernel_rb_wanted; int display_runahead(void); const char *e = getenv("SSBU_RUNAHEAD");
        if (!(e && *e) && display_runahead() > 0) kernel_rb_wanted = 1; }
    /* (rollback netplay on by default online: started with --online and a lobby or a room to play in, SSBU_RB not set,
     * online_rollback.txt not "off"; its net mode then the game's own matches, Quickplay and Local Wireless rooms:
     * SSBU_RB_NET=online's, below) */
    {   extern int kernel_rb_online; const char *e = getenv("SSBU_RB");
        if (!(e && *e) && net_rollback_default()) kernel_rb_online = rb_by_default = 1; }
    rb_on = kernel_rb_switch();
#ifdef __linux__   /* (Linux's game asked for rollback online but has it off - kernel.c's kernel_rb_auto_allowed) */
    if (!rb_on && rb_by_default) {
        const char *l = getenv("SSBU_RB_LINUX");
        fprintf(stderr, "[rb] rollback netplay off: the game's own netcode (%s)\n", l && *l == '0' ? "SSBU_RB_LINUX=0" :
                "this Linux kernel can't list written pages, 6.7 or newer does; SSBU_RB_LINUX=1 turns it on anyway");
        if (!(l && *l == '0')) perf_fight_left("kernel", 0, 0);   /* (a word of its own in a pre-release's data, not "off") */
    }
#endif
    if (!rb_on) { void rbw_off_here(void); rbw_off_here(); }
    if (!rb_on) return;   /* (off: no hook, no line; the wraps only call the game's functions) */
    rb_log = log && *log && *log != '0';
    if (q && *q) quiet_limit_ms = atof(q);
    const char *ck = getenv("SSBU_RB_CLOCK");
    if (ck && *ck == '0') clock_on = 0;
    /* the frame end and the record builder through their frame hooks (hle_each_frame.c holds the wraps) */
    frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_NETPLAY, frame_end_before, frame_end_after, NULL);
    frame_hook_add(FRAME_HOOK_RECORD, FRAME_ORDER_NETPLAY, record_before, record_after, NULL);
    if (getenv("SSBU_RB") && *getenv("SSBU_RB") && *getenv("SSBU_RB") != '0')
        fprintf(stderr, "[rb] rollback netplay on (SSBU_RB; savestates: F7 save, F8 load)\n");
    else if (rb_by_default)
        fprintf(stderr, "[rb] rollback netplay on (started online, Online > Rollback netcode on; off or SSBU_RB=0: the game's own netcode)\n");
    else fprintf(stderr, "[rb] savestates on for run-ahead (SSBU_RUNAHEAD or display.ini's runahead)\n");
}

/* lib::Singleton<app::FighterManager>::instance_ -> FighterManager -> its impl; +0xd2 is set while a fight
 * runs (ready-go to game set), as ssbu-recomp's run-ahead reads it (ra_fight_on). */
static int net_mode;   /* (the net mode: defined with its state below) */
static long long net_desyncs;   /* (likewise) */
/* (net mode) a match is set up for the players: armed by player 1's record built from the match set-up (0x710178f3b8),
 * not by the other screens that build records too - the controls screen (0x7103302aa0) with its test fight, which
 * waited for players and stayed black (10-31). A fight that starts unarmed is played here alone, as offline. */
static int net_armed; static long long net_armed_at = -1;   /* (the fights before the match net_armed was set for) */
#define MATCH_SETUP_CALLER 0x710178f3b8ull
/* (the controls screen's test fight sets the fighter manager's + 0xd2 and leaving it doesn't clear it: character select
 * then read as a fight, the pads keyed by a logic frame standing still - the controls dead, both games stuck. In net
 * mode an unarmed screen is never a fight, and a flag left over when a match is armed counts only once the game has
 * cleared it (as it loads the match) and set it again at GO!) */
static int net_leftover;
static int net_online, online_match;              /* (SSBU_RB_NET=online: defined with its section below) */
static void online_forget(const char *why);
static void online_here(void);
static void online_arena_note(void);
static void online_here_busy(void);
int net_peer_name(u32 ip, char out[33]);   /* (net_relay.c) */
static void online_left_over(int fight);
static int fight_flag(void) {
    static u64 inst = 1;
    if (inst == 1) {
        inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
        fprintf(stderr, "[rb] FighterManager instance: %#llx%s\n", inst, inst ? "" : " (not exported: fights can't be told apart)");
    }
    if (!inst) return 0;
    u64 mgr = ld64(inst), impl = mgr ? ld64(mgr) : 0;
    return impl && ld8(impl + 0xd2);
}
static int fight_on(void) {
    int on = fight_flag();
    if (net_mode == 2) {
        if (!net_armed) return 0;
        /* (Online mode: a fight with no set-up of its own - Quickplay's next game with the same player reuses the match
         * block, the game's own records back in it - is the game's own netcode's, on both games alike) */
        if (net_online && !online_match && on) { online_forget("a fight with no set-up of its own (a rematch): the game's own netcode plays it"); net_armed = 0; return 0; }
        if (net_leftover) { if (!on) net_leftover = 0; return 0; }
    }
    return on;
}

static struct {
    long long points, fights, frames;   /* safe points seen, fights started, fight frames */
    int in_fight;
    DWORD thread;                       /* the host thread the safe point runs on */
    int thread_changed;
    uintptr_t sp_ref;                   /* the fight's first frame's SP */
    long long sp_same, sp_other;
    uintptr_t sp_lo, sp_hi;
    long long quiet, not_quiet;         /* frames every other thread reached a wait within the limit, or not */
    double quiet_ms[WINDOW]; int nq;    /* time to quiet, for the percentiles */
    u32 alive_max, sleeping_max, fib_live_lo, fib_live_hi, fib_run_max;
    struct { u64 id; long long n; } busy[16]; int nb;
    double last_t, gap_lo, gap_hi, gap_sum; long long ngap;
    long long win;
    int idle;                           /* this fight: no savestate work (run-ahead off, no rollback or test mode) */
} S;

static int cmp_d(const void *a, const void *b) { double x = *(const double *)a, y = *(const double *)b; return (x > y) - (x < y); }

static void summary(const char *why) {
    char busy[400] = ""; size_t n = 0;
    for (int i = 0; i < S.nb && n < sizeof busy - 40; i++)
        n += snprintf(busy + n, sizeof busy - n, "%s#%llu x%lld", i ? ", " : "", S.busy[i].id, S.busy[i].n);
    double p50 = 0, p95 = 0, pmax = 0;
    if (S.nq) {
        qsort(S.quiet_ms, S.nq, sizeof *S.quiet_ms, cmp_d);
        p50 = S.quiet_ms[S.nq / 2]; p95 = S.quiet_ms[S.nq * 95 / 100]; pmax = S.quiet_ms[S.nq - 1];
    }
    fprintf(stderr, "[rb] %s: fight %lld, %lld frames | SP %s (%lld same as frame 1 %#llx, %lld other, range %#llx..%#llx)%s | "
            "quiet within %.1f ms: %lld of %lld (p50 %.2f p95 %.2f max %.2f ms), threads %u, sleeping up to %u, busy: %s | "
            "fibers live %u..%u, running up to %u | frame gap %.1f..%.1f ms (mean %.2f)\n",
            why, S.fights, S.frames, S.sp_other ? "VARIES" : "steady", S.sp_same, (unsigned long long)S.sp_ref, S.sp_other,
            (unsigned long long)S.sp_lo, (unsigned long long)S.sp_hi, S.thread_changed ? " | SAFE POINT CHANGED THREAD" : "",
            quiet_limit_ms, S.quiet, S.quiet + S.not_quiet, p50, p95, pmax, S.alive_max, S.sleeping_max, S.nb ? busy : "none",
            S.fib_live_lo, S.fib_live_hi, S.fib_run_max, S.ngap ? S.gap_lo : 0, S.gap_hi, S.ngap ? S.gap_sum / S.ngap : 0);
    /* the window's figures start again; the SP reference and the fight stay */
    S.sp_same = S.sp_other = 0; S.sp_lo = S.sp_hi = S.sp_ref;
    S.quiet = S.not_quiet = 0; S.nq = 0; S.alive_max = S.sleeping_max = S.fib_run_max = 0;
    S.fib_live_lo = ~0u; S.fib_live_hi = 0; S.nb = 0; S.gap_lo = 1e9; S.gap_hi = 0; S.gap_sum = 0; S.ngap = 0; S.win = 0;
}

static void note_busy(u64 id) {
    for (int i = 0; i < S.nb; i++) if (S.busy[i].id == id) { S.busy[i].n++; return; }
    if (S.nb < 16) { S.busy[S.nb].id = id; S.busy[S.nb++].n = 1; }
}

/* The profile of re-run frames (SSBU_RB_RING): per frame run again, k = 0 for those whose
 * presentation work is left out (rb_fast > 1), 1 for the last one (all of it): the game's part
 * (from the safe point's return to the next one), the safe point's census wait, and the save's
 * parts (hold and GPU drain, memory, the rest). SSBU_RB_PROFILE=<s>: also the sampling profiler
 * (debug_profile.c) for <s> seconds from the first load, sampling only while frames run again. */
extern volatile LONG rb_fast;
static double fp_census_last, fp_hash_last, fp_in, fp_out, fp_sum[2][7];   /* (fp_hash_last: the test's own fight hash, this frame) */
static long long fp_n[2];
static int fp_fast, fp_loaded;
extern double rb_save_ms[3];
extern double rb_save_parts[4]; extern long long rb_save_count; extern long long rb_save_gpu_pages, rb_save_gpu_overrun; extern long long rb_gdef_saves, rb_gdef_inline, rb_gdef_pages, rb_gdef_lost; extern double rb_gdef_wait_ms; extern double rb_load_parts[6]; extern long long rb_load_count;
extern long long rb_save_away_waits, rb_save_away_refused;   /* (hle_rb_state.c: parking, GPU drain, memory, in all) */
void profile_start_gated(double seconds);
static void tape_clear(void);
static void tag_restore(const char *why);
static void net_left_send(void);
static void net_gone_reset(void);
static int ra_engaged;              /* (run-ahead, below: on in this fight) */
static void ra_fight_over(void);
static int rb_idle(void);   /* (below: nothing in this fight needs the savestates) */
static void online_restore(void);   /* (SSBU_RB_NET=online, below) */
static void online_fight_start(void);
static void online_forget(const char *why);
static void rb_pin(int on);   /* (thread placement: above net_step) */
static void gc_skipf_summary(void);   /* (with rb_skipf, below) */
static u32 pr_sp_lf;   /* (#181: the logic frame at the last fight safe point, rb_pad's census) */
static int net_self_cut;           /* (this game cut off from the others in the fight: net_all_gone, below) */
static int sd_holding;              /* (a sudden death may follow the fight just over: sd_hold_begin, below) */
static volatile int sd_left;        /* (... and another game said it left meanwhile) */
static int sd_hold_begin(Cpu *c);
static void sd_hold_arm(Cpu *c);
static void sd_hold_frame(Cpu *c);
static void sd_hold_end(const char *why);
static void sd_hold_fight(void);
int rb_shadow_drop_on(void);   /* (hle_rb_state.c: the copy of memory given back once a match is over) */
void rb_shadow_drop_step(void);
static void dcd_pre_start(void);   /* (SSBU_RB_DCDEFER_PRE: what the game gives back kept committed from the set-up's copy on, below) */
static void dcd_pre_fight(int deferred);
static void dcd_pre_drop(const char *why);
static void ms_fight_start(void);   /* (OpenSmash mastery points: what this game saw of the match, below) */
static void ms_fight_end(void);
static void watch_fight_over(void);
static void perf_net_over(void);   /* (debug_perf_session.c: a pre-release's fight by fight, below) */
static void perf_net_live(void);
static int gen_fight;              /* (this fight is a networked one that has begun: its generators are compared, below) */
static void gen_report(void);
static void auto_cost_fight_end(void);   /* (0.6.0 Auto delay v5: this PC's rollback cost, below) */
static void ms_gn_frame(void);
static void ms_sample(void);
static void ap_step(u32 key, int over);   /* (what both games said of the frames after a desync, below) */
static void safe_point(Cpu *c, uintptr_t sp) {
    S.points++;
    int on = fight_on();
    if (!on) {
        if (!S.in_fight) ms_gn_frame();   /* (#686: a fight of the game's own netcode, read for its mastery) */
        if (S.in_fight) {
            watch_fight_over();   /* (delayed spectating: the stream's end) */
            ms_fight_end();   /* (before the match's report: online_restore) */
            int hold = sd_hold_begin(c);   /* (a tie: the match goes on with a sudden death, the same match's next fight) */
            summary(hold ? "fight over (a sudden death may follow)" : "fight over"); S.in_fight = 0; rb_pin(0); gc_skipf_summary();
            { void perf_rb_fight(int desyncs); perf_rb_fight(net_mode == 2 ? (int)net_desyncs : 0); }   /* (debug_perf_session.c) */
            if (net_mode == 2) { perf_net_over(); ap_step(~0u, 1); if (gen_fight) gen_report(); gen_fight = 0; }
            auto_cost_fight_end();   /* (0.6.0 Auto delay v5: the fight's catch-ups -> this PC's rollback cost for the next Auto pick) */
            if (!hold) online_restore();   /* (an Online match: the game's own set-up back for its results) */
            { void rb_state_map_fight(int on); rb_state_map_fight(0); }   /* (hle_rb_state.c: the alias area writable again) */
            ra_fight_over();   /* (before the catch-up's end below: run-ahead's hidden frame is not one) */
            if (net_mode == 2 && !hold) net_left_send();   /* (the others stop waiting for this game's pads: v0.9) */
            /* (the other players' name tags out of this PC's list now: the game saves its list as the results come,
             * and a slot put back only after them had been saved with the friend's tag in it - gc2: 3 copies) */
            if (!hold) tag_restore("the fight is over");
            /* A catch-up still running when the fight ended (a rollback at the last KO): its mode - presentation
             * work left out, the vsync thread unpaced - was only switched off at fight safe points, so it stayed on
             * through the results screen, which crashed in the job system (stress3, twopc13: main+0x35c4580, both
             * on the game that rolled back, both as the fight ended). Ended here, and any held threads let go. */
            if (rb_fast > 0) {
                fprintf(stderr, "[rb] the fight ended in the middle of a catch-up (%ld frames left): catch-up mode off\n", (long)rb_fast);
                InterlockedExchange(&rb_fast, 0);
            }
            rb_catchup = 0;
            { void rb_release_held(void); rb_release_held(); }
            if (net_mode == 2) { void rb_ring_drop(void); rb_ring_drop(); }   /* (the GO! freeze: no undo of the next loading at the next fight's first save) */
            if (net_mode == 2 && !hold) { int rb_shadow_drop(void); rb_shadow_drop(); }   /* (hle_rb_state.c SSBU_RB_SHADOW_DROP: the copy of memory given back, a little each frame from here) */
            { void rb_stacks_release(void); rb_stacks_release(); }
            { void kernel_rb_defer_fight(int on); kernel_rb_defer_fight(0); }   /* (kernel.c SSBU_RB_DCDEFER: what the game gave back in the fight, decommitted now) */
            { void kernel_dcd_hold(int on); kernel_dcd_hold(0); }   /* (kernel.c SSBU_DCDEFER_ALL: kept outside a fight again from now on) */
            if (hold) sd_hold_arm(c);
        } else { if (sd_holding) sd_hold_frame(c); rb_shadow_drop_step(); }
        { u32 fiber_rb_sweep(u32 most), fiber_rb_sweep_states(u32 most); fiber_rb_sweep(64); fiber_rb_sweep_states(8); }   /* (hle_fiber.c SSBU_RB_FIBER_FREE: the stacks kept for the states, once none is alive) */
        return;
    }
    double t = now_ms();
    if (!S.in_fight) {
        if (sd_holding) sd_hold_fight();
        tape_clear();
        S.in_fight = 1; S.fights++; S.frames = 0; S.thread = GetCurrentThreadId(); S.thread_changed = 0;
        S.sp_ref = sp; S.last_t = 0;
        /* (run-ahead off in the settings menu and no rollback: this fight needs no savestates, so no state map, no wait
         * for the other threads at each frame - the cost a player saw after turning run-ahead off, until a restart) */
        S.idle = rb_idle();
        if (!S.idle) { void rb_state_map_fight(int on); rb_state_map_fight(1); }   /* (hle_rb_state.c: the fight's first save turns the state map on) */
        /* (kernel.c SSBU_RB_DCDEFER: an online rollback fight keeps what the game gives back committed until it ends) */
        if (!S.idle && net_mode == 2) { void kernel_rb_defer_fight(int on); kernel_rb_defer_fight(1); dcd_pre_fight(1); }
        else { dcd_pre_fight(0); fprintf(stderr, "[rb] this fight needs no savestates (run-ahead off, no rollback): no per-frame work\n"); }
        summary("fight start");   /* (clears the window; its numbers are all zero) */
        if (net_mode == 2) net_gone_reset();
        online_fight_start();
        ms_fight_start();
        S.sp_same = 0;
    } else if (S.last_t) {
        double g = t - S.last_t;
        if (g < S.gap_lo) S.gap_lo = g;
        if (g > S.gap_hi) S.gap_hi = g;
        S.gap_sum += g; S.ngap++;
    }
    /* (run-ahead turned off mid-fight: its savestate work stops from the next frame, once its own cycle has ended) */
    if (!S.idle && !ra_engaged && rb_idle()) {
        void rb_state_map_fight(int on); rb_state_map_fight(0);
        S.idle = 1;
        fprintf(stderr, "[rb] run-ahead off: no savestate work for the rest of this fight\n");
    }
    S.frames++;
    pr_sp_lf = ld32(0x71052c5184ull);   /* (LOGIC_FRAME, defined below) */
    ms_sample();
    if (GetCurrentThreadId() != S.thread) S.thread_changed = 1;
    if (sp == S.sp_ref) S.sp_same++; else S.sp_other++;
    if (sp < S.sp_lo) S.sp_lo = sp;
    if (sp > S.sp_hi) S.sp_hi = sp;

    u32 alive, waiting, sleeping, nbusy; u64 busy[16];
    double t0 = now_ms(), waited;
    for (;;) {
        kernel_rb_census(c->thread, &alive, &waiting, &sleeping, busy, 16, &nbusy);
        waited = now_ms() - t0;
        if (!nbusy || waited >= quiet_limit_ms || rb_fast > 0 || ra_engaged || S.idle) break;   /* (no waiting in the frames of a catch-up or of run-ahead: M1's measure only) */
        SwitchToThread();
    }
    fp_census_last = waited;
    if (!nbusy) { S.quiet++; if (S.nq < WINDOW) S.quiet_ms[S.nq++] = waited; }
    else { S.not_quiet++; for (u32 i = 0; i < nbusy && i < 16; i++) note_busy(busy[i]); }
    if (alive > S.alive_max) S.alive_max = alive;
    if (sleeping > S.sleeping_max) S.sleeping_max = sleeping;
    u32 live, running;
    fiber_rb_census(&live, &running);
    if (live < S.fib_live_lo) S.fib_live_lo = live;
    if (live > S.fib_live_hi) S.fib_live_hi = live;
    if (running > S.fib_run_max) S.fib_run_max = running;
    if (rb_log && S.frames <= 5)
        fprintf(stderr, "[rb] fight frame %lld: SP %#llx, %u threads, %u waiting, %u sleeping, %u busy after %.2f ms, fibers %u (%u running)\n",
                S.frames, (unsigned long long)sp, alive, waiting, sleeping, nbusy, waited, live, running);
    S.last_t = now_ms();   /* (after the census: the gap is the game's own time) */
    if (++S.win == WINDOW) summary("in fight");
}

/* M2: savestates, at the safe point. F7 saves, F8 loads (F1-F6 are the runtime's own keys).
 * SSBU_RB_AUTO=<frame>,<every>[,<count>]: in a fight, save at fight frame <frame>, then load it
 * every <every> frames, <count> times (default 100): the stress test. A load comes back through
 * rb_save's call (hle_rb_state.c), so nothing may follow these calls but the return. */
int rb_save(Cpu *c, u64 frame);   /* 1 saved, 0 not, 2 a load came back here */
void rb_load(Cpu *c, u64 frame);
void rb_load_age(Cpu *c, u64 frame, int age);
void rb_ring_size(int n);
int rb_ring_count(void);
void rb_quiet(int q);
int gfx_window_focused(void);
static long long auto_at = -1, auto_every, auto_left = 100, auto_next;
static long long bench_from = -1, bench_n;

/* SSBU_RB_RING=<frame>,<every>,<depth>,<count>[,<states kept>] (M3, the ring): from fight frame
 * <frame>, a save at every frame; every <every> frames, a load of the state <depth> frames back,
 * <count> times, and the game goes on from there (the frames since run again, with their input
 * from the tape: at normal speed here; rollback proper runs them within one frame, M4). Each fight
 * frame's state (fight_frame) is kept by logic frame the first time it runs; when it runs again
 * after a load, it must be the same. */
static long long ring_from = -1, ring_every, ring_depth, ring_left, ring_since, ring_loads;
static long long ring_same, ring_diff, ring_saves;
static double ring_save_ms, ring_save_max, ring_load_ms, ring_load_max, ring_load_t0;
static struct FFrame *ring_first;   /* by logic frame */
/* M4: after a load, the frames up to where the game was run again without pacing and unseen
 * (ipc_vi.c's vsync thread neither waits for the refresh nor presents while rb_fast > 0), as
 * rollback must, within a frame. SSBU_RB_FAST=0: at normal speed, shown (the M3 test). */
extern volatile LONG rb_fast;   /* (kernel.c) */
static int skip_mask = -1, lite_mask = -1;
static volatile int lite_in_post;   /* (below: lite_skipped_now) */
static long long kicks_skipped, lite_skipped;
static int fast_on = -1;
static long long caught_up;
static double catchup_ms, catchup_max;
#define RING_FRAMES 65536
static void ring_test(Cpu *c, u64 frame);

/* SSBU_RB_VERIFY=<frame>,<k>[,<rounds>]: the replay check. In a fight, save at fight frame <frame>,
 * run <k> frames and keep a copy of guest memory (the reference), then <rounds> times (default 5):
 * load, run the same <k> frames, compare with the reference (hle_rb_state.c rb_ref_compare). The
 * pads must be the same each time: nobody touches the controls. */
void rb_ref_capture(Cpu *c);
void rb_ref_compare(Cpu *c, long long round);
static long long ver_at = -1, ver_k, ver_rounds = 5, ver_since, ver_round;
static int ver_phase;   /* 0 waiting, 1 running to the reference, 2 replaying, 3 done */

/* ---- the input tape --------------------------------------------------------------------
 * Rollback replays frames with the input they had. In a fight, each player's pad state
 * (hle_hid.c npad_state, after the pad, keyboard and SSBU_INPUT) is keyed by the logic frame:
 * the game's counter at 0x71052c5184, which moves once per logic frame and is guest memory, so
 * a load puts it back. The first read of a frame records what the pad gives; every later read of
 * that frame, in this pass or in a replay after a load, gets the recorded state. The sampling
 * number the game sees follows the same counter in a fight, so it is the same in a replay too.
 * SSBU_RB_TAPE=0: no tape (live input in replays: the control).
 * SSBU_RB_INPUT="<period>;<frame>:<button>[/<hold frames>],...": test input for player 1 on WALL
 * time (60ths of a second since start, modulo <period>), so a replay's live input differs from
 * the first pass's and only the tape can make them the same. Buttons: A B X Y L R ZL ZR, and
 * SLEFT SUP SRIGHT SDOWN for the left stick. */
typedef struct PadRec { u8 have; u64 buttons; i32 lx, ly, rx, ry, lt, rt; } PadRec;
static struct { PadRec *rec; u32 cap; } tape[8];
static SRWLOCK tape_lock = SRWLOCK_INIT;
static int tape_on = -1;
static long long tape_recorded, tape_replayed;
static volatile LONG64 rb_sampling, rb_sampling_base;
static struct { int at, hold; u64 button; int stick; } tin[64];
static int ntin = -1, tin_period;
#define LOGIC_FRAME 0x71052c5184ull
/* (#181) A logic frame can last more than one frame: in a slow motion (a KO's zoom, the fight's last KO) the logic frame
 * stands still for 2 to 8 frames or more while the fight goes on (motion frames on by 0.5 or less, the generators drawn).
 * The fight hash, kept and compared by logic frame, is taken at the first frame of each, the one every game and every
 * run of it have alike; a hash of a later one (the second half of a half-speed frame) was compared with the first's, and
 * which one a game sent depended on when it sent: the "DIFFERENT" runs again and the desyncs at KOs. Once a safe point;
 * a load sets it to the loaded state's logic frame (the next frame may be a later one of the same). */
static u32 lf_last = 0xffffffffu;
static long long lf_fight = -1;
static int logic_frame_new(u32 key) {
    if (lf_fight != S.fights) { lf_fight = S.fights; lf_last = 0xffffffffu; }
    int n = key != lf_last;
    lf_last = key;
    return n;
}
static void logic_frame_loaded(void) { lf_fight = S.fights; lf_last = ld32(LOGIC_FRAME); }

static void test_input_parse(void) {
    ntin = 0;
    const char *s = getenv("SSBU_RB_INPUT");
    if (!s || sscanf(s, "%d", &tin_period) != 1 || tin_period <= 0 || !(s = strchr(s, ';'))) return;
    static const char *const names[] = {"A", "B", "X", "Y", "LSTICK", "RSTICK", "L", "R", "ZL", "ZR"};
    static const char *const sticks[] = {"SLEFT", "SUP", "SRIGHT", "SDOWN"};
    for (s++; *s && ntin < 64;) {
        char name[16] = {0}; int at, hold = 5, n = 0;
        if (sscanf(s, "%d:%15[A-Z]%n", &at, name, &n) < 2) break;
        s += n;
        if (*s == '/') { n = 0; sscanf(s + 1, "%d%n", &hold, &n); s += 1 + n; }
        tin[ntin].at = at; tin[ntin].hold = hold; tin[ntin].button = 0; tin[ntin].stick = -1;
        for (int b = 0; b < 10; b++) if (!strcmp(name, names[b])) tin[ntin].button = 1ull << b;
        for (int k = 0; k < 4; k++) if (!strcmp(name, sticks[k])) tin[ntin].stick = k;
        if (tin[ntin].button || tin[ntin].stick >= 0) ntin++;
        if (*s == ',') s++;
    }
    fprintf(stderr, "[rb] test input on wall time: %d presses, every %d frames\n", ntin, tin_period);
}

static void tape_clear(void) {
    AcquireSRWLockExclusive(&tape_lock);
    for (int i = 0; i < 8; i++) if (tape[i].rec) memset(tape[i].rec, 0, sizeof(PadRec) * tape[i].cap);
    ReleaseSRWLockExclusive(&tape_lock);
    /* (#181) In an online fight the pads' sampling number is the same on every PC: the base is the next multiple of 2^32
     * above every number given before, not this PC's own count of menu polls + 1000 (a different count on each PC). The
     * game does not read it (13.0.4: both of its GetNpadState calls, 0x7103666c60 and 0x71036682e0, read the buttons,
     * sticks, attributes and GC triggers, never the sampling number), so it could not split two PCs; it is the same on
     * both all the same, as everything a fight is built from. */
    if (net_mode == 2) rb_sampling_base = (LONG64)(((u64)rb_sampling + 1000 + 0xffffffffull) & ~0xffffffffull);
    else rb_sampling_base = rb_sampling + 1000;
}

static double seg_poll, seg_fe_in, seg_fe_out;   /* (the profile of re-run frames: this frame's marks) */
static volatile LONG64 pr_hist[2][5], pr_reads_p0;   /* (#181: pad reads in fights by [another thread than the safe point's][logic frame - the safe point's, -2..+2]) */
static int net_pad_for(u32 id, u32 key, u64 *buttons, i32 *lx, i32 *ly, i32 *rx, i32 *ry, i32 *lt, i32 *rt);
/* (net mode: from a match set-up until the fight, players 1 and 2 hold nothing: in the entrance and countdown
 * each PC would read its own controllers in both slots - different devices, not exchanged.) */
static volatile LONG net_countdown;
/* (net mode) this game's own player's pad reads in this fight, and those with a button or the left stick pushed, and
 * the logic frame of the first such read: net_report says them, with this PC's controller slot they came from */
static volatile LONG64 own_reads, own_live; static volatile u32 own_first;   /* (pads are read on several threads) */
static int net_n;   /* (players in net mode: defined with the net mode's state below) */
/* SSBU_RB_NET_EARLY=1: the extras made while two PCs' fights started apart for another reason (twopc2-5, the
 * lobbies wired differently): dropped refreshes cleared outside fights too, and the fixed clock from the match
 * set-up. Off by default from twopc13 on (to be shown unneeded). */
static int net_early = -1;
static int net_early_on(void) { if (net_early < 0) { const char *e = getenv("SSBU_RB_NET_EARLY"); net_early = e && *e == '1'; } return net_early; }
static int net_local;                 /* (this game's player: defined with the net mode's state below) */
volatile LONG net_results;            /* (the results screen: see net_results_frame) */
volatile LONG net_menu_mine;          /* (this game's player's A and B there, as rb_pad read them) */
volatile LONG net_menu_remote[8];     /* (each other player's, from its game) */
static volatile LONG net_results_a;    /* (#389: each player's A pressed on the results, a bit a player) */
static double net_results_t0;         /* (when this game's results began, now_ms) */
#define RESULTS_A_AFTER_MS 500.0      /* (an A counts from half a second into the results: not one held from the fight) */
/* (offline) Is the game paused: the logic frame the same as at the last fight frame, outside a load's re-run frames?
 * Worked out once a fight frame; pz_extra counts paused frames, to keep the pads' sampling number moving. */
static u32 pz_logic = 0xffffffffu; static long long pz_frames = -1; static int pz_paused; static volatile LONG64 pz_extra;
static int rb_paused(void) {
    if (S.frames != pz_frames) {
        u32 lf = ld32(LOGIC_FRAME);
        pz_paused = rb_fast <= 0 && lf == pz_logic;
        if (pz_paused) InterlockedIncrement64(&pz_extra);
        pz_logic = lf; pz_frames = S.frames;
    }
    return pz_paused;
}
static void bn_mark(const char *what, unsigned key);   /* (the bench's trace, below) */
void rb_pad(u32 id, u64 *buttons, i32 *lx, i32 *ly, i32 *rx, i32 *ry, i32 *lt, i32 *rt) {
    if (net_countdown && !S.in_fight && id < (u32)net_n) { *buttons = 0; *lx = *ly = *rx = *ry = *lt = *rt = 0; return; }
    if (net_results && !S.in_fight && id < (u32)net_n) {   /* (the results screen: this player's A and B on every card) */
        if ((int)id == net_local) InterlockedExchange(&net_menu_mine, (LONG)(*buttons & 3));
        else { *buttons = (u64)(net_menu_mine | net_menu_remote[id]); *lx = *ly = *rx = *ry = *lt = *rt = 0; }
        return;
    }
    if (!rb_on || !S.in_fight || id >= 8) return;
    /* The pause menu (10-31: it hung, offline and online). Every pad in a fight is keyed by the logic frame, which
     * stands still while paused, so the + that opened it came back on every read and nothing got out. In net mode
     * + is taken out of every player's pads in a fight (as the official online play has no pause; version 11: every
     * game does it); offline, while the logic frame stands still the pads are live, not the tape. */
    /* (v0.9.3: only in an online fight - Training, or the controls screen's test fight, played here alone, pauses as
     * offline: + was taken there too, and Training has no other way out) */
    if (net_mode == 2 && net_armed) *buttons &= ~(1ull << 10);
    else if (rb_paused()) return;
    if (net_mode == 2 && net_armed && (int)id == net_local) {   /* (this game's own player's pad, as read here: net_report) */
        InterlockedIncrement64(&own_reads);
        if (((*buttons & 0xfff) || *lx < -8192 || *lx > 8192 || *ly < -8192 || *ly > 8192) && InterlockedIncrement64(&own_live) == 1)
            own_first = ld32(LOGIC_FRAME);
    }
    if (id == 0 && !seg_poll) seg_poll = now_ms();
    if (ntin < 0) test_input_parse();
    if (tape_on < 0) { const char *e = getenv("SSBU_RB_TAPE"); tape_on = !(e && *e == '0'); }
    if (id == 0 && ntin > 0) {
        int f = (int)(rt_now_ns() / 16666667ull % (u64)tin_period);
        for (int i = 0; i < ntin; i++) {
            if (f < tin[i].at || f >= tin[i].at + tin[i].hold) continue;
            *buttons |= tin[i].button;
            switch (tin[i].stick) {
            case 0: *lx = -32767; break;
            case 1: *ly = 32767; break;
            case 2: *lx = 32767; break;
            case 3: *ly = -32767; break;
            }
        }
    }
    {   /* (#181) where the game reads the pads: which thread, the logic frame against the last safe point's, reads a frame */
        u32 lf = ld32(LOGIC_FRAME);
        int other = GetCurrentThreadId() != S.thread, d = (int)(lf - pr_sp_lf);
        int b = d < -1 || d > 2 ? 0 : d + 2;
        InterlockedIncrement64(&pr_hist[other][b]);
        if (id == 0) InterlockedIncrement64(&pr_reads_p0);
        if (!other) { bn_mark(id == 0 ? "poll0" : "poll", lf); lite_in_post = 0; }
    }
    if (net_pad_for(id, ld32(LOGIC_FRAME), buttons, lx, ly, rx, ry, lt, rt)) {   /* (loop mode: the bots, M5) */
        if (net_mode == 2) *buttons &= ~(1ull << 10);   /* (the other players' too, as they came) */
        return;
    }
    {   void ra_pad_read(u32 id, u64 buttons); ra_pad_read(id, *buttons); }
    if (!tape_on || ra_engaged) return;   /* (run-ahead: every read live; a tape would hand the real frame the predicted one's read) */
    u32 key = ld32(LOGIC_FRAME);
    if (key >= (1u << 20)) return;
    AcquireSRWLockExclusive(&tape_lock);
    if (key >= tape[id].cap) {
        u32 cap = tape[id].cap ? tape[id].cap : 4096;
        while (cap <= key) cap *= 2;
        PadRec *r = realloc(tape[id].rec, sizeof(PadRec) * cap);
        if (r) { memset(r + tape[id].cap, 0, sizeof(PadRec) * (cap - tape[id].cap)); tape[id].rec = r; tape[id].cap = cap; }
    }
    if (key < tape[id].cap) {
        PadRec *r = &tape[id].rec[key];
        if (r->have) {
            *buttons = r->buttons; *lx = r->lx; *ly = r->ly; *rx = r->rx; *ry = r->ry; *lt = r->lt; *rt = r->rt;
            tape_replayed++;
        } else {
            r->have = 1; r->buttons = *buttons; r->lx = *lx; r->ly = *ly; r->rx = *rx; r->ry = *ry; r->lt = *lt; r->rt = *rt;
            tape_recorded++;
        }
    }
    ReleaseSRWLockExclusive(&tape_lock);
    {   /* the first reads in a fight: which thread, which logic frame, at which safe point */
        static int shown; static long long fight_shown;
        if (fight_shown != S.fights) { fight_shown = S.fights; shown = 0; }
        if (id == 0 && shown < 12) {
            shown++;
            fprintf(stderr, "[rb] pad read: player 1, thread %lu, logic frame %u, fight frame %lld, buttons %#llx\n",
                    GetCurrentThreadId(), key, S.frames, (unsigned long long)*buttons);
        }
    }
}

/* In a fight: the logic frame on from a base above every number given before (monotonic). */
int rb_pad_sampling(u64 *sampling) {
    if (!rb_on) return 0;
    /* (display.ini's frame_rate 120/240, offline only: several passes of the main loop a logic frame, each reading the
     * pads, so each read is a new sample - as the console's HID gives the game's 120/240 FPS mods - and the number only
     * goes up whichever way it is counted next) */
    {   extern volatile LONG rt_refresh_mult;
        if (rt_refresh_mult > 1) { *sampling = (u64)InterlockedIncrement64(&rb_sampling); return 1; } }
    if (!S.in_fight) { *sampling = (u64)InterlockedIncrement64(&rb_sampling); return 1; }
    /* (offline, paused: on by one a frame, so the game sees each new press; never back after: the count stays) */
    if (net_mode != 2) rb_paused();
    *sampling = (u64)rb_sampling_base + ld32(LOGIC_FRAME) + (net_mode != 2 ? (u64)pz_extra : 0);
    if ((LONG64)*sampling > rb_sampling) InterlockedExchange64(&rb_sampling, (LONG64)*sampling);   /* (after the fight: on from here) */
    return 1;
}

/* ---- the fight hash: what the fight itself is, per frame -------------------------------
 * At each safe point of the replay check (and of every fight frame with SSBU_RB_HASH=1, one
 * line per fighter in build\rb_hash.txt), each fighter's state is read through the game's own
 * exported getters, as ssbu-recomp's fighter_host.c SSBU_FIGHT_HASH reads it: entry slot ->
 * app::fighter::get_id_from_entry_id -> app::sv_battle_object::module_accessor (the "boma"),
 * then status kind, situation, motion kind and frame, position, facing, speed and damage. Plus
 * the 9 script random generators (app::sv_math::rand: 9 x 20 bytes, [[[0x71052c35b0]]], 13.0.4
 * 0x71052c25b0 one page on as all of main's data). The calls run on the main thread at the
 * safe point, its registers kept around them (they use the guest stack below its pointer). */
typedef struct FRec { int entry, st, sit, lr; u64 mot; float mf, x, y, sx, sy, dmg; } FRec;
/* body: each fighter's body area (left, bottom, right, top: what pushes two fighters apart), for the desync report alone.
 * Not in the hash: two versions must still compare alike. */
typedef struct FFrame { u32 n; u32 rng_calls; u64 rng; u64 h; FRec f[8]; u32 body[8][4]; } FFrame;
#define LB(s) "_ZN3app8lua_bind" s "EPNS_26BattleObjectModuleAccessorE"
static u64 hfnv(u64 h, const void *p, size_t n) { const u8 *b = p; while (n--) { h ^= *b++; h *= 0x100000001b3ull; } return h; }
/* [a, a + n) committed and readable, region by region: a region ends where the protection changes, and in a fight
 * the state map keeps cold pages read-only next to hot read-write ones, so a span across a page boundary can be two
 * regions. (Asked as one, the generators at ...f80 - 180 bytes over two pages, one hot, one cold - read as not there
 * for a fight's first frames: that game hashed no generators, and the pair saw DESYNCs at logic frames 1-4, ar2.) */
static int readable(u64 a, u64 n) {
    if (!a) return 0;
    uintptr_t p = (uintptr_t)G2H(a), end = p + n;
    if (end < p) return 0;
    do {
        MEMORY_BASIC_INFORMATION mi;
        if (!VirtualQuery((void *)p, &mi, sizeof mi) || mi.State != MEM_COMMIT || (mi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return 0;
        p = (uintptr_t)mi.BaseAddress + mi.RegionSize;
    } while (p < end);
    return 1;
}
/* n bytes of the game's memory, for what is asked again and again: 0 where they cannot be read. readable() asks Windows how far the
 * area at an address reaches, which for the game's write-watched heap (2 GB in one) took 33-42 ms: asked twice a second by the
 * arena's note, in every menu and every offline fight, it held up a frame each time (0.6.6: 3.5 % of the frames late, 0.03 % without). */
static int peek(u64 a, void *out, size_t n) {
#ifdef _WIN32
    SIZE_T got = 0;
    return a && ReadProcessMemory(GetCurrentProcess(), P(void, a), out, n, &got) && got == n;
#else
#ifdef __linux__
    /* (its map is a text of thousands of lines, read whole at each question on a kernel before 6.11: 1 to 20 ms) */
    struct iovec to = {out, n}, from = {G2V(a), n};   /* (iov_base has no const) */
    if (!a) return 0;
    ssize_t got = process_vm_readv(getpid(), &to, 1, &from, 1, 0);
    if (got >= 0 || errno == EFAULT) return got == (ssize_t)n;   /* (else a system that does not allow it: the question) */
#endif
    if (!readable(a, n)) return 0;
    memcpy(out, P(void, a), n);
    return 1;
#endif
}
/* (M6: the chain is found once a fight, then only followed: each VirtualQuery costs PC 2 some 5 ms over this
 * build's write-watched areas, and a fight hash asked 8 of them, 40 ms a hash there against 4 here (twopc19).
 * The pointers read the same as when they were checked: the same memory, still there, since nothing in a fight
 * gives the generators up.) */
double rb_rng_slow_ms; long long rb_rng_slow_n;
double rb_ff_get_ms; long long rb_ff_get_n;   /* (fight_frame's calls into the game: the getters) */
static u64 rng_base(void) {
    static long long fight = -1;
    static u64 chain[3];
    u64 p = 0x71052c35b0ull;
    if (fight == S.fights && chain[2] && ld64(p) == chain[0] && ld64(chain[0]) == chain[1] && ld64(chain[1]) == chain[2]) return chain[2];
    LARGE_INTEGER q0, q1, fq; QueryPerformanceCounter(&q0);
    u64 out = 0;
    for (int i = 0; i < 3; i++) { if (!readable(p, 8)) goto done; p = ld64(p); chain[i] = p; }
    if (readable(p, 180)) out = p;
done:
    fight = out ? S.fights : -1;
    if (!out) chain[2] = 0;
    QueryPerformanceCounter(&q1); QueryPerformanceFrequency(&fq);
    rb_rng_slow_ms += (double)(q1.QuadPart - q0.QuadPart) * 1000.0 / (double)fq.QuadPart; rb_rng_slow_n++;
    return out;
}
static u64 gens_hash(u64 h) {   /* (the generators the fight's hash takes: all but number 1) */
    u64 rb = rng_base();
    for (int q = 0; q < 9 && rb; q++) if (q != 1) { u32 w[5]; for (int k = 0; k < 5; k++) w[k] = ld32(rb + 20ull * q + 4ull * k); h = hfnv(h, w, sizeof w); }
    return h;
}
static float getf(Cpu *c, const char *sym, u64 boma, int n, u64 arg) {
    rt_callsym(c, sym, n, boma, arg);
    u32 b = (u32)c->v[0].d[0]; float f; memcpy(&f, &b, 4); return f;
}
/* The body area the push between fighters is computed from (FighterAreaModule: 13.0.5 main+0x6b4e80 writes it). It follows
 * the pose, which no hashed value holds: two PCs were apart by two of the smallest float steps in one edge, and the
 * report could not show it (0.6.4-rc.4, a push one step weaker a frame later). Only reads; 0 where there is none. */
static void body_area(u64 boma, u32 out[4]) {
    u64 p = ld64(boma + 0xC0);
    if (p) p = ld64(p + 0x18);
    if (p) p = ld64(p + 0x18);
    if (p) p = ld64(p + 0x98);
    if (!p) return;
    out[0] = ld32(p + 0x40); out[1] = ld32(p + 0x44); out[2] = ld32(p + 0x50); out[3] = ld32(p + 0x54);
}
static u64 in_boma[8];   /* (the fighters as fight_frame last found them: in_note) */
static void fight_frame(Cpu *c, FFrame *o) {
    static Cpu keep;   /* (the main thread's only) */
    keep = *c;
    memset(o, 0, sizeof *o);
    double t0 = now_ms();
    for (int e = 0; e < 8; e++) {
        u32 id = (u32)rt_callsym(c, "_ZN3app7fighter20get_id_from_entry_idEi", 1, (u64)e);
        if (id == 0x50000000u) continue;
        u64 boma = rt_callsym(c, "_ZN3app16sv_battle_object15module_accessorEj", 1, (u64)id);
        if (!boma) continue;
        FRec *r = &o->f[o->n++];
        r->entry = e; in_boma[o->n - 1] = boma;
        r->st = (int)rt_callsym(c, LB("30StatusModule__status_kind_impl"), 1, boma);
        r->sit = (int)rt_callsym(c, LB("33StatusModule__situation_kind_impl"), 1, boma);
        r->mot = rt_callsym(c, LB("30MotionModule__motion_kind_impl"), 1, boma);
        r->mf = getf(c, LB("24MotionModule__frame_impl"), boma, 1, 0);
        r->x = getf(c, LB("25PostureModule__pos_x_impl"), boma, 1, 0);
        r->y = getf(c, LB("25PostureModule__pos_y_impl"), boma, 1, 0);
        float lr = getf(c, LB("22PostureModule__lr_impl"), boma, 1, 0); r->lr = lr < 0 ? -1 : 1;
        r->sx = getf(c, LB("35KineticModule__get_sum_speed_x_impl") "i", boma, 2, (u64)(u32)-1);
        r->sy = getf(c, LB("35KineticModule__get_sum_speed_y_impl") "i", boma, 2, (u64)(u32)-1);
        r->dmg = getf(c, LB("25DamageModule__damage_impl") "i", boma, 2, 0);
        body_area(boma, o->body[o->n - 1]);
        if (o->n == 8) break;
    }
    rb_ff_get_ms += now_ms() - t0; rb_ff_get_n++;
    *c = keep;
    u64 rb = rng_base();
    o->rng = 0xcbf29ce484222325ull;
    if (rb) { u32 w[45]; for (int i = 0; i < 45; i++) w[i] = ld32(rb + 4ull * i); for (int i = 0; i < 9; i++) o->rng_calls += w[i * 5 + 4]; o->rng = hfnv(o->rng, w, sizeof w); }
    o->h = hfnv(hfnv(0xcbf29ce484222325ull, o->f, sizeof(FRec) * o->n), &o->rng, 8);
}
static void frec_text(char *s, size_t n, const FRec *r) {
    snprintf(s, n, "P%d st %#x sit %d mot %#llx mf %.3f pos %.4f,%.4f lr %d speed %.4f,%.4f dmg %.2f%%",
             r->entry + 1, r->st, r->sit, (unsigned long long)r->mot, r->mf, r->x, r->y, r->lr, r->sx, r->sy, r->dmg);
}
/* The same record's floats bit for bit, for the desync report: the text above is rounded, and two PCs were apart by the
 * last digit of a position (0.6.4-rc.3, a throw's first frame), which only the hash showed. */
static void frec_bits(char *s, size_t n, const FRec *r) {
    u32 b[6]; memcpy(b, &r->mf, sizeof b);   /* (mf, x, y, sx, sy, dmg: one after the other) */
    snprintf(s, n, "P%d bits: mf %08x pos %08x,%08x speed %08x,%08x dmg %08x", r->entry + 1, b[0], b[1], b[2], b[3], b[4], b[5]);
}
static void body_bits(char *s, size_t n, const FFrame *f, u32 k) {
    snprintf(s, n, "P%d body: x %08x..%08x y %08x..%08x", f->f[k].entry + 1, f->body[k][0], f->body[k][2], f->body[k][1], f->body[k][3]);
}
_Static_assert(offsetof(FRec, dmg) == offsetof(FRec, mf) + 5 * sizeof(float), "frec_bits copies FRec's six floats at once");
static FFrame *ref_frames;      /* the reference run's frames 1..k */
static long long hash_first_bad;
static FILE *hash_out;
static void fight_hash(Cpu *c, long long verify_frame) {
    static int all = -1;
    if (all < 0) { const char *e = getenv("SSBU_RB_HASH"); all = e && *e == '1'; }
    if (!all && verify_frame <= 0) return;
    FFrame f;
    fight_frame(c, &f);
    if (all) {
        if (!hash_out) {
            hash_out = fopen("build/rb_hash.txt", "w");
            fprintf(stderr, "[rb] fight hash: every fight frame, one line per fighter, in build\\rb_hash.txt; script random generators at %#llx\n", rng_base());
        }
        if (hash_out) {
            char t[256];
            for (u32 i = 0; i < f.n; i++) { frec_text(t, sizeof t, &f.f[i]); fprintf(hash_out, "F %lld %s rng %u.%08llx H %016llx\n", S.frames, t, f.rng_calls, (unsigned long long)(f.rng & 0xffffffff), (unsigned long long)f.h); }
            if (!(S.frames & 63)) fflush(hash_out);
        }
    }
    if (verify_frame <= 0 || verify_frame > ver_k) return;
    if (ver_phase == 1) {
        if (!ref_frames) ref_frames = calloc((size_t)ver_k + 1, sizeof *ref_frames);
        if (ref_frames) ref_frames[verify_frame] = f;
        if (verify_frame == 1) fprintf(stderr, "[rb] fight hash: %u fighters, script random generators %s\n", f.n, rng_base() ? "found" : "NOT found");
        return;
    }
    if (!ref_frames || hash_first_bad) return;
    const FFrame *r = &ref_frames[verify_frame];
    if (r->h == f.h) return;
    hash_first_bad = verify_frame;
    fprintf(stderr, "[rb] fight hash: FIRST DIFFERENCE at frame %lld after the load (reference %016llx, replay %016llx; generators %u calls %s)\n",
            verify_frame, (unsigned long long)r->h, (unsigned long long)f.h, f.rng_calls, r->rng == f.rng ? "same" : "DIFFER");
    char a[256], b[256];
    for (u32 i = 0; i < f.n || i < r->n; i++) {
        frec_text(a, sizeof a, &r->f[i]); frec_text(b, sizeof b, &f.f[i]);
        if (memcmp(&r->f[i], &f.f[i], sizeof(FRec))) fprintf(stderr, "[rb]   reference: %s\n[rb]   replay:    %s\n", a, b);
    }
}

extern void *rb_main_kthread;
extern volatile u64 rb_main_wait_ns, rb_main_waits, rb_vsync_gpu_wait_qpc, rb_vsync_gpu_waits;
static void tree_report(void);
static double seg_sum[4];
static long long seg_n;
static void seg_report(void) {
    if (!seg_n) return;
    fprintf(stderr, "[rb] profile, re-run frames by part (%lld): safe point -> pad poll %.2f ms, poll -> frame end (logic) %.2f, "
            "frame end call %.2f, frame end -> safe point %.2f (means)\n", seg_n, seg_sum[0] / seg_n, seg_sum[1] / seg_n, seg_sum[2] / seg_n, seg_sum[3] / seg_n);
}
static void fp_waits_report(void) {
    LARGE_INTEGER f; QueryPerformanceFrequency(&f);
    long long frames = fp_n[0] + fp_n[1];
    if (!frames) return;
    fprintf(stderr, "[rb] profile, frames run again (%lld): the main thread asleep in kwait %.2f ms a frame (%.1f waits); "
            "the vsync thread waiting for the GPU %.2f ms a frame (%llu waits)\n", frames,
            rb_main_wait_ns / 1e6 / frames, (double)rb_main_waits / frames,
            rb_vsync_gpu_wait_qpc * 1000.0 / (double)f.QuadPart / frames, (unsigned long long)rb_vsync_gpu_waits);
}
static void fp_report(int k) {
    double n = (double)fp_n[k];
    fprintf(stderr, "[rb] profile, %s frames run again (%lld): game %.2f ms, census wait %.2f, save: hold + GPU drain %.2f, memory %.2f, "
            "the rest %.2f; the test's fight hash %.2f; other safe point work %.2f (means)\n", k ? "the last" : "lite", fp_n[k],
            fp_sum[k][0] / n, fp_sum[k][1] / n, fp_sum[k][2] / n, fp_sum[k][3] / n, fp_sum[k][4] / n, fp_sum[k][6] / n, fp_sum[k][5] / n);
}
/* SSBU_RB_RING_ROTATE=1: the loads go back 1, 2 .. <depth> frames in turn, with the catch-up
 * timed for each depth. */
static int ring_rotate = -1, cur_depth;
static double depth_catch[65], depth_load[65], depth_rerun[65];
static long long depth_n[65];
/* SSBU_RB_RERUN_SAVE=<n>: of the frames a catch-up runs again, every n-th is saved, and the last
 * (default 3; 1: all of them; 0: only the last). A later load back to an unsaved one takes the newest
 * state before it and runs the rest again: at most n - 1 frames more. States are found by their
 * logic frame (rb_save_tag / rb_ring_find), not by how many saves back. */
static int rerun_save = -1;
static LONG pending_fast, catch_total;
extern u32 rb_save_tag;
int rb_ring_find(u32 target, u32 *tag);
u32 rb_ring_tag(int age);
u32 rb_ring_threads(int age);
extern long long rb_fiber_refused, rb_fiber_retried_ok;   /* (hle_rb_state.c, M7) */
void rb_keep_hold_next(void);
void rb_release_held(void);
static void ring_test(Cpu *c, u64 frame) {
    if (fast_on < 0) { const char *e = getenv("SSBU_RB_FAST"); fast_on = !(e && *e == '0'); }
    if (ring_rotate < 0) { const char *e = getenv("SSBU_RB_RING_ROTATE"); ring_rotate = e && *e == '1'; }
    if (rb_fast > 0 && InterlockedDecrement(&rb_fast) == 0) {   /* caught up: the load and every frame since */
        rb_catchup = 0;
        double ms = now_ms() - ring_load_t0;
        caught_up++; catchup_ms += ms; if (ms > catchup_max) catchup_max = ms;
        if (cur_depth > 0 && cur_depth <= 64) { depth_catch[cur_depth] += ms; depth_n[cur_depth]++; }
    }
    /* this frame's state, against its first pass */
    if (!ring_first) ring_first = calloc(RING_FRAMES, sizeof *ring_first);
    u32 key = ld32(LOGIC_FRAME);
    int lf_new = logic_frame_new(key);
    FFrame f;
    /* (its getter calls cost some 5 ms a frame: in the middle of a catch-up only with
     * SSBU_RB_HASHALL=1; by default the last re-run frame and every normal one are checked) */
    static int hash_all = -1;
    if (hash_all < 0) { const char *e = getenv("SSBU_RB_HASHALL"); hash_all = e && *e == '1'; }
    int hash_now = (hash_all || rb_fast <= 0) && lf_new;
    double th = now_ms();
    if (hash_now) fight_frame(c, &f);
    fp_hash_last = now_ms() - th;
    if (hash_now && ring_first && key < RING_FRAMES) {
        FFrame *r = &ring_first[key];
        if (!r->h) *r = f;
        else if (r->h == f.h) ring_same++;
        else if (++ring_diff <= 5) {
            char a[256], b[256];
            fprintf(stderr, "[rb] ring: logic frame %u runs again DIFFERENT (first %016llx, now %016llx; generators %s)\n",
                    key, (unsigned long long)r->h, (unsigned long long)f.h, r->rng == f.rng ? "same" : "DIFFER");
            for (u32 i = 0; i < f.n || i < r->n; i++) {
                frec_text(a, sizeof a, &r->f[i]); frec_text(b, sizeof b, &f.f[i]);
                if (memcmp(&r->f[i], &f.f[i], sizeof(FRec))) fprintf(stderr, "[rb]   first: %s\n[rb]   again: %s\n", a, b);
            }
        }
    }
    if (ring_left <= 0) {   /* done: a line, then nothing more */
        static int said;
        if (!said) {
            said = 1;
            fprintf(stderr, "[rb] ring test done: %lld loads, %lld saves; frames run again: %lld the same, %lld DIFFERENT; "
                    "save %.2f ms mean (max %.1f), load %.2f ms mean (max %.1f)\n", ring_loads, ring_saves, ring_same, ring_diff,
                    ring_saves ? ring_save_ms / ring_saves : 0, ring_save_max, ring_loads ? ring_load_ms / ring_loads : 0, ring_load_max);
            if (caught_up)
                fprintf(stderr, "[rb] ring test: back %lld frames and caught up again, unseen: %.1f ms mean (max %.1f) over %lld loads, "
                        "%.1f ms a frame run again (with its save); left out of the re-run frames: %lld kicks (mask %d), %lld presentation calls (mask %d)\n",
                        ring_depth, catchup_ms / caught_up, catchup_max, caught_up,
                        (catchup_ms / caught_up - (ring_loads ? ring_load_ms / ring_loads : 0)) / ring_depth, kicks_skipped, skip_mask, lite_skipped, lite_mask);
            for (int k = 0; k < 2; k++)
                if (fp_n[k])
                    fp_report(k);
            fp_waits_report();
            tree_report();
            seg_report();
            { void rb_stamp_report(void); rb_stamp_report(); }
            for (int d = 1; d <= 64; d++)
                if (depth_n[d])
                    fprintf(stderr, "[rb] ring test: back %d and caught up: %.1f ms mean over %lld loads (the load %.1f ms; %.1f frames run again)\n",
                            d, depth_catch[d] / depth_n[d], depth_n[d], depth_load[d] / depth_n[d], depth_rerun[d] / depth_n[d]);
        }
        return;
    }
    if (rerun_save < 0) { const char *e = getenv("SSBU_RB_RERUN_SAVE"); rerun_save = e && *e ? atoi(e) : 3; }
    if (rb_fast > 0) {   /* a frame in the middle of a catch-up: saved if it is an n-th; no load */
        LONG done = catch_total - rb_fast;   /* (re-run frames finished, this one included) */
        if (rerun_save != 1 && (rerun_save == 0 || done % rerun_save)) { rb_save_ms[0] = rb_save_ms[1] = rb_save_ms[2] = 0; return; }
    }
    double t0 = now_ms();
    rb_save_tag = key;
    /* (a load will follow this save at once if it is time and no catch-up runs: keep the hold) */
    static int keep_hold_on = -1;
    if (keep_hold_on < 0) { const char *e = getenv("SSBU_RB_KEEPHOLD"); keep_hold_on = !(e && *e == '0'); }
    if (keep_hold_on && ring_since + 1 >= ring_every && rb_fast <= 0) rb_keep_hold_next();
    int r = rb_save(c, frame);
    if (r == 2) {   /* a load came back here: the state `ring_depth` frames back */
        logic_frame_loaded();
        double ms = now_ms() - ring_load_t0;
        ring_load_ms += ms; if (ms > ring_load_max) ring_load_max = ms;
        if (cur_depth > 0 && cur_depth <= 64) depth_load[cur_depth] += ms;
        if (cur_depth > 0 && cur_depth <= 64) depth_rerun[cur_depth] += pending_fast;
        catch_total = pending_fast;
        if (fast_on) rb_fast = pending_fast;   /* the frames back to where the game was: fast and unseen */
        return;
    }
    if (r == 1) {
        double ms = now_ms() - t0;
        ring_saves++; ring_save_ms += ms; if (ms > ring_save_max) ring_save_max = ms;
    }
    int depth = ring_rotate ? 1 + (int)(ring_loads % ring_depth) : (int)ring_depth;
    u32 found = 0;
    int age = key >= (u32)depth ? rb_ring_find(key - (u32)depth, &found) : -1;
    int loading = ++ring_since >= ring_every && age >= 0 && rb_fast <= 0;
    if (!loading) rb_release_held();
    if (loading) {
        ring_since = 0; ring_left--; ring_loads++;
        cur_depth = depth;
        if (!(ring_loads % 25))
            fprintf(stderr, "[rb] ring: %lld loads; frames run again so far: %lld the same, %lld DIFFERENT; save %.2f ms mean (max %.1f), load %.2f ms mean (max %.1f); "
                    "caught up %.1f ms mean (max %.1f)\n",
                    ring_loads, ring_same, ring_diff, ring_save_ms / ring_saves, ring_save_max, ring_loads > 1 ? ring_load_ms / (ring_loads - 1) : 0, ring_load_max,
                    caught_up ? catchup_ms / caught_up : 0, catchup_max);
        ring_load_t0 = now_ms();
        fp_loaded = 1;
        {   static int profiled; const char *e = getenv("SSBU_RB_PROFILE");
            if (!profiled && e && atof(e) > 0) { profiled = 1; profile_start_gated(atof(e)); } }
        pending_fast = (LONG)(key - found);
        rb_catchup = fast_on;
        rb_load_age(c, frame, age);   /* (returns only if refused) */
        rb_catchup = 0;
        rb_release_held();
        ring_loads--; ring_left++;
    }
}

/* ---- M5 step 2: loop mode -----------------------------------------------------------------
 * SSBU_RB_NET=loop[,<delay>,<lag min>,<lag max>,<loss %>,<frames>] (defaults 2,1,6,10,1800): one game,
 * both players driven by bots by logic frame (net_pad: the same pads every run), player 2's arriving
 * through rb_net.c as if from another PC: the pad for frame F is read there at F - <delay> and gets
 * here <lag> frames later (each frame's lag drawn from F, between min and max; <loss> % lost, so the
 * next message brings it, 1-3 frames on), on wall time from the fight's start. Until then player 2
 * plays a guess (its last pad, held); a wrong guess loads the newest state at or before the frame
 * before it and runs the frames since again, fast and unseen, with the pads known now. A frame past
 * the 7 a rollback reaches waits for the pads instead. <lag max> -1: every pad known at once (no
 * rollbacks: the reference run). For the first <frames> fight frames each frame's fight hash, as it
 * stands once its pads are final, goes to build\rb_loop_<lag max>.txt: two runs (one with lag, one
 * with -1) compared frame by frame say whether rolling back gave the same fight. Both players must
 * be humans at character select (port 2 too: any controller), not CPUs; hands off. */
#include "hle_rb_net.h"
/* (v0.9) a player gone from this fight: its game said its fight was over (LEFT), or nothing came from it for
 * NET_GONE_MS while this game waited. Its pads past net_gone_after are none, and nobody waits for them. */
#define NET_GONE_MS 8000.0
#define NET_SILENT_MS 30000.0   /* (v0.9.3: nothing at all from a player since the fight began here: its game never started it) */
static u32 net_gone_after[RBN_PLAYERS];
static const char *net_gone_why[RBN_PLAYERS];
static int net_gone_shown[RBN_PLAYERS];
static int net_gone_dump_late[RBN_PLAYERS];   /* (a LEFT's report not written yet: net_gone_show writes it) */
static const char NET_LEFT_WHY[] = "they left the fight or lost their connection";
static double net_pads_heard_ms[RBN_PLAYERS];
static int net_left_take(const u8 *buf, int len);
static void net_gone_check(u32 key, double waited_ms);
int net_rb_straight_now(void);              /* (net_relay.c) */
int net_server_ping(void);                  /* (net_relay.c) */
static int online_reported_path;           /* (net_path_since counts this match) */
static int net_mode = -1, net_delay = 2, net_lag_lo = 1, net_lag_hi = 6, net_loss = 10, net_frames = 1800;
/* (the ping overlay, net_ping.h: SSBU_NET_PING) each player's round trips as the overlay shows them, from the HELLOs and
 * the PADS acks below (this game's thread); how the input delay was chosen (NET_DELAY_*: the host's own, the others'
 * from its HELLO). Read by the render thread (rb_net_ping_view); nothing of the fight reads them. */
#include "net_ping.h"
static NetPingHist ping_hist[RBN_PLAYERS];
static volatile int net_delay_how;
static u32 net_key0;            /* the logic frame the fight started at */
static double net_t0;           /* and when (ms) */
static u8 *net_got;             /* by frame - net_key0: delivered */
static u32 net_low;             /* every frame below this delivered */
static u64 *net_final;          /* by frame - net_key0: the fight hash once final (0: none) */
static int first_load;   /* (0.6.4) the fight's first load: 0 none yet, 1 under way, 2 done - a line before and one after it, as a crash there was not to be seen in the log */
static long long net_rollbacks, net_rerun, net_waits, net_too_deep, net_depth[16], net_saves_made, net_saves_skipped, net_saves_same, net_saves_sparse, net_saves_threads, net_saves_pending;
static long long net_resyncs, net_desyncs_at_resync, net_impossible;
static u32 net_last_cmp, net_gap_max;   /* (#389: the newest frame compared, the most logic frames between two compared) */
static void net_cmp_seen(u32 f) { if (net_last_cmp && f > net_last_cmp && f - net_last_cmp > net_gap_max) net_gap_max = f - net_last_cmp; if (f > net_last_cmp) net_last_cmp = f; }
static u32 net_resync_last, net_resync_key, net_last_good, net_resync_seen; static int net_resync_pending;
static u32 net_alike_from, net_last_bad, net_resync_min;   /* (the first frame of the newest run hashed alike; the last found different; a resync's oldest usable state) */
static long long net_saves_anchor;   /* (SSBU_RB_RESYNC_ANCHOR: states made only for a resync) */
static long long net_saves_refused, net_resync_impossible;   /* (net_resync_key: the frame this game was at when the resync's rollback ran) */
/* (a resync that joined nothing: net_last_good when the last one was asked, how many asked since it last moved, the
 * fight's resyncs given up, the ones left out as too deep) */
static u32 net_resync_good_at; static int net_resync_same, net_resync_off, net_resync_deep = -1; static long long net_resync_too_deep;
/* (a resync that found no state to run from: every later one to the same target finds none either - the ring only keeps
 * newer states - until a frame hashes alike again; net_resync_hopeless holds that target + 1, 0: none. SSBU_RB_RESYNC_HOPELESS=0:
 * they are asked again, up to the 30 a fight, as before) */
static u32 net_resync_hopeless; static long long net_resync_hopeless_skipped;
static long long net_older;   /* (M7: rollbacks done from an older state, the newest refused) */
static double net_catch_ms, net_catch_max, net_wait_ms;
static long long net_saves_real;   /* (catch-up saves at the newest all-real frame, SSBU_RB_RERUN_REAL) */
static long long net_rerun_saved, net_rerun_left;   /* (a catch-up's frames but its last: saved, left out - SSBU_RB_RERUN_LAZY) */
static long long net_extra;   /* (rollbacks' frames before the wrong guess's, run again for want of a state there) */
static long long net_saves_after_catch;   /* (catch-ups' last frames left unsaved) */
static int catch_last; static u32 catch_from, catch_hash_from;
static int rerun_keep_back(void) {   /* (SSBU_RB_RERUN_KEEP_BACK: see the catch-up's saves in net_step) */
    static int n = -1;
    if (n < 0) { const char *e = getenv("SSBU_RB_RERUN_KEEP_BACK"); n = e && *e ? atoi(e) : 8; if (n < 1) n = 1; }
    return n;
}   /* (this frame ends a catch-up; the logic frame it loaded) */
/* A catch-up by part (r26: 14 ms on average, 31-36 at worst, against a 16.7 ms frame): the load, then each frame run
 * again, by depth; one over SSBU_RB_CATCH_SLOW ms (25) gets its own line, 40 a fight at most. */
static double catch_load_ms, catch_at[17], catch_d_ms[16], catch_d_load[16];
int rb_put_side(void);   /* (hle_rb_state.c: SSBU_RB_UNDO_ONCE=2, a test: the side of this load; -1: no turns) */
static double catch_s_ms[2][16], catch_s_load[2][16]; static long long catch_s_n[2][16];
static long long catch_d_n[16], catch_over, catch_lines;
static int catch_n, catch_depth;
/* (2026-11-16) THE SAVES' SPACING, chosen each second (SSBU_RB_NET_SAVE_EVERY=auto, experimental). Saves made only every K-th guessed
 * logic frame cost N/K saves a second (N: the guessed frames) and each rollback (R a second) runs about (K - 1) / 2 frames
 * more; with Cs a save's time and Cr a frame run again, the time a second is N Cs / K + R Cr (K - 1) / 2, least at
 * K = sqrt(2 N Cs / (R Cr)), kept within 2..4 (4: the most the ring was proven with; a deeper catch-up is a longer one), and 2 while a save costs
 * under NET_SP_CHEAP_MS (it then fits in the frame, a longer catch-up does not).
 * Measured (pairs 60 ms one way, 1 %, 10 ms jitter, two games and a busy GPU on one PC): a save 17 ms, a frame run again
 * 3.5, some 56 guessed frames and 5 rollbacks a second: K = 2 spent ~480 ms a second in saves and their re-runs, K = 4
 * some 260; on the owner's PC (a save 10 ms, a frame 3) K = 4 too. With rollbacks very frequent and saves cheap it stays 2,
 * as before. Two games may space their saves differently: a save changes nothing the game sees. */
static int net_save_every = 2;
#define NET_SP_CHEAP_MS 12.0             /* (a save under this: the spacing stays 2) */
static double net_sp_cr = 3.0;          /* (a frame run again, ms: the catch-ups' mean, kept from fight to fight) */
static long long net_sp_saves, net_sp_sparse, net_sp_rb;   /* (the counts at the last choice) */
static void net_save_spacing(double cs, long long saves_now, long long sparse_now, long long rollbacks_now, int new_fight) {
    if (new_fight) { net_sp_saves = saves_now; net_sp_sparse = sparse_now; net_sp_rb = rollbacks_now; return; }
    long long made = saves_now - net_sp_saves, sparse = sparse_now - net_sp_sparse, rb = rollbacks_now - net_sp_rb;
    net_sp_saves = saves_now; net_sp_sparse = sparse_now; net_sp_rb = rollbacks_now;
    if (made <= 0 || cs <= 0) return;
    /* (a save that fits in a frame with the frame's own work - under half a frame - costs no frame shown late, while a
     * catch-up a frame or two longer does: there the spacing stays 2. Pairs on a quiet PC, 60 ms one way: saves 6 ms, K = 4
     * left 4.6 % of the frames late against 0.8 % with 2; with the GPU busy, saves 12-17 ms, K = 4 left 8 % against 16 %) */
    if (cs < NET_SP_CHEAP_MS) { net_save_every = 2; return; }
    double n = (double)(made + sparse);   /* (the guessed frames: each one saved or covered by a state a frame or so before) */
    double r = rb > 0 ? (double)rb : 0.5;
    double k = sqrt(2 * n * cs / (r * net_sp_cr));
    int kk = (int)(k + 0.5);
    net_save_every = kk < 2 ? 2 : kk > 4 ? 4 : kk;
}
/* (the rollback bench, SSBU_RB_STDBENCH: its block is above net_step) */
static int bn_on_ = -1;              /* (on: 1) */
static long long bn_walk_from = -1;  /* (the fight frame from which player 1 walks off the stage) */
static void bn_catch(void);
void input_seq_mark(const char *what);   /* (hle_hid.c) */
/* (0.6.0) Auto input delay v5, the same rule as SSBU Arena's (hle_rb_autodelay.h, AUTO_DELAY_V5_1412.md): the v4 rule on the
 * newest round trips (RTT_eff = p90 + half of p90 - p50; round((RTT_eff / 2 + 3 ms) / 16.667 ms + 2)), plus 1 frame when this PC's
 * rollbacks recently took 40 ms or more at the 99th percentile, plus 2 from 60 ms; at least 2, at most 7 - but never under the
 * 0.5.x rule (rbn_online_delay_for_rtt), which gives 8-9 only from about 259 ms. Why: SSBU Arena's weekend telemetry (2,777
 * rollback matches, 11-14/12): one frame under v4 rolls back more in every round-trip band, and a slow PC on a steady ping falls
 * behind and spirals; its previous match's rollback cost predicts it. Here the cost is the catch-ups' time (perf_rb_catch: from the
 * load to the end of the frames run again) of a fight with at least RBAD_V5_COST_MIN_TICKS catch-ups; the newest such fight's
 * 99th percentile is kept in SSBU_RB_AUTO_COST_FILE (default build/rb_autodelay_cost.txt, "v5cost <ms> <age>") and forgotten after
 * RBAD_V5_COST_KEEP fights without one. A joiner sends its frames (0..2) in its hellos (RbnHello.cost); the host adds the largest.
 * (0.6.4) What comes out of all that is one frame less, at least 2 (hle_rb_net.c rbn_auto_v5_delay says why): SSBU_RB_AUTO_DELAY_LESS1=0: not.
 * SSBU_RB_AUTO_DELAY_V5=0: the 0.5.x rule exactly (the cost is still measured); SSBU_RB_AUTO_COST_MS=<ms>: that cost (tests). */
static int auto_v5_on(void) {
    static int on = -1; if (on < 0) { const char *e = getenv("SSBU_RB_AUTO_DELAY_V5"); on = !(e && e[0] == '0'); }
    return on;
}
static double auto_v5_cost_ms = -1; static int auto_v5_age, auto_v5_loaded;
static const char *auto_cost_path(void) { const char *p = getenv("SSBU_RB_AUTO_COST_FILE"); return p && *p ? p : "build/rb_autodelay_cost.txt"; }
static double auto_v5_cost(void) {                      /* this PC's remembered rollback cost (ms, -1: none) */
    const char *e = getenv("SSBU_RB_AUTO_COST_MS");
    if (e && *e) return atof(e);
    if (!auto_v5_loaded) {
        auto_v5_loaded = 1;
        FILE *f = fopen(auto_cost_path(), "rb");
        if (f) { double c = -1; int a = 0; if (fscanf(f, "v5cost %lf %d", &c, &a) == 2 && c >= 0 && c < 100000 && a >= 0) { auto_v5_cost_ms = c; auto_v5_age = a; } fclose(f); }
    }
    return auto_v5_cost_ms;
}
static int auto_v5_bump(void) { return rbad_v5_cost_frames(auto_v5_cost()); }   /* (0..2 frames) */
#define AUTO_CATCH_STEP 0.25                            /* ms a bucket */
#define AUTO_CATCH_BUCKETS 1600                         /* to 400 ms; the last takes what is longer */
static unsigned auto_catch_h[AUTO_CATCH_BUCKETS]; static long long auto_catch_n;
static void auto_cost_catch(double ms) {                /* (catch_done) a catch-up of an online rollback fight */
    if (net_mode != 2) return;
    int b = (int)(ms / AUTO_CATCH_STEP);
    auto_catch_h[b < 0 ? 0 : b >= AUTO_CATCH_BUCKETS ? AUTO_CATCH_BUCKETS - 1 : b]++; auto_catch_n++;
}
static void auto_cost_fight_end(void) {                 /* (a fight is over) its catch-ups' p99 -> the remembered cost, saved */
    if (net_mode != 2) { memset(auto_catch_h, 0, sizeof auto_catch_h); auto_catch_n = 0; return; }
    double p99 = -1;
    if (auto_catch_n > 0) {
        long long want = (long long)((double)auto_catch_n * 0.99), sum = 0;   /* (as debug_perf_session.c's pct) */
        for (int i = 0; i < AUTO_CATCH_BUCKETS; i++) { sum += auto_catch_h[i]; if (sum > want) { p99 = (i + 0.5) * AUTO_CATCH_STEP; break; } }
    }
    auto_v5_cost();
    double before = auto_v5_cost_ms; long long n = auto_catch_n;
    rbad_v5_cost_update(&auto_v5_cost_ms, &auto_v5_age, p99, n);
    FILE *f = fopen(auto_cost_path(), "wb");
    if (f) { if (auto_v5_cost_ms >= 0) fprintf(f, "v5cost %.2f %d\n", auto_v5_cost_ms, auto_v5_age); fclose(f); }
    fprintf(stderr, "[rb] input delay Auto v5: this PC's rollback cost: this fight p99 %.1f ms over %lld catch-ups; remembered %.1f -> %.1f ms (age %d) -> +%d frame(s) on the next Auto pick%s\n",
            p99, n, before, auto_v5_cost_ms, auto_v5_age, rbad_v5_cost_frames(auto_v5_cost_ms), auto_v5_on() ? "" : " (v5 off: SSBU_RB_AUTO_DELAY_V5=0)");
    memset(auto_catch_h, 0, sizeof auto_catch_h); auto_catch_n = 0;
}
static void catch_done(u32 key, double ms) {
    static double slow = -1;
    if (slow < 0) { const char *e = getenv("SSBU_RB_CATCH_SLOW"); slow = e && *e ? atof(e) : 25; }
    bn_catch();
    int d = catch_depth < 15 ? catch_depth : 15;
    catch_d_n[d]++; catch_d_ms[d] += ms; catch_d_load[d] += catch_load_ms;
    if (rb_put_side() >= 0) { int s = rb_put_side(); catch_s_n[s][d]++; catch_s_ms[s][d] += ms; catch_s_load[s][d] += catch_load_ms; }
    { void perf_rb_catch(int depth, double ms); perf_rb_catch(catch_depth, ms); }   /* (debug_perf_session.c: the session's summary) */
    auto_cost_catch(ms);   /* (0.6.0 Auto delay v5) */
    if (catch_depth > 0 && ms > catch_load_ms) net_sp_cr += ((ms - catch_load_ms) / catch_depth - net_sp_cr) * 0.05;   /* (the saves' spacing) */
    if (ms > 1000.0 / 60) catch_over++;
    if (ms < slow || catch_lines >= 40) return;
    catch_lines++;
    char t[256] = ""; size_t k = 0;
    for (int i = 1; i <= catch_n && k < sizeof t - 12; i++) k += snprintf(t + k, sizeof t - k, " %.1f", catch_at[i] - catch_at[i - 1]);
    fprintf(stderr, "[rb] slow catch-up at logic %u: %.1f ms, depth %d: load %.1f, frames run again%s\n", key, ms, catch_depth, catch_load_ms, t);
}
static int net_done;
static long long net_reads[8];   /* (pad reads by slot since the last line, the diagnostic once a second) */
static u32 net_last_key[8];
static RbnPad net_last_pad[RBN_PLAYERS];
/* ---- M5 step 3: net mode, two games ---------------------------------------------------------
 * SSBU_RB_NET=net,<local player 0|1>,<my port>,<peer port>[,<delay>[,<frames>[,<peer host>]]]: two games
 * (on one PC: two instances, ports swapped), each driving its own player with its bot (net_pad) and
 * getting the other's pads from the other game: rb_net PADS messages over UDP (hle_rb_link.c), every
 * normal frame, with every pad the peer hasn't acknowledged. Each frame's fight hash, once its pads
 * are final, goes into the messages, and the peer's are compared with this game's own: a desync is
 * found, not assumed away. A frame too far past the peer's pads waits for them (up to 10 min: the other
 * game may still be loading, or its fight not started yet). Both games need the same seed (SSBU_RB_SEED), the same characters in
 * the same ports, the same stage; the starting sides are still random (step 3b): a start on different
 * sides shows up as a desync at once. */
static int net_local, net_port, net_peer_port;
static u64 hs_seed;    /* (the match seed of the handshake, below savestates) */
/* SSBU_RB_NET_CHECK_EVERY=<n>: the fight hash (some 5 ms of getter calls) only on logic frames
 * that are multiples of n (default 10), in both games alike; the others go unhashed and uncompared. The hash every
 * frame made the test's window play in slow motion ("responsive once the logger stopped"). */
static int net_every = -1;
/* SSBU_RB_NET_LIVE=1 (M5 step 4): this game's player is played by its own controllers (the pad of its
 * slot as hle_hid.c reads it: pad, keyboard), not by the bot: the newest live read is this game's pad for
 * the frame `delay` on, sent to the peer like the bot's. The other player's slot ignores the controllers
 * here (they may reach both windows): only the peer's pads count. */
static int net_live = -1;
static RbnPad net_live_pad;
static char net_host[64] = "127.0.0.1";
/* M7, 3+ players: what is kept of each other player (by player index; this game's own unused). Through the host:
 * player 1's game is the host, every other game talks to it only, and it passes each player's PADS and CHOICE on to
 * the rest (net_receive, net_choice_take). */
static int net_n = 2;                       /* players (the host's SSBU_RB_NET_PLAYERS; the others take it from its hello) */
static u32 net_acked_by[RBN_PLAYERS];      /* the newest frame of our pads each player has all of */
static u32 net_heard[RBN_PLAYERS];         /* the newest frame each player said it was running */
static u32 net_checked;                    /* (frames compared up to here) */
static u32 *net_peer_check[RBN_PLAYERS];   /* by frame - net_key0: each player's hash (low 32 bits); 0: none */
static long long net_checks, net_desyncs, net_msgs_in, net_msgs_out, net_sync_waits;
static int net_ts_frames = -1;      /* (SSBU_RB_TS=frames: the time sync leaves whole refreshes out, as before 2026-11-16) */
static long long net_ts_n; static double net_ts_ms;   /* (frames the time sync slowed, and by how much in all) */
int display_tick_stretch(double ms);   /* (gpu_display.c) */
void display_tick_stretch_reset(void);
void display_tick_sooner(double ms);
static long long net_first_desync = -1;
static long long net_link_base[3];   /* (the link's counts at the fight's start: the report is per fight) */
/* M6, the false desyncs at KO launches (twopc18 frame 2100, twopc19 frame 4430): PC 1 held two different hashes for
 * one frame (one sent, one its own later), neither the other PC's, while both fights went on alike. So a frame run
 * again can come out different from its first pass even with every pad the same: which part, is to see. Each
 * hashed frame is kept (its fighters and the generators' words) with whether its pads were all real then
 * (final); when a final frame is hashed again after a rollback and differs, both passes go to the log, field by
 * field. A DESYNC report shows the frame's fields too, to set beside the other PC's log. */
typedef struct CheckRec { u32 key; int final; u64 h; FFrame f; u32 w[45]; } CheckRec;
static CheckRec check_recs[64];
static long long net_again, net_again_bad;
static void check_words(u32 *w) { u64 rb = rng_base(); for (int k = 0; k < 45; k++) w[k] = rb ? ld32(rb + 4ull * k) : 0; }
static void check_show(const char *what, const CheckRec *r) {
    char t[256];
    for (u32 k = 0; k < r->f.n; k++) { frec_text(t, sizeof t, &r->f.f[k]); fprintf(stderr, "[rb]   %s: %s\n", what, t); frec_bits(t, sizeof t, &r->f.f[k]); fprintf(stderr, "[rb]   %s: %s\n", what, t);
        body_bits(t, sizeof t, &r->f, k); fprintf(stderr, "[rb]   %s: %s\n", what, t); }
    for (int l = 0; l < 9; l += 3) {   /* (three lines: as one, of ~400 characters, testers' reports had only its first 255) */
        char g[256]; size_t n = 0;
        for (int q = l; q < l + 3; q++)
            n += snprintf(g + n, sizeof g - n, " %d:%08x %08x %08x %08x #%u%s", q, r->w[q * 5], r->w[q * 5 + 1], r->w[q * 5 + 2], r->w[q * 5 + 3], r->w[q * 5 + 4],
                          q == 1 ? "(not hashed)" : "");
        fprintf(stderr, "[rb]   %s: generators%s\n", what, g);
    }
}
void fp_look(void *kthread, const char *where, u32 n);   /* (kernel.c) */
extern volatile u32 fp_test_mode;
/* What both games said of each frame, for a desync's report. The first reports (0.6.4-rc.3 and rc.4) had this game's side alone: whether
 * the games met again after a resync, and whether a frame run again gave this game the same hash, had to be worked out. The last AP_KEEP
 * frames, by frame: this game's newest hash, the one before it if that pass had its real pads too, and each other player's. From the
 * first DESYNC on, the frames after it and after each resync go to the log, AP_AFTER of them. Two small stores a frame. */
#define AP_KEEP 512
#define AP_AFTER 60
typedef struct ApartRec { u32 key, ours, was, theirs[RBN_PLAYERS]; u8 final, again, old; } ApartRec;   /* (old: ap_old) */
static ApartRec ap_recs[AP_KEEP];
static struct { u32 from, to, wait; const char *what; } ap_win[6]; static int ap_nwin;   /* (frames still to be shown; at most 6 windows a fight) */
static int ap_shown;
static struct { int on; u32 from, at, state, first, conf, last; long long n, alike, again, same; } ap_rs;   /* (the newest resync that ran; conf: the pads were all real up to here then) */
static u32 ap_same_said;   /* (net_resync: the resync its "no more" line was for) */
static void ap_reset(void) { memset(ap_recs, 0, sizeof ap_recs); memset(&ap_rs, 0, sizeof ap_rs); ap_nwin = ap_shown = 0; ap_same_said = 0; }
static ApartRec *ap_at(u32 key, int make) {
    ApartRec *r = &ap_recs[key % AP_KEEP];
    if (r->key == key) return r;
    if (!make || r->key > key) return NULL;
    memset(r, 0, sizeof *r); r->key = key;
    return r;
}
/* A rollback at frame `key` takes back the hashes from `from` on, and not every frame run again is hashed again: what stands there is old.
 * 1: a wrong guess's, not to be compared with anything; 2: a resync's own, what stood there before it - what its count is against.
 * (a wrong guess can show in the very step that asks for a resync, before or after it: its frames, rbn_take_wrong, are 1 all the same) */
static void ap_old(u32 from, u32 key) {
    u32 wrong = rbn_take_wrong();
    int resync = net_resync_pending || (ap_rs.on && ap_rs.at == key);
    for (u32 f = from; f <= key; f++) { ApartRec *r = ap_at(f, 0); if (r && r->old != 1) r->old = resync && !(wrong && f >= wrong) ? 2 : 1; }
}
static void ap_ours(u32 key, u32 h) {
    ApartRec *r = ap_at(key, 1);
    if (!r) return;
    /* (a resync's count: each of its frames once, against what stood there before. One hashed on a guess counts too, if its pads were in
     * when the resync ran: a wrong guess never corrected is what a resync is for. The newest frames, still guessed then, do not) */
    if (ap_rs.on && r->ours && r->old != 1 && key >= ap_rs.from && key <= ap_rs.conf && key > ap_rs.last) { ap_rs.last = key; ap_rs.again++; ap_rs.same += h == r->ours; }
    if (r->final) { r->was = r->ours; r->again = 1; }
    r->ours = h; r->old = 0; r->final = rbn_confirmed() >= key;
}
static void ap_theirs(int p, u32 key, u32 h) { ApartRec *r = ap_at(key, 1); if (r) r->theirs[p] = h; }
static void ap_compared(u32 f, int alike) {
    if (!ap_rs.on || f < ap_rs.from) return;
    ap_rs.n++; ap_rs.alike += alike;
    if (alike && !ap_rs.first) ap_rs.first = f;
}
static void ap_window(u32 from, u32 to, const char *what) {
    if (ap_shown >= (int)(sizeof ap_win / sizeof *ap_win)) return;
    ap_shown++; ap_win[ap_nwin].from = from; ap_win[ap_nwin].to = to; ap_win[ap_nwin].wait = to + 30; ap_win[ap_nwin++].what = what;   /* (+ 30: the other game's hashes come later) */
}
static void ap_frames(u32 from, u32 to, const char *what) {
    fprintf(stderr, "[rb]   both games' hashes, logic frames %u..%u (%s). ours = alike, ours/theirs apart, ? not heard, - run again and not hashed since; r: ran again here with its real pads and came out the same, R: different; g: hashed on a guess alone\n", from, to, what);
    char t[256]; size_t k = 0; int n = 0; t[0] = 0;
    for (u32 f = from; f <= to; f++) {
        const ApartRec *r = ap_at(f, 0);
        if (r && r->ours) for (int p = 0; p < net_n; p++) {
            if (p == net_local) continue;
            if (r->old) { k += (size_t)snprintf(t + k, sizeof t - k, " %u:-", f); if (++n % 6 == 0) { fprintf(stderr, "[rb]    %s\n", t); k = 0; t[0] = 0; } continue; }
            k += (size_t)snprintf(t + k, sizeof t - k, " %u:%08x", f, r->ours);
            if (!r->theirs[p]) k += (size_t)snprintf(t + k, sizeof t - k, "?");
            else if (r->theirs[p] == r->ours) k += (size_t)snprintf(t + k, sizeof t - k, "=");
            else k += (size_t)snprintf(t + k, sizeof t - k, "/%08x", r->theirs[p]);
            if (!r->final) k += (size_t)snprintf(t + k, sizeof t - k, "g");
            if (r->again) k += (size_t)snprintf(t + k, sizeof t - k, "%s", r->was == r->ours ? "r" : "R");
            if (++n % 6 == 0) { fprintf(stderr, "[rb]    %s\n", t); k = 0; t[0] = 0; }
        }
    }
    if (k) fprintf(stderr, "[rb]    %s\n", t);
    if (!n) fprintf(stderr, "[rb]     none of them hashed here\n");
}
static void ap_resync_say(void) {   /* (what the newest resync that ran did: when the next one runs, and at the fight's end) */
    if (!ap_rs.on) return;
    fprintf(stderr, "[rb] net mode: AFTER THE RESYNC to logic frame %u (from the state of %u, at frame %u): %lld of its frames hashed again here, %lld came out as before; "
            "%lld frames compared since, %lld alike", ap_rs.from, ap_rs.state, ap_rs.at, ap_rs.again, ap_rs.same, ap_rs.n, ap_rs.alike);
    if (ap_rs.first) fprintf(stderr, " (the first %u)", ap_rs.first);
    fprintf(stderr, "\n");
    ap_rs.on = 0;
}
static void in_resync_ran(void);   /* (the split log: below) */
static void ap_resync_ran(u32 from, u32 state, u32 at) {
    in_resync_ran();
    ap_resync_say();
    memset(&ap_rs, 0, sizeof ap_rs); ap_rs.on = 1; ap_rs.from = from; ap_rs.state = state; ap_rs.at = at;
    ap_rs.conf = rbn_confirmed() < at ? rbn_confirmed() : at;
    ap_window(at > from + 90 ? at - 90 : from, at + AP_AFTER, "a resync and after");   /* (a resync's first try can go back hundreds of frames) */
}
static void ap_step(u32 key, int over) {   /* (a normal frame; over: the fight's end, what there is) */
    for (int i = 0; i < ap_nwin; ) {
        if (!over && key < ap_win[i].wait) { i++; continue; }
        ap_frames(ap_win[i].from, ap_win[i].to < key ? ap_win[i].to : key, ap_win[i].what);
        memmove(&ap_win[i], &ap_win[i + 1], sizeof *ap_win * (size_t)(--ap_nwin - i));
    }
    if (over) ap_resync_say();
}
/* Which compiler made the game's code in this folder (tools/occ_build.py: our own but for the hot functions; clang all of it before 0.6.4):
 * the link's list names our objects ..._occ. Read once, before a fight. */
#ifdef _WIN32
#define MADE_IN "build/"
#define MADE_LIST MADE_IN "ssbu_game.dll.rsp"
#elif defined(__APPLE__)
#define MADE_IN "build-mac/"
#define MADE_LIST MADE_IN "ssbu_game.filelist"
#else
#define MADE_IN "build-linux/"
#define MADE_LIST MADE_IN "ssbu_game.so.rsp"
#endif
static const char *game_code_made(void) {
    static char t[260];
    if (t[0]) return t;
    char clang[80] = "", isa[24] = "";   /* (each player's PC compiles the game with its own clang, and for its own processor) */
    FILE *v = fopen(MADE_IN "clang.txt", "rb");
    if (v) { if (fgets(clang, sizeof clang, v)) clang[strcspn(clang, "\r\n")] = 0; fclose(v); }
#if defined(__aarch64__) || defined(_M_ARM64)
    snprintf(isa, sizeof isa, "arm64");   /* (one instruction set: no isa.txt) */
#else
    v = fopen(MADE_IN "isa.txt", "rb");
    if (v) { if (fgets(isa, sizeof isa, v)) isa[strcspn(isa, "\r\n")] = 0; fclose(v); }
#endif
    FILE *f = fopen(MADE_LIST, "rb");
    if (!f) return snprintf(t, sizeof t, "compiler not known (no link list); %s; for %s", clang[0] ? clang : "clang's version not kept", isa[0] ? isa : "?"), t;
    char l[1024]; int own = 0, all = 0;
    while (fgets(l, sizeof l, f)) { char *o = strstr(l, ".o"); if (o) { all++; own += o >= l + 4 && !strncmp(o - 4, "_occ", 4); } }
    fclose(f);
    snprintf(t, sizeof t, "%s (%d of %d object files ours); %s; for %s", own ? "our own compiler and clang" : "clang alone", own, all,
             clang[0] ? clang : "clang's version not kept", isa[0] ? isa : "?");
    return t;
}
static const char *cpu_brand(void) {
    static char brand[49];
    if (!brand[0]) {
#ifdef __APPLE__
        size_t len = sizeof brand;
        if (sysctlbyname("machdep.cpu.brand_string", brand, &len, NULL, 0)) brand[0] = 0;
        brand[sizeof brand - 1] = 0;
#elif !defined(__aarch64__) && !defined(_M_ARM64)
        int r[4];
        __cpuid(r, (int)0x80000000);
        if ((unsigned)r[0] >= 0x80000004u) for (int k = 0; k < 3; k++) { __cpuid(r, (int)(0x80000002 + k)); memcpy(brand + 16 * k, r, 16); }
#endif
        if (!brand[0]) snprintf(brand, sizeof brand, "not known");
    }
    return brand;
}
int fp_odd_text(char *out, size_t cap);   /* (kernel.c) */
/* the frame `key` was just hashed (h): kept, or, if it was final before and differs now, both passes logged */
static void check_again(u32 key, const FFrame *f, u64 h) {
    CheckRec *r = &check_recs[(key / (u32)(net_every > 0 ? net_every : 10)) % 64];
    if (r->key == key && r->final) {
        net_again++;
        if (r->h != h && ++net_again_bad <= 8) {
            CheckRec now = {key, 1, h, *f, {0}};
            check_words(now.w);
            fprintf(stderr, "[rb] net check: logic frame %u, its pads all real, ran again after a rollback and came out DIFFERENT (%08x, first %08x):\n",
                    key, (u32)h, (u32)r->h);
            check_show("first pass", r);
            check_show("run again ", &now);
        }
        return;   /* (the first final pass is what the other PC got) */
    }
    r->key = key; r->h = h; r->f = *f;
    r->final = rbn_confirmed() + 1 >= key;   /* (the old rule, on purpose: a frame final by it that changes shows what follows its own pads) */
    check_words(r->w);
}
static void check_desync_show(u32 key) {
    CheckRec *r = &check_recs[(key / (u32)(net_every > 0 ? net_every : 10)) % 64];
    if (r->key == key) { fprintf(stderr, "[rb]   (this game's frame %u, %s when hashed:)\n", key, r->final ? "its pads all real" : "on a guess"); check_show("ours", r); }
}
/* M6, time sync: a hold for the frame advantage leaves one refresh out (ipc_vi.c), so it costs the game a frame
 * for sure; SSBU_RB_NET_HOLD=sleep: Sleep(16) at the safe point, as before (twopc15: it did not hold). The
 * round trip comes from the acks: when the peer first says it has our pad for frame f, against when that pad
 * first went out (on top of the real trip: up to a frame of the peer's sending and of ours polling, so the
 * second's least is the one to read). Once a second the log says where both games are (net sync lines). */
extern volatile LONG rb_vsync_skip;
extern volatile LONG64 rb_vsync_skipped;
static int net_hold_sleep = -1;
static double net_sent_ms[RBN_RING]; static u32 net_sent_at[RBN_RING];
static double net_rtt_min_s = 1e9, net_rtt_sum; static long long net_rtt_n;
static int32_t net_adv_ours, net_adv_peer;
/* Pace: which PC could not keep full speed (hle_rb_net.h, rbn_pace). Each normal frame is timed from the end of the
 * last one's net work (pads, waits, holds) to the end of this net_step's save: the game's own time, its saves included. A
 * frame after a catch-up, a wait for pads or a hold is not timed. Every 600 frames a "net pace" line; at the fight's
 * end a verdict. Each game's behind bit goes out in its PADS. SSBU_RB_TEST_FRAME_COST_US=<us>: this game spins that
 * long at every fight frame in net mode, a test of a PC too slow for the game (both sides' logs must name this one). */
static RbnPace pace;
static double pace_end_ms;   /* (0: no frame timed yet this fight) */
static int pace_excused, pace_behind, pace_pending;   /* (pace_pending: this fight's verdict not yet printed) */
typedef struct PaceCount {
    double t; u32 key; long long frames, timed, late, behind, still; double game_ms;
    long long rollbacks, rerun, waits, holds; double catch_ms, wait_ms;
    u32 heard[RBN_PLAYERS]; long long msgs[RBN_PLAYERS], msgs_behind[RBN_PLAYERS];
} PaceCount;
static PaceCount pace_now, pace_win;   /* (the fight's counts so far; as they were at the window's start) */
static int pace_peer_behind[RBN_PLAYERS];
static void pace_spin(void) {
    static double us = -1;
    if (us < 0) {
        const char *e = getenv("SSBU_RB_TEST_FRAME_COST_US");
        us = e && *e ? atof(e) : 0; if (us < 0) us = 0;
        if (us > 0) fprintf(stderr, "[rb] test: %.0f us spun at every fight frame (SSBU_RB_TEST_FRAME_COST_US)\n", us);
    }
    if (us <= 0) return;
    double t = now_ms();
    while (now_ms() - t < us / 1000) {}
}
static void pace_fill(PaceCount *c) {   /* (the counts kept elsewhere, as they are now) */
    c->t = now_ms(); c->rollbacks = net_rollbacks; c->rerun = net_rerun; c->waits = net_waits; c->holds = net_sync_waits;
    c->catch_ms = net_catch_ms; c->wait_ms = net_wait_ms;
    for (int p = 0; p < RBN_PLAYERS; p++) c->heard[p] = net_heard[p];
}
static void pace_reset(u32 key) {
    rbn_pace_reset(&pace); pace_end_ms = 0; pace_excused = 1; pace_behind = 0; pace_pending = 1;
    memset(&pace_now, 0, sizeof pace_now); memset(pace_peer_behind, 0, sizeof pace_peer_behind);
    pace_fill(&pace_now); pace_now.key = key; pace_win = pace_now;
}
/* (a normal frame: end_ms is when net_step has finished the game's frame and its save) */
static void pace_frame(u32 key, int lf_new, double end_ms) {
    pace_now.frames++;
    if (!lf_new) pace_now.still++;
    if (key > pace_now.key) pace_now.key = key;
    if (pace_end_ms > 0 && !pace_excused) {
        double g = end_ms - pace_end_ms;
        pace_now.timed++; pace_now.game_ms += g;
        pace_now.late += rbn_pace_frame(&pace, g);
    }
    pace_excused = 0;
    pace_behind = rbn_pace_behind(&pace);
    if (pace_behind) pace_now.behind++;
}
static const char *pace_verdict_text(int v) {
    switch (v) {
    case RBN_VERDICT_OURS: return "this PC could not keep full speed";
    case RBN_VERDICT_PEER: return "the other player's PC could not keep full speed";
    case RBN_VERDICT_BOTH: return "neither PC could keep full speed";
    case RBN_VERDICT_CATCH: return "no PC fell behind its own schedule, yet the fight ran slow, and this PC spent a large share of its time running frames again after rollbacks (that time is not counted as behind)";
    case RBN_VERDICT_LINK: return "both PCs kept their own pace, yet the fight ran slow (the time went waiting on pads or holding: the connection, or pacing outside the PCs)";
    default: return "both PCs kept full speed";
    }
}
static double pace_peer_share(const PaceCount *a, const PaceCount *b, int *who) {   /* (the peer most often behind, between two counts; -1: no message came from any peer) */
    double worst = -1; *who = -1;
    for (int p = 0; p < net_n; p++) {
        if (p == net_local) continue;
        long long m = a->msgs[p] - b->msgs[p];
        if (m <= 0) continue;
        double s = (double)(a->msgs_behind[p] - b->msgs_behind[p]) / m;
        if (s > worst) { worst = s; *who = p; }
    }
    return worst;
}
static void pace_line(u32 key) {
    PaceCount *a = &pace_now, *b = &pace_win;
    pace_fill(a);
    double sec = (a->t - b->t) / 1000;
    if (sec <= 0) return;
    long long timed = a->timed - b->timed, fr = a->frames - b->frames;
    char peers[512] = ""; size_t k = 0;
    for (int p = 0; p < net_n && k < sizeof peers - 100; p++) if (p != net_local)
        k += snprintf(peers + k, sizeof peers - k, "; player %d: %.1f logic frames/s heard, behind in %lld of %lld messages%s", p + 1,
                      (double)(int32_t)(a->heard[p] - b->heard[p]) / sec, a->msgs_behind[p] - b->msgs_behind[p], a->msgs[p] - b->msgs[p],
                      pace_peer_behind[p] ? " (behind now)" : "");
    fprintf(stderr, "[rb] net pace, fight frame %lld (logic %u), the last %.1f s: %.1f frames/s, %.1f logic frames/s (%lld frames the logic frame stood still); "
            "this PC: %lld of %lld frames timed late (%.0f%%), %.1f ms of its own a frame, behind at %lld of %lld frames%s; "
            "%lld rollbacks (%lld frames run again, %.1f ms), %lld waits for pads (%.1f ms), %lld holds; frame advantage ours %d, the peer's %d%s; hashes compared %lld, at most %u logic frames apart\n",
            S.frames, key, sec, fr / sec, (double)(a->key - b->key) / sec, a->still - b->still,
            a->late - b->late, timed, timed ? 100.0 * (a->late - b->late) / timed : 0.0, timed ? (a->game_ms - b->game_ms) / timed : 0.0,
            a->behind - b->behind, fr, pace_behind ? " (behind now)" : "",
            a->rollbacks - b->rollbacks, a->rerun - b->rerun, a->catch_ms - b->catch_ms, a->waits - b->waits, a->wait_ms - b->wait_ms,
            a->holds - b->holds, net_adv_ours, net_adv_peer, peers, net_checks, net_gap_max);
    pace_win = pace_now;
}
static void pace_verdict(void) {
    PaceCount start; memset(&start, 0, sizeof start);
    pace_behind = 0;   /* (the fight is over: no stale bit in a PADS sent before the next fight's reset) */
    pace_fill(&pace_now);
    /* (the fight's time and speed run to its last normal frame, not to now: the GAME! freeze after it is not slow play) */
    double sec = (pace_end_ms - net_t0) / 1000;
    if (sec <= 0 || !pace_now.frames) return;
    double own = (double)pace_now.behind / pace_now.frames;
    int who; double peer = pace_peer_share(&pace_now, &start, &who);
    int known = peer >= 0;
    double speed = (double)(pace_now.key - net_key0) / (sec * 60);
    double catch_share = pace_now.catch_ms / (sec * 1000);
    int v = rbn_pace_verdict(own, known ? peer : 0, speed, catch_share);
    char peer_text[96] = "no pace data came from the other PC";
    if (known) snprintf(peer_text, sizeof peer_text, "player %d said behind in %.0f%% of its messages", who + 1, 100 * peer);
    char head[400];
    if (!known && v != RBN_VERDICT_OURS && v != RBN_VERDICT_BOTH)
        snprintf(head, sizeof head, "unknown for the other PC (no pace data came from it); this PC %s", v == RBN_VERDICT_FULL ? "kept full speed" : v == RBN_VERDICT_CATCH ? "was not behind, yet the fight ran slow, and it spent a large share of its time running frames again after rollbacks" : "was not behind, yet the fight ran slow (the time went waiting on pads or holding: the connection, or pacing outside the PCs)");
    else snprintf(head, sizeof head, "%s", pace_verdict_text(v));
    fprintf(stderr, "[rb] net pace verdict: %s. This PC behind at %.0f%% of its frames (%lld of %lld timed late, %.1f ms of its own a frame), %.0f%% of its time in frames run again after rollbacks; "
            "%s; the fight ran %.1f logic frames/s (%.0f%% speed) over %.1f s (to its last frame), %.1f frames/s\n",
            head, 100 * own, pace_now.late, pace_now.timed, pace_now.timed ? pace_now.game_ms / pace_now.timed : 0.0, 100 * catch_share,
            peer_text, speed * 60, 100 * speed, sec, pace_now.frames / sec);
}
static long long net_bytes_s, net_msgs_s, net_bytes_max_s;   /* (the PADS messages sent this second: bytes, count, the longest) */
/* (M6: the rollback's own work on the frames of this second, to tell it from the game's: the fight hash every
 * net_every frames, the saves, the once-a-second fighter line; sum, worst, count) */
static double net_w_ms[3], net_w_max[3]; static long long net_w_n[3];
static void net_work(int k, double t0) { double ms = now_ms() - t0; net_w_ms[k] += ms; if (ms > net_w_max[k]) net_w_max[k] = ms; net_w_n[k]++; }
int rbl_open(int local, int my_port, const char *host, int peer_port);
#include "hle_rb_link.h"   /* (R7: the link through the netplay relay, SSBU_RB_NET=relay) */
#include "hle_mod_play.h"   /* (the two games' mods compared: online_mods_differ) */
#include "hle_rb_watch.h"   /* (delayed spectating) */
#include "hle_rb_match.h"   /* (an Online match's players and the other one's address: online_setup_try) */
/* (R7) SSBU_RB_NET=relay,auto: this game's number comes from the room's order (rbl_relay_number), once every player is
 * in it; until then net_local is -1 and the handshake waits (net_hello) */
static int net_pending;
/* SSBU_RB_NET=online: the game's own Online mode (Quickplay): each match's players come from its set-up (online_setup) */
static u64 net_mix(u64 a, u64 b);
static int net_online, online_delay_set = -1;
/* ---- delayed spectating (hle_rb_spec.h, hle_rb_watch.h) ----
 * A Battle Arena match others in the arena look on at was left to the game's own netcode, and so was one with somebody merely
 * standing in the arena. Now player 1's game also gives every watcher both players' final pads, and a watcher's game runs the
 * fight behind them: it is nobody's (net_local = net_n, so every player is a remote one), its link says nothing to the players
 * (hle_rb_relay.c), and no frame of it runs before both its pads are here. The players never wait for it. */
static int watch_cut;                      /* (the players' game went away in the middle of the fight: this match is being left) */
static int online_arena_decided;
static int net_watching;                   /* (this match: this game only looks on) */
static u32 watch_host, watch_key, watch_fight;   /* (player 1's address; the match's key; the match's fights so far: a sudden death is the second) */
static u32 watch_match_id(u32 fight) { return (u32)(net_mix(hs_seed, 0x7370656374617465ull + fight) >> 32) | 1; }
void rbl_players(int n);
void rbl_send(const void *buf, int len);
void rbl_send_to(int p, const void *buf, int len);
int rbl_recv(void *buf, int cap);
void rbl_stats(long long *s, long long *r, long long *e);
int rbl_accept(int p);
int rbl_has_peer(int p);
/* While a set-up waits for the other games the main thread draws nothing, so the game looks frozen: say what it
 * waits for (the game window's title) and keep the freeze watchdog quiet (a known wait, not a hang). NULL: the wait is
 * over. (0.6.4: no longer also in build\rollback_status.txt: nothing read it, and it was written here, on the main thread,
 * twice a second, so a slow disk could hold the set-up up.) */
void watchdog_present(void);    /* debug_watchdog.c */
void watchdog_pause(int on);    /* debug_watchdog.c */
void gfx_set_status(const char *text);   /* gpu_d3d11.c */
static void net_wait_say(const char *what) {
    static double last; static int shown;
    double t = now_ms();
    if (what) watchdog_present();
    if (what && t - last < 500) return;
    if (!what && !shown) return;
    last = t; shown = what != NULL;
    char s[160] = "";
    if (what && net_local == 0) {
        int k = 1;
        for (int p = 1; p < net_n; p++) k += rbl_has_peer(p) ? 1 : 0;
        snprintf(s, sizeof s, "%s (%d of %d players here)", what, k, net_n);
    } else if (what) snprintf(s, sizeof s, "%s", what);
    gfx_set_status(s);
}
/* (0.5.5) SSBU_RB_WAIT_NOTE (default on; 0: as 0.5.4): a fight frame that has waited 1 s for another player's pads
 * says so - the wait popup (the loading animation in the corner, as before the fight) and the window's title - and the
 * log says how long it waited. Before, the picture just stood still (22 PCs in the freeze reports of 25-30/11, most at
 * fight frame 7 with the other game never in the fight; players closed the game). Nothing of the fight changes; the
 * watchdog still reports such a wait as before. With it on, net_gone_reset also starts net_gone_check's stall clock
 * again, so that wait ends after NET_SILENT_MS as meant ("Lost player"), not minutes later. */
static int net_wait_note_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_WAIT_NOTE"); on = !(e && *e == '0'); }
    return on;
}
/* (0.6.4-rc.4) A wait for another player's pads of LW_MS or more gets a line once it is over, with what tells whose side it was:
 * messages that came all the while, with our pads not getting there, are a line that held ours; none for long, its game or its
 * line. Log only: read from the counts net_receive keeps, nothing sent and nothing of the fight changed. At most LW_LINES a
 * fight, and at its end how many there were (net_report). */
#define LW_MS 250
#define LW_LINES 60
static long long lw_n; static double lw_ms, lw_gap;
static int lw_p = -1;                      /* (the player waited for now; -1: none) */
static double net_arrived_ms[RBN_PLAYERS]; /* (each player's newest message, as the link's thread got it) */
static void lw_arrived(int p, double at) {
    if (p == lw_p && net_arrived_ms[p] > 0 && at - net_arrived_ms[p] > lw_gap) lw_gap = at - net_arrived_ms[p];
    net_arrived_ms[p] = at;
}
typedef struct { long long in, out; u32 ours, frame, pads; } LongWait;
static LongWait lw_look(int p) {
    LongWait w = {pace_now.msgs[p], net_msgs_out, net_acked_by[p], net_heard[p], rbn_remote_newest(p)};
    return w;
}
static int lw_whom(void) {   /* (the player whose pads end first) */
    int who = -1;
    for (int p = 0; p < net_n; p++) if (p != net_local && !rbn_gone_after(p) && (who < 0 || rbn_remote_newest(p) < rbn_remote_newest(who))) who = p;
    return who;
}
static void lw_over(int p, const LongWait *a, u32 key, double ms) {
    if (p < 0 || ms < LW_MS) return;
    lw_n++; lw_ms += ms;
    if (lw_n > LW_LINES) return;
    LongWait b = lw_look(p);
    fprintf(stderr, "[rb] long wait %lld: %.0f ms at logic frame %u for player %d%s: %lld messages came meanwhile (the longest gap between two %.0f ms), %lld sent; "
            "of our pads (to %u) it had those to %u at the start, to %u at the end; its game was at frame %u, then %u; its pads were here to %u, then %u\n",
            lw_n, ms, key, p + 1, rbn_gone_after(p) ? " (gone)" : "", b.in - a->in, lw_gap, b.out - a->out,
            rbn_local_newest(), a->ours, b.ours, a->frame, b.frame, a->pads, b.pads);
}
static void net_wait_note(u32 key, int on) {
    void display_wait_popup(const char *note);
    static double t0; static long long notes;
    if (on) {
        t0 = now_ms(); notes++;
        display_wait_popup("Waiting for the other player");
        gfx_set_status("Waiting for the other player...");
        if (notes <= 10) fprintf(stderr, "[rb] net mode: logic frame %u has waited 1 s for the other players' pads: the wait is shown (SSBU_RB_WAIT_NOTE)\n", key);
    } else {
        display_wait_popup(NULL);
        gfx_set_status("");
        if (notes <= 10) fprintf(stderr, "[rb] net mode: logic frame %u: the wait for the other players' pads ended %.1f s after it was shown\n", key, (now_ms() - t0) / 1000);
    }
}
int rbl_who(void);
void rbl_assign(int p);
long long rbl_dropped(void);
double rbl_last_arrival_ms(void);
static void net_hello_send(void);
/* M6, the round trip and the delay agreed in the handshake (HELLO version 2). SSBU_RB_NET's delay -1 (the
 * launcher's RB_DELAY=auto): player 1's game picks it from the round trip (the least of the first
 * HS_RTT_SAMPLES, taken over HS_RTT_MS at least), and only then proposes the seed; player 2's game takes
 * player 1's delay always, so the two never differ. (inet1: the first 12, 2 s of a phone link just woken, had
 * 112.6 ms at least and gave delay 3; later the least was ~85 ms, delay 2.) */
#define HS_RTT_SAMPLES 30
#define HS_RTT_MS 5000.0
static int hs_delay_ready;                 /* (player 1: net_delay is chosen; player 2: taken from player 1) */
static u64 hs_peer_t[RBN_PLAYERS], hs_peer_t_at[RBN_PLAYERS];   /* each player's newest hello clock, and when (our us) it came */
static double hs_rtt_min[RBN_PLAYERS], hs_rtt_t0[RBN_PLAYERS]; static int hs_rtt_n[RBN_PLAYERS];   /* (the least: once n > 0) */
static long hs_rtt_ring[RBN_PLAYERS][RBAD_V3_WINDOW]; static int hs_rtt_ring_n[RBN_PLAYERS];   /* (0.6.0 Auto v5: the newest round trips, us) */
static int hs_peer_cost[RBN_PLAYERS];     /* (0.6.0, the host: each joiner's hello cost byte, RbnHello.cost; 0 = not said) */
static int hs_agreed_by[RBN_PLAYERS];      /* (the host: which players have the seed) */
/* (0.6.4) Rooms and Battle Arenas play straight between two games where it goes (net_relay.c), and a path lost in a fight goes on
 * through the relay: a longer trip than the one Auto chose the input delay for. So: lost while the handshake measures, what it
 * measured is thrown away; lost in a fight, the trips are measured again on the relay (path_trip) and this game's own delay gets
 * the frames the longer way costs (rbn_delay_more), Auto's limit at most, never less again in that match. Each game does it for
 * itself: a pad is read by its frame, whatever its sender's delay. Only with Auto; SSBU_RB_PATH_DELAY=0: the delay stays. */
long net_rb_path_losses(void);
int net_path_since(void);
#define PATH_TRIPS 45
static long path_losses_seen;              /* (net_rb_path_losses when the delay was chosen, or last looked at in a fight) */
static double path_ring[PATH_TRIPS], path_base;   /* the newest trips; the median trip of the way the delay stands for (0: not known yet) */
static int path_n, path_again;             /* path_again: a path was lost, measuring the way taken now */
static void path_reset(void) { path_n = path_again = 0; path_base = 0; }   /* (a fight starts; lost since the choice: path_trip sees it) */
static int double_order(const void *a, const void *b) { double x = *(const double *)a, y = *(const double *)b; return x < y ? -1 : x > y; }
static void path_trip(int p, double rtt) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_PATH_DELAY"); on = !(e && *e == '0'); }
    if (!on) return;
    long losses = net_rb_path_losses();
    if (losses != path_losses_seen) {
        path_losses_seen = losses;
        if (path_base <= 0 && hs_rtt_n[p] > 0) path_base = hs_rtt_min[p] + 12;   /* (lost before a ring was full: the handshake's trip, and the wait for the other game's frame) */
        path_again = 1; path_n = 0;
    }
    path_ring[path_n++] = rtt;
    if (path_n < PATH_TRIPS) return;
    path_n = 0;
    if (!path_again && path_base > 0) return;
    double sorted[PATH_TRIPS];
    memcpy(sorted, path_ring, sizeof sorted);
    qsort(sorted, PATH_TRIPS, sizeof sorted[0], double_order);
    double now_is = sorted[PATH_TRIPS / 2], before = path_base;
    path_base = now_is;
    if (!path_again) return;
    path_again = 0;
    double longer = before > 0 ? (now_is - before) / 2 : 0;   /* (one way) */
    int more = longer > 0 ? (int)(longer * 60 / 1000 + 0.7) : 0, was = net_delay;
    if (more > 0 && net_delay_how == NET_DELAY_AUTO) net_delay = rbn_delay_more(more, was > RBAD_V4_MAX ? was : RBAD_V4_MAX);
    fprintf(stderr, "[rb] the direct path was lost: round trip %.0f ms -> %.0f ms through the relay; this game's input delay %d%s%d\n", before, now_is, was,
            net_delay == was ? " stays " : " -> ", net_delay);
}
static u64 now_us(void) { return (u64)(now_ms() * 1000.0); }
/* (hle_hid.c) the other PC's player's controller slot, in net mode: connected here as a Pro Controller always */
int rb_slot_remote(u32 id) { return net_mode == 2 && net_local >= 0 && id < (u32)net_n && id != (u32)net_local; }
/* (#181) FIXCLOCK (hle_env.c): while a networked match is set up or under way (net_match_on, below: an Online one, one
 * agreed for rollback, a room's with other players), every game reads the same time of day; at the menus alone the
 * real clock (the Spirit Board's timers, saves). SSBU_RB_FIXCLOCK=0: the real clock always. */
int net_match_on(void);
int rb_net_fixed_clock(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_FIXCLOCK"); on = !(e && !strcmp(e, "0")); }
    return on && net_match_on();
}
/* (an Online match: Quickplay, a Local Wireless room's) this PC's controller slot its own player picked its fighter
 * with - its panel's + 0x210 as the select screen left it, the game's own choice (a pad on player 2, the keyboard
 * on player 3...) - kept from the match's set-up until online_forget; -1: none yet */
static volatile int online_own_pad = -1;
/* (hle_hid.c) which of this PC's controller slots the game's slot `id` reads. Host/Join: a joining game's controller
 * and keyboard are its player 1 here, as on every PC; once the host gives it player N, the game's slot N reads them,
 * and its slot 1 (the host's player: a remote slot) the empty slot N. An Online match: the game's slot of this game's
 * number reads the slot its player picked with (online_own_pad; until it is known, as in a Host/Join room). That slot, if it is another player's of the match (a remote one: its reads are rollback's, rb_pad),
 * reads this game's number's slot in turn, so no pad plays two of the match's slots; past the match's players it
 * stays its own, connected (the player's own slot, which the results the game sets up from its records use).
 * Only this PC's own reading: the pads the games exchange are the game slots'. */
u32 rb_slot_phys(u32 id) {
    int nl = net_local;   /* (once: online_forget may set it to -1 meanwhile, on the game's thread) */
    if (net_mode != 2 || nl < 0) return id;
    int own = net_online ? online_own_pad : -1;
    if (own >= 0) {
        if (id == (u32)nl) return (u32)own;
        if (id == (u32)own && own < net_n) return (u32)nl;
        return id;
    }
    if (nl == 0) return id;
    if (id == (u32)nl) return 0;
    if (id == 0) return (u32)nl;
    return id;
}
/* M7, Host/Join: a joining game starts with no number (net_local -1) and a random join id; it says hello with player
 * -1 and the id, and the host gives it the lowest free player (rbl_assign), says which in every hello to it after (assign),
 * and knows it again by the id when its address changes. A slot whose game has said nothing for 5 s outside a fight goes
 * to a newcomer (a friend whose game started again: another port, another id). */
static u64 hs_join_id;                     /* (a joiner: its id) */
static u64 hs_slot_id[RBN_PLAYERS];        /* (the host: each player's join id) */
static double hs_heard_ms[RBN_PLAYERS];    /* (the host: when each player was last heard) */
static int hs_agreed;
static void net_forget_player(int p) {      /* (the host: a slot given to another game) */
    hs_rtt_n[p] = 0; hs_rtt_min[p] = 0; hs_peer_t[p] = 0; hs_agreed_by[p] = 0; hs_slot_id[p] = 0;
    hs_rtt_ring_n[p] = 0; hs_peer_cost[p] = 0;
    hs_agreed = 0;   /* (the newcomer must take the seed too) */
}
static int net_join(u64 id) {
    int p = rbl_who();
    if (p >= 1 && p < net_n) { if (id) hs_slot_id[p] = id; return p; }   /* (this address's already) */
    for (int q = 1; q < net_n; q++)
        if (id && hs_slot_id[q] == id) { rbl_assign(q); return q; }      /* (the same game from another port) */
    for (int q = 1; q < net_n; q++)
        if (!rbl_has_peer(q)) {
            rbl_assign(q); net_forget_player(q); hs_slot_id[q] = id; hs_heard_ms[q] = now_ms();
            fprintf(stderr, "[rb] handshake: a game joined: it is player %d of %d\n", q + 1, net_n);
            return q;
        }
    if (!S.in_fight)
        for (int q = 1; q < net_n; q++)
            if (now_ms() - hs_heard_ms[q] > 5000) {
                rbl_assign(q); net_forget_player(q); hs_slot_id[q] = id; hs_heard_ms[q] = now_ms();
                fprintf(stderr, "[rb] handshake: player %d's game went quiet: a new joiner takes its place\n", q + 1);
                return q;
            }
    static int shown;
    if (!shown++) fprintf(stderr, "[rb] handshake: a game asked to join, but all %d players are here\n", net_n);
    return -1;
}
/* (a joiner) the host says this game is player p (of `players`) */
static void net_take_number(int p, int players) {
    if (p < 1 || p >= RBN_PLAYERS || S.in_fight) return;
    if (players >= 2 && players <= RBN_PLAYERS) net_n = players;
    if (net_local == p) return;
    if (net_local > 0) fprintf(stderr, "[rb] handshake: the host now says this game is player %d (was %d)\n", p + 1, net_local + 1);
    else fprintf(stderr, "[rb] handshake: the host made this game player %d of %d\n", p + 1, net_n);
    net_local = p;
}
/* A hello came: 1 if it is the other game's and speaks our version; then its sender is the peer (rbl_accept),
 * its clock is kept for our next hello's echo, and its echo of ours is a round trip. All by when it arrived
 * (the link's receive thread), not when the game read it: a frame's wait on each side is no part of the trip. */
/* What this game runs on, said in every hello for the other game's log (RbnHello.runs, hle_rb_net.h) */
int mods_running_count(void);          /* (hle_mod_switch.c) */
const char *rt_build_commit(void);     /* (hle_build_commit.c) */
static int rb_runs(void) {
    static int v;
    if (v) return v;
    int r[4], maker, sys, isa, fma;
#ifdef _WIN32
    sys = 1;
#elif defined(__APPLE__)
    sys = 3;
#else
    sys = 2;
#endif
#if defined(__aarch64__) || defined(_M_ARM64)
    isa = 3; maker = 3; fma = 1; (void)r;
#else
    __cpuid(r, 0); maker = r[1] == 0x756e6547 ? 1 : r[1] == 0x68747541 ? 2 : 3;   /* ("Genu", "Auth") */
    __cpuid(r, 1); fma = r[2] >> 12 & 1;
#ifdef __AVX2__
    isa = 1;
#else
    isa = 2;
#endif
#endif
    const char *b = rt_build_commit();
    int two = 0;
    if (b) for (int k = 0; k < 2; k++) two = two << 4 | (b[k] <= '9' ? b[k] - '0' : b[k] - 'a' + 10);
    return v = sys | isa << 2 | maker << 4 | fma << 6 | (mods_running_count() > 0) << 7 | two << 8;
}
static void runs_text(char *s, size_t n, int v) {
    static const char *const sys[4] = {"?", "Windows", "Linux", "macOS"}, *const isa[4] = {"another instruction set", "avx2", "x86-64-v2", "arm64"},
                             *const maker[4] = {"unknown", "Intel", "AMD", "another maker's"};
    if (!(v & 3)) { snprintf(s, n, "not said (an older version)"); return; }
    char build[8] = "?";   /* (a build whose commit is not written in) */
    if (v >> 8 & 255) snprintf(build, sizeof build, "%02x...", v >> 8 & 255);
    snprintf(s, n, "%s, %s, %s processor%s, mods %s, build %s", sys[v & 3], isa[v >> 2 & 3], maker[v >> 4 & 3], v >> 6 & 1 ? " with FMA" : " without FMA",
             v >> 7 & 1 ? "on" : "off", build);
}
static int peer_runs[RBN_PLAYERS];   /* (what each other game runs on, as its hello said: a desync's record) */
static void desync_first(int p, u32 f, u32 ours, u32 theirs, u32 key);   /* (below) */
static int net_hello_heard(const RbnHello *h) {
    int p = h->player;
    if (h->version != RBN_VERSION) return 0;
    if (net_local == 0 && p == -1) {                 /* (the host: a joiner asking for its number) */
        if ((p = net_join(h->seed)) < 0) return 0;
    } else {
        if (p < 0 || p >= RBN_PLAYERS || p == net_local) return 0;
        if (net_local != 0 && p != 0) return 0;      /* (M7: the others talk to the host only) */
        if (net_local == 0 && p >= net_n) return 0;  /* (the host: a player past the count) */
        if (rbl_accept(p) < 0) return 0;
    }
    if (net_local == 0) { hs_heard_ms[p] = now_ms(); hs_peer_cost[p] = h->cost; }
    peer_runs[p] = h->runs;
    static int runs_said[RBN_PLAYERS];
    if (runs_said[p] != h->runs + 1) {   /* (once a player, and again when another one comes) */
        char a[160], b[160];
        runs_said[p] = h->runs + 1;
        runs_text(a, sizeof a, h->runs); runs_text(b, sizeof b, rb_runs());
        fprintf(stderr, "[rb] handshake: player %d runs on: %s. This game: %s\n", p + 1, a, b);
    }
    if (net_local != 0 && h->assign) net_take_number(h->assign - 1, h->players);
    u64 now = (u64)(rbl_last_arrival_ms() * 1000.0);
    if (h->t) { hs_peer_t[p] = h->t; hs_peer_t_at[p] = now; }
    if (!hs_delay_ready && net_rb_path_losses() != path_losses_seen) {   /* (a direct path lost meanwhile: the trips so far were of another way) */
        path_losses_seen = net_rb_path_losses();
        memset(hs_rtt_min, 0, sizeof hs_rtt_min); memset(hs_rtt_n, 0, sizeof hs_rtt_n); memset(hs_rtt_ring_n, 0, sizeof hs_rtt_ring_n);
    }
    if (h->echo && h->echo + h->hold <= now) {
        double rtt = (double)(now - h->echo - h->hold) / 1000.0;
        if (!hs_rtt_n[p] || rtt < hs_rtt_min[p]) hs_rtt_min[p] = rtt;
        hs_rtt_ring[p][hs_rtt_ring_n[p]++ % RBAD_V3_WINDOW] = (long)(rtt * 1000.0 + 0.5);   /* (0.6.0 Auto v5) */
        if (hs_rtt_ring_n[p] >= 2 * RBAD_V3_WINDOW) hs_rtt_ring_n[p] -= RBAD_V3_WINDOW;
        if (!hs_rtt_n[p]) hs_rtt_t0[p] = now_ms();
        net_ping_sample(&ping_hist[p], now_ms(), rtt);
        if (hs_rtt_n[p]++ < 3 || !(hs_rtt_n[p] % 3000))   /* (a wait at the set-up measures thousands: M7 logs fewer) */
            fprintf(stderr, "[rb] handshake: round trip to player %d %.1f ms (least so far %.1f, %d measured)\n", p + 1, rtt, hs_rtt_min[p], hs_rtt_n[p]);
    }
    return 1;
}
/* the oldest frame any other player's pads are known up to (net mode); loop mode: player 2's */
static u32 net_remote_low(void) {
    if (net_mode != 2) return rbn_remote_newest(1);
    u32 low = ~0u;
    for (int p = 0; p < net_n; p++) {
        if (p == net_local || rbn_gone_known(p)) continue;   /* (gone: all its pads known) */
        if (rbn_remote_newest(p) < low) low = rbn_remote_newest(p);
    }
    return low == ~0u ? 0 : low;
}
/* M5 step 6, the match's set-up agreed (CHOICE messages): each game's own player's fighter and colour,
 * player 1's game adds the stage; applied at the player record builder (its frame hook, record_before). */
static RbnChoice ch_mine, ch_peer[RBN_PLAYERS];
static int ch_have_mine, ch_have_peer[RBN_PLAYERS];
/* (hle_hid.c, version 12) the other PC's player's controller here: a GameCube controller if its game said so in its choice
 * (its analog triggers - light shield - and the GameCube controls, as on its own PC), else a Pro Controller */
int rb_slot_remote_gc(u32 id) { return id < RBN_PLAYERS && ch_have_peer[id] && ch_peer[id].gc; }
int hid_slot_is_gc(u32 id);   /* (hle_hid.c) this PC's slot plays a GameCube controller now */
static void net_choice_send(int ask);
static int net_choice_take(const u8 *buf, int len);
static int net_rules_take(const u8 *buf, int len);
static int net_ready_take(const u8 *buf, int len);
static int net_pre_take(const u8 *buf, int len);
static int net_menu_take(const u8 *buf, int len);
static u64 net_mix(u64 h, u64 v) { h ^= v + 0x9e3779b97f4a7c15ull + (h << 6) + (h >> 2); return h * 0xff51afd7ed558ccdull; }
/* the bots: a stick direction and a button held a few frames at a time, as a frame's own function */
static RbnPad net_pad(int who, u32 f) {
    /* (loop mode with SSBU_DETERMINISTIC: nothing pressed in the fight's first frames. A wrong guess for the first one
     * has no state before it to go back to, and which of the next were guessed depended on when the first state was kept:
     * two runs differed in one frame's stick. Online the first frames' pads are nobody's: the input delay's.) */
    static int det_rest = -1;
    if (det_rest < 0) { const char *e = getenv("SSBU_DETERMINISTIC"); det_rest = e && *e && *e != '0'; }
    if (det_rest && net_mode == 1 && f - net_key0 < 12) { RbnPad n = {0}; return rbn_rest(n); }
    if (bn_on_ > 0) {   /* (the rollback bench: the same pads at the same fight frame in every fight; player 1 walks off the stage at the end) */
        f -= net_key0;
        if (who == 0 && bn_walk_from >= 0 && (long long)f >= bn_walk_from) { RbnPad w = {0}; w.lx = -32767; return rbn_rest(w); }
    }
    u64 h = net_mix((u64)who * 7919 + 1, f / (u32)(5 + who * 4));
    RbnPad p = {0};
    static const u64 press[8] = {0, 0, 1ull << 0, 1ull << 1, 1ull << 2, 0, 1ull << 0, 1ull << 7};   /* -, -, A, B, X (jump), -, A, R (shield) */
    p.buttons = press[h & 7];
    p.lx = (int16_t)((int)((h >> 8) % 3) - 1) * 32767;
    p.ly = (h >> 16) % 6 == 0 ? 32767 : (h >> 16) % 6 == 1 ? -32767 : 0;
    /* (SSBU_RB_NET_BOT=calm: no sideways stick, so the bots stay on the stage: an Online match kicks a player who
     * self-destructs too often, and the random bot does) */
    static int calm = -1;
    if (calm < 0) { const char *e = getenv("SSBU_RB_NET_BOT"); calm = e && !strcmp(e, "calm"); }
    if (calm) { p.lx = 0; if (p.ly > 0) p.ly = 0; p.buttons &= ~(1ull << 2); }   /* (no walking, no jumps: buttons where it stands) */
    /* (#181) SSBU_RB_NET_BOT_CSTICK=<player, 1..8>: that bot jumps often and pushes the right stick (the C-stick) in the
     * air: a direction held a few frames at a magnitude that moves every frame (as a thumb does: the real desyncs had
     * y -29280, -32580 .. -31527, 3336 .. 30846), then released - an analog value guessed wrong frame after frame. */
    static int cstick = -2;
    if (cstick == -2) { const char *e = getenv("SSBU_RB_NET_BOT_CSTICK"); cstick = e && *e ? atoi(e) - 1 : -1; }
    if (who == cstick) {
        u64 g = net_mix((u64)who * 104729 + 3, f / 4), k = net_mix((u64)who * 15485863 + 5, f);
        if ((g & 3) == 0) p.buttons |= 1ull << 2;   /* (X: jump) */
        if (((g >> 4) & 3) != 0) {   /* (3 of 4 windows: the C-stick pushed, a direction a window) */
            int mag = 3000 + (int)(k % 29767u), d = (int)((g >> 8) & 3);
            if (d == 0) p.rx = (int16_t)-mag; else if (d == 1) p.rx = (int16_t)mag; else if (d == 2) p.ry = (int16_t)mag; else p.ry = (int16_t)-mag;
            p.buttons &= ~((1ull << 0) | (1ull << 1));   /* (no A or B over it: the C-stick's own attack) */
        }
    }
    return rbn_rest(p);
}
/* the logic frame at which player 2's pad for frame F gets here. (In this game's frames, not on
 * wall time: the bot keeps pace with this game as a real peer would through the frame advantage;
 * on wall time, a hitch at the fight's start left this game behind for good, every pad came
 * early and nothing was ever guessed: loop1.) */
static double net_arrival(u32 f) {
    if (net_lag_hi < 0) return -1e18;
    u64 h = net_mix(0xa11, bn_on_ > 0 ? f - net_key0 : f);
    int lag = net_lag_lo + (int)(h % (u64)(net_lag_hi - net_lag_lo + 1));
    if ((int)((h >> 20) % 100) < net_loss) lag += 1 + (int)((h >> 28) % 3);
    return (double)f - net_delay + lag;
}
/* every pad come by logic frame `now`; force: also the oldest missing ones until frame now + 1 may run
 * (the wait a game makes for a peer that is too far behind: here the peer is this game's own bot) */
static void net_deliver(u32 now, int force) {
    /* (at most 64 frames ahead of now: with every pad known at once (lag max -1), going 128 past
     * net_low each frame overran rb_net's 256-frame ring within two frames, and player 2 got
     * nothing but empty pads: seed2) */
    for (u32 f = net_low; f < net_low + 128 && f <= now + 64 && f - net_key0 < 1u << 20; f++) {
        u32 i = f - net_key0;
        if (net_got[i] || (net_arrival(f) > now && !(force && !rbn_can_run(now + 1)))) continue;
        rbn_remote(1, f, net_pad(1, f));
        net_got[i] = 1;
    }
    while (net_low - net_key0 < 1u << 20 && net_got[net_low - net_key0]) net_low++;
}
unsigned rb_ring_memory(char *buf, size_t size);   /* (hle_rb_state.c; returns MB) */
void rb_prof_report(const char *when); void rb_prof_reset(void); static int rb_prof_bench(void) { const char *e = getenv("SSBU_RB_PROF"); return e && *e == '1'; }   /* (hle_rb_state.c: every save's and load's parts, round 5) */
static int early_send_on(void); static long long early_sends, early_skipped;   /* (SSBU_RB_EARLY_SEND, below) */
/* (SSBU_RB_REPORT_AT, tests) What the rollbacks cost so far in this fight: net_report's cost lines, without ending anything. */
static void rb_cost_report(void) {
    char hist[200] = "", t[512] = ""; size_t k = 0, q = 0;
    for (int d = 1; d < 16; d++) if (net_depth[d]) k += snprintf(hist + k, sizeof hist - k, " %d:%lld", d, net_depth[d]);
    for (int d = 1; d < 16 && q < sizeof t - 60; d++) if (catch_d_n[d])
        q += snprintf(t + q, sizeof t - q, " %d: %.1f ms (load %.1f, a frame %.1f)", d, catch_d_ms[d] / catch_d_n[d], catch_d_load[d] / catch_d_n[d],
                      (catch_d_ms[d] - catch_d_load[d]) / catch_d_n[d] / d);
    fprintf(stderr, "[rb] cost so far (fight frame %lld): %lld rollbacks (depths%s), %lld frames run again (%.2f each), caught up %.2f ms mean (max %.1f)\n",
            S.frames, net_rollbacks, k ? hist : " none", net_rerun, net_rollbacks ? (double)net_rerun / net_rollbacks : 0.0,
            net_rollbacks ? net_catch_ms / net_rollbacks : 0.0, net_catch_max);
    if (q) fprintf(stderr, "[rb] cost so far, catch-ups by depth:%s; %lld of %lld over a frame (16.7 ms)\n", t, catch_over, net_rollbacks);
    if (net_rollbacks) fprintf(stderr, "[rb] cost so far: %.2f frames a rollback run again before the wrong guess's (no state kept at the frame before it); saves %lld made, %lld left out\n",
                               (double)net_extra / net_rollbacks, net_saves_made, net_saves_skipped);
    for (int i = 0; i < 2; i++) if (fp_n[i]) fp_report(i);
    fp_waits_report();
    seg_report();
    rb_prof_report("so far");
}
/* How often each script random generator was drawn from, for setting two players' logs beside each other: every 600 logic
 * frames and at the fight's end. The hashes say that the generators are alike, not whether they were used (number 3 on
 * Town & City and Smashville). Each pass over a logic frame writes its counts again, and a line is only printed once that
 * frame is final: its pads all real, and further back than a rollback goes. Reads only: nothing of it is hashed or sent. */
static struct { u32 key, n[9]; } rg_at[128];
static u32 rg_next, rg_last;
static void rg_start(u32 key) { memset(rg_at, 0xff, sizeof rg_at); rg_next = (key / 600 + 1) * 600; rg_last = 0; }
static void rg_say(u32 f, const char *when) {
    const u32 *n = rg_at[f % 128].n;
    if (rg_at[f % 128].key != f) return;
    fprintf(stderr, "[rb] generators at logic frame %u%s: %u %u %u %u %u %u %u %u %u calls (number 1, the second, is not hashed)\n",
            f, when, n[0], n[1], n[2], n[3], n[4], n[5], n[6], n[7], n[8]);
}
static void rg_frame(u32 key) {
    u64 rb = rng_base();
    if (!rb) return;
    rg_at[key % 128].key = rg_last = key;
    for (int q = 0; q < 9; q++) rg_at[key % 128].n[q] = ld32(rb + 20ull * q + 16);
    if (rb_fast <= 0 && key >= rg_next + 60 && rbn_confirmed() >= rg_next) { rg_say(rg_next, ""); rg_next += 600; }
}
static void rg_end(void) {   /* (a round frame a little before the last one, so that both logs name the same) */
    u32 c = rbn_confirmed();
    if (c > rg_last) c = rg_last;
    if (c >= 38) rg_say((c - 8) / 30 * 30, " (the fight's end)");
    rg_last = 0;
}
static u32 we_sp_key;   /* (the last real safe point's logic frame; below) */
static void in_say(int start);   /* (the split log: below) */
static void net_report(void) {
    char name[64];
    in_say(0);
    {   char m[768]; rb_ring_memory(m, sizeof m); fprintf(stderr, "[rb] ring memory at the fight's end: %s\n", m); }
    rb_prof_report("in the fight");
    if (net_mode == 2) snprintf(name, sizeof name, "build/rb_net_%d.txt", net_local);
    else snprintf(name, sizeof name, "build/rb_loop_%d.txt", net_lag_hi);
    FILE *o = fopen(name, "w");
    long long n = 0;
    /* (Only frames that ran on real pads, as net_final_frame sends them. Every hash was written before: the fight's end leaves the last
     * few on guesses nothing runs again, and a wrong one made two equal games' files differ at their last frame. What is left out is
     * said, with its hashes, and a game that ran further past the pads than it may is a failure, not a guess: counted by the frames it
     * ran, as one whose rollback is put off again and again hashes none of them.) */
    u32 real = rbn_real_to(), newest = we_sp_key;
    int left = 0; char lt[400] = ""; size_t lk = 0;
    for (u32 i = 0; i < (u32)net_frames + 600 && i < 1u << 20; i++) {
        if (!net_final[i]) continue;
        if (net_key0 + i > real) {
            if (net_key0 + i > newest) newest = net_key0 + i;
            if (left++ < 8) lk += (size_t)snprintf(lt + lk, sizeof lt - lk, " %u:%016llx", i, (unsigned long long)net_final[i]);
            continue;
        }
        if (o) { fprintf(o, "%u %016llx\n", i, (unsigned long long)net_final[i]); n++; }
    }
    if (o) fclose(o);
    fprintf(stderr, "[rb] final hashes: real pads to logic frame %u; %d hashed frame(s) after it left out of the file, the game ran up to %u frame(s) past it (%d can be)%s%s%s\n",
            real, left, newest > real ? newest - real : 0, rbn_max_back(), newest > real && newest - real > (u32)rbn_max_back() ? ": TOO MANY LEFT OUT" : "",
            left ? "; by the file's numbers:" : "", lt);
    char hist[200] = ""; size_t k = 0;
    for (int d = 1; d < 16; d++) if (net_depth[d]) k += snprintf(hist + k, sizeof hist - k, " %d:%lld", d, net_depth[d]);
    fprintf(stderr, "[rb] saves: %lld made, %lld left out (the other's next pad already there, or %lld of them: their logic frame's state already kept, %lld: "
            "a state a frame or so before kept, SSBU_RB_NET_SAVE_EVERY; %lld made all the same: "
            "a guest thread came or went)\n", net_saves_made, net_saves_skipped, net_saves_same, net_saves_sparse, net_saves_threads);
    fprintf(stderr, "[rb] saves' spacing measured at the fight's end (used with SSBU_RB_NET_SAVE_EVERY=auto): every %d guessed logic frames (a frame run again %.1f ms)\n", net_save_every, net_sp_cr);
    fprintf(stderr, "[rb] resyncs: %lld (%lld DESYNCs at frames 30 or more after the last one's rollback), rollbacks impossible: %lld, saves left out while a wrong guess waited: %lld; at most %u logic frames between two compared\n",
            net_resyncs, net_desyncs_at_resync, net_impossible, net_saves_pending, net_gap_max);
    if (net_saves_anchor) fprintf(stderr, "[rb] saves made only for a resync to come: %lld (SSBU_RB_RESYNC_ANCHOR)\n", net_saves_anchor);
    fprintf(stderr, "[rb] resyncs with no state in the frames hashed alike: %lld; saves refused (a thread stayed in a job): %lld\n", net_resync_impossible, net_saves_refused);
    fprintf(stderr, "[rb] resyncs given up (no frame hashed alike after them): %s; left out as too deep: %lld\n", net_resync_off ? "yes" : "no", net_resync_too_deep);
    fprintf(stderr, "[rb] saves held up by a thread in a job: %lld waited for it, %lld not made (SSBU_RB_SAVE_HOME)\n", rb_save_away_waits, rb_save_away_refused);
    fprintf(stderr, "[rb] loads held up by a thread on another fiber: %lld went ahead after a wait, %lld refused; %lld rollbacks from an older state instead\n",
            rb_fiber_retried_ok, rb_fiber_refused, net_older);
    fprintf(stderr, "[rb] net check: %lld frames hashed again after a rollback with their pads all real, %lld of them DIFFERENT%s\n", net_again, net_again_bad,
            net_again_bad ? " (the passes are in the log: net check lines)" : "");
    if (lw_n) fprintf(stderr, "[rb] long waits of this fight: %lld of %d ms or more, %.0f ms in all, %lld of them listed\n", lw_n, LW_MS, lw_ms, lw_n < LW_LINES ? lw_n : (long long)LW_LINES);
    if (net_mode == 2)
        fprintf(stderr, "[rb] early send (SSBU_RB_EARLY_SEND=%d): %lld pads sent at their frame's first read, %lld safe point sends left out as already sent\n",
                early_send_on(), early_sends, early_skipped);
    fprintf(stderr, "[rb] loop mode done (delay %d, lag %d..%d, loss %d%%): %lld rollbacks (depths%s), %lld frames run again, caught up %.1f ms mean (max %.1f); "
            "%lld frames waited for pads (%.1f ms), %lld rollbacks too deep for the ring; %lld final hashes in %s\n",
            net_delay, net_lag_lo, net_lag_hi, net_loss, net_rollbacks, k ? hist : " none", net_rerun,
            net_rollbacks ? net_catch_ms / net_rollbacks : 0, net_catch_max, net_waits, net_wait_ms, net_too_deep, n, name);
    {
        char t[512] = ""; size_t q = 0;
        for (int d = 1; d < 16 && q < sizeof t - 60; d++) if (catch_d_n[d])
            q += snprintf(t + q, sizeof t - q, " %d: %.1f ms (load %.1f, a frame %.1f)", d, catch_d_ms[d] / catch_d_n[d], catch_d_load[d] / catch_d_n[d],
                          (catch_d_ms[d] - catch_d_load[d]) / catch_d_n[d] / d);
        if (net_saves_real) fprintf(stderr, "[rb] catch-up saves at the newest all-real frame: %lld\n", net_saves_real);
        if (net_rerun_saved || net_rerun_left)
            fprintf(stderr, "[rb] catch-ups' frames but the last: %lld saved, %lld left out; catch-ups' last frames left unsaved: %lld\n",
                    net_rerun_saved, net_rerun_left, net_saves_after_catch);
        fprintf(stderr, "[rb] pad reads in this fight (#181): %.2f of player 1 a fight frame; on the safe point's thread, logic frame -1..+2 of the safe point's: %lld %lld %lld %lld (other %lld); "
                "on other threads: %lld %lld %lld %lld (other %lld)\n", S.frames ? (double)pr_reads_p0 / S.frames : 0.0,
                pr_hist[0][1], pr_hist[0][2], pr_hist[0][3], pr_hist[0][4], pr_hist[0][0], pr_hist[1][1], pr_hist[1][2], pr_hist[1][3], pr_hist[1][4], pr_hist[1][0]);
        if (net_rollbacks) fprintf(stderr, "[rb] rollbacks: %.2f frames each run again before the wrong guess's (no state kept at the frame before it)\n", (double)net_extra / net_rollbacks);
        extern double gpu_q_busy_ms[2]; extern long long gpu_q_jobs[2];
        static double gb[2]; static long long gj[2];
        if (net_rerun) fprintf(stderr, "[rb] the GPU thread: %.2f ms in %.1f submissions a frame run again, %.1f ms in all the others\n",
                               (gpu_q_busy_ms[1] - gb[1]) / net_rerun, (double)(gpu_q_jobs[1] - gj[1]) / net_rerun, gpu_q_busy_ms[0] - gb[0]);
        memcpy(gb, gpu_q_busy_ms, sizeof gb); memcpy(gj, gpu_q_jobs, sizeof gj);
        if (q) fprintf(stderr, "[rb] catch-ups by depth:%s; %lld of %lld over a frame (16.7 ms)\n", t, catch_over, net_rollbacks);
        for (int d = 1; d < 16; d++) if (catch_s_n[0][d] && catch_s_n[1][d])
            fprintf(stderr, "[rb] catch-ups by side, depth %d: off %lld of %.2f ms (load %.2f), on %lld of %.2f ms (load %.2f)\n", d, catch_s_n[0][d], catch_s_ms[0][d] / catch_s_n[0][d],
                    catch_s_load[0][d] / catch_s_n[0][d], catch_s_n[1][d], catch_s_ms[1][d] / catch_s_n[1][d], catch_s_load[1][d] / catch_s_n[1][d]);
        fprintf(stderr, "[rb] wrong guesses by kind: buttons %lld, left stick only %lld, right stick only %lld, triggers only %lld; of the sticks', %lld under 2048 apart\n",
                rbn_miss[0], rbn_miss[1], rbn_miss[2], rbn_miss[3], rbn_miss[4]);
        /* (a frame run again by part: the game's own time, the census, its save if any, the rest of the safe point) */
        for (int k = 0; k < 2; k++) if (fp_n[k]) fp_report(k);
        fp_waits_report();
        seg_report();
    }
    if (net_mode == 2) {
        long long s, r, e; rbl_stats(&s, &r, &e);
        s -= net_link_base[0]; r -= net_link_base[1]; e -= net_link_base[2];   /* (this fight's) */
        fprintf(stderr, "[rb] net mode (player %d): %lld hashes compared with the peer's, %lld DIFFERENT%s; messages %lld sent (%lld failed), %lld received; "
                "%lld frames waited for the peer's pads (%.1f ms), %lld frames held back for the frame advantage (%s); ack round trip %.1f ms mean\n",
                net_local + 1, net_checks, net_desyncs, net_desyncs ? "" : " (in sync)", s, e, r, net_waits, net_wait_ms, net_sync_waits,
                net_hold_sleep > 0 ? "slept" : "refreshes left out", net_rtt_n ? net_rtt_sum / net_rtt_n : -1.0);
        fprintf(stderr, "[rb] time sync: %lld frames slowed, %.1f ms in all (%.2f ms a frame slowed); the last lead measured %.1f ms\n",
                net_ts_n, net_ts_ms, net_ts_n ? net_ts_ms / net_ts_n : 0.0, rbn_sync_gap_ms());
        {   u32 rb_slot_phys(u32 id);
            fprintf(stderr, "[rb] this game's player %d: %lld pad reads in this fight, %lld with input (the first at logic frame %u); "
                    "its pad is this PC's controller slot %u\n", net_local + 1, (long long)own_reads, (long long)own_live, own_live ? own_first : 0,
                    net_local >= 0 ? rb_slot_phys((u32)net_local) + 1 : 0);
            own_reads = own_live = 0; own_first = 0;
        }
        rbl_relay_report();   /* (R7, SSBU_RB_NET=relay: which way the messages went) */
    }
}
/* this game's newest frame whose hash is final (its pads all known), with that hash; 0: none yet.
 * (M6: final once the frame's OWN pads are real, not the frame before's. The false desyncs at KO launches
 * (twopc18, twopc19): a frame final by the old rule held one hash, then a wrong guess at that very frame rolled it
 * back and it came out another; with nothing before it changed, part of a frame's state follows its own pads
 * after all (player 1's pad is read after the safe point; the other's, or some part, not). A frame's hash
 * now waits one frame more, and a wrong guess at a frame clears its own hash too. check_again still flags
 * frames final by the old rule that change, to find which part.) */
static u32 net_final_frame(u32 key, u64 *h) {
    u32 c = rbn_confirmed();
    if (c > key) c = key;
    for (u32 f = c; f >= net_key0 && f + 8 + (u32)net_every > c; f--) {
        u32 i = f - net_key0;
        if (i < 1u << 20 && net_final[i]) { *h = net_final[i]; return f; }
    }
    return 0;
}
/* (the first desync: every player's pads for the frames before it, as this game played them - the other PC's log has
 * the same lines, so the two show whether the pads or the game went apart) */
/* (v0.9.6, diagnostics: desyncs with every pad alike on both PCs (three matches over the internet, 11-01): one fighter's action or position
 * apart, the PC that rolls back more being one side) The last RB_HIST rollbacks, and on the first desync every frame
 * kept (check_recs: the last 64, hashed every frame now) and those rollbacks, to set beside the other PC's log: the first
 * frame apart, and whether this PC ran it again after a rollback. */
#define RB_HIST 32
static struct { u32 at, to; int depth, older; } rb_hist[RB_HIST];
static long long rb_hist_n;
static void rb_hist_add(u32 at, u32 to, int older) {
    int k = (int)(rb_hist_n++ % RB_HIST);
    rb_hist[k].at = at; rb_hist[k].to = to; rb_hist[k].depth = (int)(at - to); rb_hist[k].older = older;
}
/* Two random generators (xorshift128) in the two games, for the log alone (0.6.4); neither is in the hash the games compare.
 * 0, the game's global one: some sixty places draw from it, a changing stage's next form among them. 1, script generator 1, the
 * second of the nine: left out of the hash because something outside the fight drew from it on Final Destination, starting at
 * another frame in each run. Were one drawn from a different number of times in one of the games, they would go apart only when
 * something visible comes of it, maybe minutes later, and a desync's report would show that and not the cause. So each game sends
 * its last final frames' states (GEN, every 16 frames, a message for each generator), and the first frame that differs is logged.
 * Nothing is decided by it: no DESYNC, no resync. SSBU_RB_GEN_CHECK=0: off. (tests/test_rb_gen_check.py builds what is between the
 * GEN_CHECK markers alone.) */
#define GLOBAL_GEN 0x71052391c0ull
/* GEN_CHECK begin */
static const char *const gen_name[RBN_GENS] = {"global generator", "script generator 1"};
static struct { u32 key, w[4]; } gen_own[RBN_GENS][256];
static struct { u32 key, h, done; } gen_peer[RBN_GENS][RBN_PLAYERS][256];   /* done: the frame this slot last compared */
static struct { long long n, bad; u32 first, good, newest; } gen_seen[RBN_GENS];   /* first: the first frame that differed; good: the newest alike before it; newest: the newest compared */
static int gen_on(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_GEN_CHECK"); v = !(e && *e == '0'); }
    return v && net_mode == 2;
}
static void gen_reset(void) { memset(gen_own, 0, sizeof gen_own); memset(gen_peer, 0, sizeof gen_peer); memset(gen_seen, 0, sizeof gen_seen); gen_fight = 1; }
static void gen_note(u32 key) {   /* (where a frame's hash is taken) */
    if (!gen_on()) return;
    u64 rb = rng_base();   /* (0: the script generators are not there) */
    for (int q = 0; q < RBN_GENS; q++) {
        u64 at = q ? rb ? rb + 20 : 0 : GLOBAL_GEN;
        gen_own[q][key % 256].key = at ? key : 0;
        for (int k = 0; k < 4 && at; k++) gen_own[q][key % 256].w[k] = ld32(at + 4ull * k);
    }
}
static u32 gen_hash(int q, u32 f) {   /* 0: this game's frame f was not hashed, or runs again */
    u32 i = f - net_key0;
    if (f < net_key0 || i >= 1u << 20 || !net_final[i] || gen_own[q][f % 256].key != f) return 0;
    u32 h = (u32)hfnv(0xcbf29ce484222325ull, gen_own[q][f % 256].w, 16);
    return h ? h : 1;
}
static void gen_lines(int q, u32 to, int n) {   /* the frames up to `to`, each with how often it was drawn from since the one before */
    char t[600]; size_t k = 0; t[0] = 0;
    for (u32 f = to >= net_key0 + (u32)n ? to - (u32)n : net_key0; f <= to && k < sizeof t - 40; f++) {
        if (!gen_hash(q, f)) continue;
        int d = f > net_key0 && gen_hash(q, f - 1) ? rbn_gen_draws(gen_own[q][(f - 1) % 256].w, gen_own[q][f % 256].w, 4096) : -1;
        k += (size_t)snprintf(t + k, sizeof t - k, d < 0 ? " %u:%08x" : " %u:%08x+%d", f, gen_hash(q, f), d);
    }
    fprintf(stderr, "[rb]   %s here (information only), frame:state's hash+draws since the frame before:%s\n", gen_name[q], t);
}
static void gen_report(void) {
    if (!gen_on()) return;
    for (int q = 0; q < RBN_GENS; q++) {
        if (gen_seen[q].bad) fprintf(stderr, "[rb]   %s (information only): first apart from the other game's at logic frame %u (last alike %u); %lld frames compared up to %u, %lld different\n", gen_name[q], gen_seen[q].first, gen_seen[q].good, gen_seen[q].n, gen_seen[q].newest, gen_seen[q].bad);
        else if (gen_seen[q].n) fprintf(stderr, "[rb]   %s (information only): %lld frames compared with the other game's, up to logic frame %u, none different (nothing is known of later ones)\n", gen_name[q], gen_seen[q].n, gen_seen[q].newest);
        else fprintf(stderr, "[rb]   %s (information only): not compared (the other game sent nothing of it: an older version, switched off there, or too short a fight)\n", gen_name[q]);
    }
}
static int net_gen_take(const u8 *buf, int len) {
    static RbnGen g;
    if (!rbn_gen_parse(buf, (size_t)len, &g)) return 0;
    if (!gen_on() || g.player == net_local || g.player >= net_n || rbl_accept(g.player) < 0) return 1;
    for (int i = 0; i < g.count; i++) if (g.h[i]) { u32 f = g.first + (u32)i; if (gen_peer[g.which][g.player][f % 256].done == f) continue; gen_peer[g.which][g.player][f % 256].key = f; gen_peer[g.which][g.player][f % 256].h = g.h[i]; }
    return 1;
}
static void gen_step_one(int q, u32 c) {   /* c: the newest frame whose pads are all real */
    static RbnGen g;
    static u8 out[RBN_GEN_HEAD + 4 * RBN_GEN_MAX];
    g.which = q; g.player = net_local; g.count = c - net_key0 >= RBN_GEN_MAX ? RBN_GEN_MAX : (int)(c - net_key0) + 1; g.first = c - (u32)g.count + 1;
    for (int i = 0; i < g.count; i++) g.h[i] = gen_hash(q, g.first + (u32)i);
    size_t k = rbn_gen_build(out, sizeof out, &g);
    if (k) rbl_send(out, (int)k);
    for (u32 f = c > net_key0 + 128 ? c - 128 : net_key0; f <= c; f++) for (int p = 0; p < net_n; p++) {
        u32 mine = gen_hash(q, f);
        if (p == net_local || !mine || gen_peer[q][p][f % 256].key != f || (rbn_gone_after(p) && f > rbn_gone_after(p))) continue;
        gen_peer[q][p][f % 256].key = 0; gen_peer[q][p][f % 256].done = f;   /* (each frame once: a frame comes in two messages) */
        gen_seen[q].n++; if (f > gen_seen[q].newest) gen_seen[q].newest = f;
        if (mine == gen_peer[q][p][f % 256].h) { if (!gen_seen[q].bad && f > gen_seen[q].good) gen_seen[q].good = f; continue; }
        if (gen_seen[q].bad++) continue;
        gen_seen[q].first = f;
        fprintf(stderr, "[rb] net info (information only): the game's %s is apart from player %d's at logic frame %u (last seen alike at %u; ours %08x, theirs %08x); "
                "%lld DESYNCs so far. Something only drawn may use it too\n", gen_name[q], p + 1, f, gen_seen[q].good, mine, gen_peer[q][p][f % 256].h, net_desyncs);
        gen_lines(q, f, 12);
    }
}
static void gen_step(u32 key) {   /* (every 16 frames of the fight, at the safe point) */
    if (!gen_on() || key % 16) return;
    u32 c = rbn_confirmed();   /* (final: see net_final_frame) */
    if (c > key) c = key;
    if (c < net_key0) return;
    for (int q = 0; q < RBN_GENS; q++) gen_step_one(q, c);
}
/* GEN_CHECK end */
static void setup_report(void);   /* (the match's set-up here and in the other game, beside record_before) */
#ifdef __linux__
#include <sys/utsname.h>
const char *rt_ww_mode(void);   /* (linux/win32.c) */
#endif
static void net_desync_dump(void) {
#ifdef __linux__
    struct utsname un;   /* (the kernel lists the written pages; one before 6.8.10 can miss a page it swaps out meanwhile) */
    fprintf(stderr, "[rb]   Linux %s, write watch: %s\n", uname(&un) ? "?" : un.release, rt_ww_mode());
#endif
    char fp[320]; fp_odd_text(fp, sizeof fp);
    fprintf(stderr, "[rb]   this thread's MXCSR now %08x; processor %s\n", _mm_getcsr(), cpu_brand());
    fprintf(stderr, "[rb]   the rounding state: %s\n", fp);
    fprintf(stderr, "[rb]   the game's code here: %s\n", game_code_made());
    setup_report();
    gen_report(); for (int q = 0; q < RBN_GENS; q++) gen_lines(q, net_first_desync >= 0 ? (u32)net_first_desync : 0, 12);
    fprintf(stderr, "[rb]   frames kept here (logic frame, pads all real when hashed or not, hash, each fighter):\n");
    u32 lo = ~0u;
    for (int k = 0; k < 64; k++) if (check_recs[k].key && check_recs[k].key < lo) lo = check_recs[k].key;
    for (u32 key = lo; lo != ~0u && key < lo + 64 * (u32)(net_every > 0 ? net_every : 1); key++) {
        const CheckRec *r = &check_recs[(key / (u32)(net_every > 0 ? net_every : 10)) % 64];
        if (r->key != key) continue;
        char t[256];
        char both[120] = ""; size_t bk = 0;   /* (the others' hashes of it, and its last run again) */
        const ApartRec *a = ap_at(key, 0);
        for (int p = 0; a && p < net_n; p++) if (p != net_local && bk < sizeof both - 30)
            bk += (size_t)(a->theirs[p] && a->old && !r->final ? snprintf(both + bk, sizeof both - bk, " theirs %08x -", a->theirs[p]) :   /* (ours was taken back) */
                           a->theirs[p] ? snprintf(both + bk, sizeof both - bk, " theirs %08x %s", a->theirs[p], a->theirs[p] == (u32)r->h ? "alike" : "APART") : snprintf(both + bk, sizeof both - bk, " theirs ?"));
        if (a && a->again && bk < sizeof both - 30) snprintf(both + bk, sizeof both - bk, "; again %08x %s", a->ours, a->ours == a->was ? "same" : "DIFFERENT");
        fprintf(stderr, "[rb]   kept %u %s %08x%s\n", key, r->final ? "real" : "guess", (u32)r->h, both);
        for (u32 q = 0; q < r->f.n; q++) {
            frec_text(t, sizeof t, &r->f.f[q]); fprintf(stderr, "[rb]     %s\n", t);
            frec_bits(t, sizeof t, &r->f.f[q]); fprintf(stderr, "[rb]     %s\n", t);
            body_bits(t, sizeof t, &r->f, q); fprintf(stderr, "[rb]     %s\n", t);
        }
        fprintf(stderr, "[rb]     generator calls %u %u %u %u %u %u %u %u %u\n", r->w[4], r->w[9], r->w[14], r->w[19], r->w[24], r->w[29], r->w[34], r->w[39], r->w[44]);
    }
    fprintf(stderr, "[rb]   the last rollbacks here (%lld in this fight):", rb_hist_n);
    for (long long k = rb_hist_n > RB_HIST ? rb_hist_n - RB_HIST : 0; k < rb_hist_n; k++) {
        int i = (int)(k % RB_HIST);
        fprintf(stderr, " %u->%u%s", rb_hist[i].at, rb_hist[i].to, rb_hist[i].older ? "(older)" : "");
    }
    fprintf(stderr, "\n");
}
static void in_show(u32 from, u32 to);   /* (the remembered inputs: below) */
static void net_desync_pads(u32 f) {
    for (int p = 0; p < net_n; p++) {
        fprintf(stderr, "[rb]   pads of player %d%s, frames %u..%u:", p + 1, p == net_local ? " (this game's)" : "", f > 20 ? f - 19 : 1, f);
        for (u32 k = f > 20 ? f - 19 : 1; k <= f; k++) {
            RbnPad d = rbn_get(p, k, NULL);
            fprintf(stderr, " %llx/%d,%d/%d,%d/%d,%d", (unsigned long long)d.buttons, d.lx, d.ly, d.rx, d.ry, d.lt, d.rt);
        }
        fprintf(stderr, "\n");
    }
}
/* A DESYNC (a final frame's hash differs from the other game's) rolls this game back to the state before that frame
 * and runs the frames again with the pads both games have: what a wrong guess left uncorrected (a load refused, a
 * rollback too deep, SSBU_RB_TEST_IGNORE) is corrected so, in both games, as each sees the other's hash differ. At most
 * one a 30 logic frames (by the frame found different), 30 a fight; SSBU_RB_RESYNC=0: off (the DESYNC said, and play on).
 * A resync sends no state: it only runs this game's frames again. A cause the pads do not carry (#482: the name-tag
 * controls read from a different list in one game) splits the games again in every run, nothing hashes alike after it,
 * the target stays at the frame after the last one alike, and each resync went back further (a player's Quickplay:
 * 30 resyncs, all to logic frame 130, rollbacks of 100 and more frames, 7.5 logic frames/s). So: SSBU_RB_RESYNC_TRIES
 * (3) resyncs while no frame hashes alike, then none more this fight - the games play on apart at full speed, as with
 * SSBU_RB_RESYNC=0; and no try after the first further back than SSBU_RB_RESYNC_DEPTH (90) logic frames.
 * (24/12) SSBU_RB_RESYNC_SHORT (default on; 0: as before) adds two rules:
 *  - the first try too goes back no further than SSBU_RB_RESYNC_FIRST (60) logic frames. It went as far as the states kept, and
 *    those can be hundreds of frames old: none is made while the other game's pads come in time. But then nothing was guessed
 *    either, and a resync corrects only what a wrong guess left; a guess always has a state a few frames before it. A tester's
 *    game stood still while 637 frames ran again, for the same hashes.
 *  - a resync whose frames all hashed here as they had before is the last one, until a frame hashes alike again: this game gets the
 *    same fight from the same pads, and three times is no different (a match apart by the last bit of a joint).
 * SSBU_RB_RESYNC_ANCHOR=<n> (default 0, off): a state at least every n logic frames, guessed or not, so that a try is always
 * near. It costs a save every n frames of a stretch that has none now. */
static int resync_short(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_RESYNC_SHORT"); v = !(e && *e == '0'); }
    return v;
}
static int resync_first(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_RESYNC_FIRST"); v = e && *e ? atoi(e) : 60; if (v < 10) v = 10; }
    return v;
}
static void net_resync(u32 f, u32 key) {
    if (net_watching) return;   /* (a watcher keeps no states and changes nothing of the players') */
    static int on = -1, tries = -1;
    if (net_resync_off) return;
    /* (back to the frame after the last one both games hashed alike: the frames between, run on a wrong guess, had
     * their hashes cleared and are not compared, so the first one found different can lie after the wrong guess) */
    u32 seen = f;
    if (net_last_good >= net_key0 && net_last_good + 1 < f) f = net_last_good + 1;
    if (on < 0) { const char *e = getenv("SSBU_RB_RESYNC"); on = !(e && *e == '0'); }
    /* (counted by the frame found different: the target stays at the last frame alike until the games agree again) */
    if (!on || net_resyncs >= 30 || (net_resync_seen && seen < net_resync_seen + 30)) return;
    if (tries < 0) { const char *e = getenv("SSBU_RB_RESYNC_TRIES"); tries = e && *e ? atoi(e) : 3; if (tries < 1) tries = 1; }
    if (net_resync_deep < 0) { const char *e = getenv("SSBU_RB_RESYNC_DEPTH"); net_resync_deep = e && *e ? atoi(e) : 90; if (net_resync_deep < 10) net_resync_deep = 10; }
    if (!net_resyncs || net_last_good != net_resync_good_at) net_resync_same = 0;   /* (a frame hashed alike since: the last one joined them) */
    {   static int hopeless_on = -1;
        if (hopeless_on < 0) { const char *e = getenv("SSBU_RB_RESYNC_HOPELESS"); hopeless_on = !(e && *e == '0'); }
        if (net_resync_hopeless && net_last_good != net_resync_good_at) net_resync_hopeless = 0;   /* (alike again: try anew) */
        if (hopeless_on && net_resync_hopeless == f + 1) {
            net_resync_seen = seen;
            if (++net_resync_hopeless_skipped <= 3)
                fprintf(stderr, "[rb] net mode: RESYNC NOT ASKED: the last resync to logic frame %u found no state to run from, and none older will come "
                        "(SSBU_RB_RESYNC_HOPELESS=0 asks again)\n", f);
            return;
        }
    }
    if (net_resync_same >= tries) {
        net_resync_off = 1;   /* (a resync asked earlier in this step still runs: net_step takes its flag) */
        fprintf(stderr, "[rb] net mode: RESYNC GIVEN UP: %d resyncs ran the frames from logic frame %u again with the pads both games have, "
                "and no frame hashed alike after them: what differs is not in the pads; no more resyncs this fight, the games play on apart\n",
                net_resync_same, f);
        return;
    }
    if (resync_short() && ap_rs.on && ap_rs.again > 0 && ap_rs.same == ap_rs.again && net_resync_same > 0 && net_last_good == net_resync_good_at) {
        net_resync_seen = seen;
        if (ap_same_said != ap_rs.at) fprintf(stderr, "[rb] net mode: NO MORE RESYNCS until the games agree again: the one to logic frame %u gave this game the same hashes as before (%lld of %lld): "
                                           "what differs is not in the pads (SSBU_RB_RESYNC_SHORT=0: tried again)\n", ap_rs.from, ap_rs.same, ap_rs.again);
        ap_same_said = ap_rs.at;
        return;
    }
    /* (a try after the first: no further back than SSBU_RB_RESYNC_DEPTH from the state its rollback would load, which
     * can be far older than the frame - saves are left out while the pads come in time. The first goes as far as the
     * states kept: a wrong guess left uncorrected is joined by one run again, however long. Checked here, before the
     * mismatch is put: in net_step it would have taken the place of a wrong guess's own, never rolled back then) */
    u32 found = 0;
    int most = net_resync_same > 0 ? net_resync_deep : resync_short() ? resync_first() : 0;   /* (0: no limit) */
    if (most > 0 && f > 0 && key > f && rb_ring_find(f - 1, &found) >= 0 && key - found > (u32)most) {
        net_resync_seen = seen;
        if (++net_resync_too_deep <= 3)
            fprintf(stderr, "[rb] net mode: RESYNC LEFT OUT: the games differ from logic frame %u, the newest state before it is %u, %u frames before this game's %u (at most %d, %s)\n",
                    f, found, key - found, key, most, net_resync_same > 0 ? "SSBU_RB_RESYNC_DEPTH" : "SSBU_RB_RESYNC_FIRST");
        return;
    }
    net_resync_same++; net_resync_good_at = net_last_good;
    net_resyncs++; net_resync_last = f; net_resync_seen = seen; net_resync_key = 0; net_resync_pending = 1;
    net_resync_min = net_alike_from && net_alike_from <= f ? net_alike_from : 0;   /* (a state from before that run may already differ) */
    rbn_put_mismatch(f);
    fprintf(stderr, "[rb] net mode: RESYNC %lld: the games differ at logic frame %u: back to the state before it, its frames run again with the pads both games have\n",
            net_resyncs, f);
}
/* Forced cases (tests): SSBU_RB_TEST_IGNORE=<logic frame>: the first wrong guess handled from that frame on is left as
 * it is (a silent desync, as when no state could be loaded); SSBU_RB_TEST_REFUSE=<frame>,<n>: the first n rollbacks from
 * that frame on are refused (as a thread on another fiber refuses a load); SSBU_RB_TEST_DROP=<frame>: every state is
 * dropped before the first rollback from that frame on (no state old enough). */
static int test_case(int k, const char *name, u32 key, int *left) {
    static int init[3]; static long at[3], n[3];
    if (!init[k]) { init[k] = 1; const char *e = getenv(name); at[k] = e && *e ? strtol(e, NULL, 0) : -1; n[k] = 1; if (e && strchr(e, ',')) n[k] = strtol(strchr(e, ',') + 1, NULL, 0); }
    if (at[k] < 0 || (long)key < at[k] || n[k] <= 0) return 0;
    n[k]--; if (left) *left = (int)n[k];
    return 1;
}
static void net_compare(u32 key) {
    if (watch_cut) return;   /* (the frames after it are nobody's) */
    u32 c = rbn_confirmed();   /* (final: see net_final_frame) */
    if (c > key) c = key;
    for (u32 f = net_checked + 1; f <= c; f++) {
        u32 i = f - net_key0;
        if (i >= 1u << 20 || !net_final[i]) continue;
        for (int p = 0; p < net_n; p++) {
            if (p == net_local || !net_peer_check[p] || !net_peer_check[p][i]) continue;
            if (rbn_gone_after(p) && f > rbn_gone_after(p)) continue;   /* (a gone player's hashes past its cutoff: it played other pads) */
            net_checks++; net_cmp_seen(f); ap_compared(f, (u32)net_final[i] == net_peer_check[p][i]);
            if ((u32)net_final[i] == net_peer_check[p][i]) { if (f > net_last_good) net_last_good = f; if (f > net_last_bad && net_alike_from <= net_last_bad) net_alike_from = f; }
            else if (f > net_last_bad) net_last_bad = f;
            if ((u32)net_final[i] != net_peer_check[p][i]) {
                if (!net_desyncs) { net_first_desync = f; desync_first(p, f, (u32)net_final[i], net_peer_check[p][i], key); }
                if (net_desyncs++ < 3) {   /* (the first few, each with this game's fields: M6) */
                    fprintf(stderr, "[rb] net mode: DESYNC with player %d at logic frame %u (ours %08x, theirs %08x)%s\n", p + 1, f, (u32)net_final[i],
                            net_peer_check[p][i], net_checks <= 1 ? ": the games did not start the same match (characters, colours, stage, rules or the seed differ)" : "");
                    check_desync_show(f);
                    if (net_desyncs == 1) { perf_net_live(); net_desync_pads(f); in_show(f > 16 ? f - 16 : 0, f + 2); in_say(0); net_desync_dump(); rb_keep_dump("a desync"); ap_window(f, key + AP_AFTER, "the first difference and after"); }
                }
                if (net_resync_key && f > net_resync_key + 30) net_desyncs_at_resync++;
                net_resync(f, key);
            }
        }
    }
    if (c > net_checked) net_checked = c;
}
/* (a watcher) the pads that came, into rollback's queue as the players' own, and the players' hashes */
static void watch_feed(u32 key) {
    u32 have = rbw_watch_have();
    double heard = now_ms() - rbw_watch_quiet_ms();
    for (int p = 0; p < net_n; p++) {
        RbnPad pad;
        for (u32 f = rbn_remote_newest(p) + 1; f <= have && f <= key + 32 && rbw_watch_get(p, f, &pad); f++) rbn_remote(p, f, pad);
        net_pads_heard_ms[p] = heard;
    }
    for (u32 f = net_checked + 1; net_peer_check[0] && f <= key + 32 && f <= have; f++) {
        u32 h;
        if (f >= net_key0 && f - net_key0 < 1u << 20 && rbw_watch_check(f, &h)) net_peer_check[0][f - net_key0] = h ? h : 1;
    }
}
/* (player 1's game) every frame whose pads are final, to the watchers' stream. over: the fight has ended: the last ones as they were played */
static void watch_give(u32 key, int over) {
    u32 have = rbw_host_have(), to = over ? key + 8 : rbn_confirmed();
    if (have == ~0u) return;
    if (!over && to > key + 32) to = key + 32;
    for (u32 f = have + 1; f <= to; f++) {
        RbnPad pads[RBN_PLAYERS];
        for (int p = 0; p < net_n; p++) pads[p] = rbn_get(p, f, NULL);
        rbw_host_put(f, pads);
    }
    if (over) { rbw_host_end(to); return; }
    u64 h = 0;
    u32 f = net_final_frame(key, &h);
    if (f) rbw_host_check(f, (u32)h ? (u32)h : 1);
}
/* (a watcher) player 1's game fell silent, or its fight ended where this one goes on (somebody quit): there is nothing more to
 * show. The match is ended here as the arena ends it, and the arena comes back (hle_online_delay.c: rb_online_match_now is 0). */
#define WATCH_QUIET_MS 10000.0
#define WATCH_FIRST_MS 45000.0   /* (before its first frame came: player 1's game may still be loading, as long as the players wait for each other) */
static void watch_lost(u32 key) {
    if (watch_cut || !S.in_fight) return;
    double quiet = rbw_watch_quiet_ms();
    int past = rbw_watch_past(key, 90);
    if (quiet < (rbw_watch_have() ? WATCH_QUIET_MS : WATCH_FIRST_MS) && !past) return;
    watch_cut = 1; online_arena_decided = 1;
    fprintf(stderr, "[rbw] %s at logic frame %u: this game stops watching and goes back to the arena\n",
            past ? "the players' fight ended before this one" : "nothing more came from player 1's game", key);
}
/* (a watcher, each frame) further behind than it has to be - a slow start, a pause while nothing came: 6 % faster until it is not */
static void watch_catch_up(u32 key) {
    static int on; static u32 from; static double t0;
    u32 have = rbw_watch_have(), hold = rbw_watch_hold(), hand = have > key ? have - key : 0;
    if (!on && hand > hold + 14) { on = 1; from = hand; t0 = now_ms(); }
    if (on && hand <= hold + 3) {
        on = 0;
        fprintf(stderr, "[rbw] caught up: %u frames in hand, %u before, in %.1f s\n", hand, from, (now_ms() - t0) / 1000);
    }
    if (on) { pace_excused = 1; display_tick_sooner(1.0); }
}
static void watch_fight_over(void) {
    if (net_mode != 2 || !online_match || !net_got) return;
    if (net_watching) rbw_report();
    else if (net_local == 0) watch_give(ld32(LOGIC_FRAME), 1);
}
static int net_can_run(u32 frame) {
    if (!net_watching) return rbn_can_run(frame);
    if (watch_cut) return 1;
    if (!rbw_watch_can(frame)) return 0;
    watch_feed(frame - 1);   /* (what came since the last look: this frame's pads are in the queue before it runs) */
    return 1;
}
#define rbn_can_run(frame) net_can_run(frame)   /* (from here on: a watcher's frames wait for the stream, a player's as before) */
static void net_receive(u32 key) {
    static u8 buf[2048];
    int n;
    if (net_watching) { watch_feed(key); watch_lost(key); }
    while ((n = rbl_recv(buf, sizeof buf)) > 0) {
        RbnMsg m;
        RbnHello hh;
        if (rbn_hello_parse(buf, (size_t)n, &hh)) {   /* (a game still at its set-up: it waits for our answer) */
            if (net_hello_heard(&hh) && net_local != 0 && hs_agreed && hh.seed == hs_seed) net_hello_send();
            continue;
        }
        if (net_rules_take(buf, n)) continue;
        if (net_ready_take(buf, n)) continue;
        if (net_menu_take(buf, n)) continue;
        if (net_left_take(buf, n)) continue;
        if (net_pre_take(buf, n)) continue;
        if (net_gen_take(buf, n)) continue;
        if (net_choice_take(buf, n)) continue;
        if (!rbn_parse(buf, (size_t)n, &m) || m.player == net_local || m.player >= net_n) continue;
        if (rbl_accept(m.player) < 0) continue;
        int p = m.player;
        if (net_local == 0) hs_heard_ms[p] = now_ms();   /* (Host/Join: pads count as heard: a fight's players are no quiet slots) */
        if (net_local == 0) for (int k = 1; k < net_n; k++) if (k != p) rbl_send_to(k, buf, n);   /* (the host passes it on: M7) */
        net_msgs_in++;
        lw_arrived(p, rbl_last_arrival_ms());
        pace_now.msgs[p]++; pace_now.msgs_behind[p] += m.behind; pace_peer_behind[p] = m.behind;
        net_pads_heard_ms[p] = now_ms();
        for (int k = 0; k < m.count; k++) rbn_remote(p, m.first + (u32)k, m.pads[k]);
        u32 ack = m.ack[net_local];
        if (ack > net_acked_by[p] && net_sent_at[ack & (RBN_RING - 1)] == ack) {
            double rtt = rbl_last_arrival_ms() - net_sent_ms[ack & (RBN_RING - 1)];   /* (by arrival: the link's thread) */
            if (rtt < net_rtt_min_s) net_rtt_min_s = rtt;
            net_rtt_sum += rtt; net_rtt_n++;
            net_ping_sample(&ping_hist[p], now_ms(), rtt);
            perf_fight_rtt(rtt);
            path_trip(p, rtt);
        }
        if (ack > net_acked_by[p]) net_acked_by[p] = ack;
        if (m.frame > net_heard[p]) net_heard[p] = m.frame;
        if (m.check_frame >= net_key0 && m.check_frame - net_key0 < 1u << 20 && net_peer_check[p]) {
            u32 i = m.check_frame - net_key0;
            net_peer_check[p][i] = m.check ? m.check : 1;
            ap_theirs(p, m.check_frame, net_peer_check[p][i]);
            static u32 last_arrival[RBN_PLAYERS];   /* (a player repeats its newest final frame in several messages: counted once) */
            if (m.check_frame <= net_checked && net_final[i] && m.check_frame != last_arrival[p] && !(rbn_gone_after(p) && m.check_frame > rbn_gone_after(p))) {   /* (a frame compared already passed here: at once) */
                last_arrival[p] = m.check_frame;
                net_checks++; net_cmp_seen(m.check_frame); ap_compared(m.check_frame, (u32)net_final[i] == net_peer_check[p][i]);
                if ((u32)net_final[i] == net_peer_check[p][i]) { if (m.check_frame > net_last_good) net_last_good = m.check_frame; if (m.check_frame > net_last_bad && net_alike_from <= net_last_bad) net_alike_from = m.check_frame; }
                else if (m.check_frame > net_last_bad) net_last_bad = m.check_frame;
                if ((u32)net_final[i] != net_peer_check[p][i]) {
                    if (!net_desyncs) { net_first_desync = m.check_frame; desync_first(p, m.check_frame, (u32)net_final[i], net_peer_check[p][i], key); }
                    if (net_desyncs++ < 3) {
                        fprintf(stderr, "[rb] net mode: DESYNC with player %d at logic frame %u (ours %08x, theirs %08x)\n", p + 1, m.check_frame, (u32)net_final[i],
                                net_peer_check[p][i]);
                        check_desync_show(m.check_frame);
                        if (net_desyncs == 1) { perf_net_live(); net_desync_pads(m.check_frame); in_show(m.check_frame > 16 ? m.check_frame - 16 : 0, m.check_frame + 2); in_say(0); net_desync_dump(); rb_keep_dump("a desync"); ap_window(m.check_frame, key + AP_AFTER, "the first difference and after"); }
                    }
                    if (net_resync_key && m.check_frame > net_resync_key + 30) net_desyncs_at_resync++;
                    net_resync(m.check_frame, key);
                }
                net_peer_check[p][i] = 0;
            }
        }
        /* (each side's advantage as each measures it, late alike: the difference cancels the trip) */
        net_adv_ours = (int32_t)key - (int32_t)(net_heard[p] + 1); net_adv_peer = (int32_t)m.frame - (int32_t)(m.heard[net_local] + 1);
        rbn_sync_sample(p, net_adv_ours, net_adv_peer);
    }
    /* a wrong guess these pads showed: the frames after it are not what they will be once run again,
     * so their hashes go now, before anything is compared or sent (net3: the hashes of a pass about to
     * be rolled back went out as final and were "different" at frame 88, the rollback in the same
     * step still to come). The rollback itself comes at the end of net_step. */
    u32 bad = rbn_take_mismatch();
    if (bad) {
        for (u32 f = bad; f <= key; f++) if (f - net_key0 < 1u << 20) net_final[f - net_key0] = 0;   /* (bad too: M6, net_final_frame) */
        ap_old(bad, key);
        rbn_put_mismatch(bad);
    }
}
static void net_send(u32 key) {
    static RbnMsg m;
    static u8 buf[RBN_MSG_MAX];
    m.type = RBN_MSG_PADS; m.player = net_local; m.count = 0;
    memset(m.ack, 0, sizeof m.ack); memset(m.heard, 0, sizeof m.heard);
    u32 low = ~0u;   /* (from the oldest frame of ours any player lacks: M7) */
    for (int p = 0; p < net_n; p++) if (p != net_local) {
        if (net_acked_by[p] < low && !rbn_gone_after(p)) low = net_acked_by[p];   /* (not a gone player's: it acks no more) */
        m.ack[p] = rbn_remote_newest(p); m.heard[p] = net_heard[p];
    }
    m.first = (low == ~0u ? 0 : low) + 1;
    for (u32 f = m.first; f <= rbn_local_newest() && m.count < RBN_MAX_PADS; f++) rbn_local_get(f, &m.pads[m.count++]);
    m.frame = key; m.behind = pace_behind;
    u64 h = 0;
    m.check_frame = net_final_frame(key, &h); m.check = (u32)h;
    size_t len = rbn_build(buf, sizeof buf, &m);
    if (len) { rbl_send(buf, (int)len); net_msgs_out++; net_bytes_s += (long long)len; net_msgs_s++; if ((long long)len > net_bytes_max_s) net_bytes_max_s = (long long)len; }
}
/* SSBU_RB_EARLY_SEND (default 1; 0 = as 0.5.3): this game's pad goes out at the frame's first read of it, not at the next safe
 * point. The main loop runs: safe point K, the pads read for logic frame K (~1 ms in), the frame's work, the wait for the
 * display, the GPU's commands, safe point K + 1 - and only there, after its save, was the pad read in frame K queued for
 * K + 1 + delay and sent. Every pad left this PC a frame late (the wait and the save: ~15-20 ms), which the other game
 * paid as a frame more of rollback on every wrong guess (field logs of 0.5.x: at a 40 ms round trip and delay 2 the
 * rollbacks were 3-4 frames deep where the trip asks for 0-1). Now the first read of this game's own pad in a real pass of
 * logic frame K (the main thread, the frame after safe point K) fixes it for K + 1 + delay - rbn_local, as the safe point
 * would, so both games hold the same value - and sends it at once; the safe point K + 1 then finds it queued and sends
 * nothing more for it (its acks go with the next one). Live controllers: the first read's value, not the frame's last
 * (a few ms earlier). Nothing else changes: the queue, the guesses, the frame advantage (each message says the frame its
 * sender runs, K here), the time sync, the handshake. =2: both sends (the early one and the safe point's). */
static int early_on = -1;
static u32 early_key;                    /* (the logic frame whose first read sent its pad; 0: none this fight) */
static long long early_sends, early_skipped;
static int early_send_on(void) {
    if (early_on < 0) { const char *e = getenv("SSBU_RB_EARLY_SEND"); early_on = e && *e ? atoi(e) : 1; if (early_on < 0 || early_on > 2) early_on = 1; }
    return early_on;
}
static void net_early_send(u32 key) {
    if (net_watching || !early_send_on() || !S.in_fight || !net_armed || !net_got || net_done || rb_catchup || net_resync_pending) return;
    if (GetCurrentThreadId() != S.thread || key != pr_sp_lf || key == early_key || key < net_key0) return;
    early_key = key;
    rbn_local(key + 1, net_live == 1 ? net_live_pad : net_pad(net_local, key + 1));
    u32 nw = rbn_local_newest();
    if (net_sent_at[nw & (RBN_RING - 1)] != nw) { net_sent_at[nw & (RBN_RING - 1)] = nw; net_sent_ms[nw & (RBN_RING - 1)] = now_ms(); }
    net_send(key);
    early_sends++;
}
/* ---- SSBU_RB_STDBENCH: THE STANDARD ROLLBACK BENCH (test only; SSBU Arena's rb_bench.c, round 12, ported) --------------
 * SSBU_RB_STDBENCH=<warm>,<measured>,<stages>, with SSBU_RB=1, the loop mode (SSBU_RB_NET=loop,<delay>,<lag>,<lag>,0,<frames>)
 * and SSBU_DEBUG_MATCH_LIST (one stage per line, Mario against a CPU Fox): tools/dev/rb_bench.py sets it all up. Nothing in
 * this block runs without SSBU_RB_STDBENCH: the hooks it adds (kernel.c kernel_pace_hook, the walk-off in net_pad, the
 * schedule by fight frame) are all behind it.
 * One process, no hands on the menus (an input sequence presses through them; the marks rbb_fight<n> say each fight began).
 * The rollbacks are a pure function of the fight's frame: player 2's pads (net_pad, the loop bot) and when each gets here
 * (net_arrival, a fixed lag) are drawn from the logic frame counted from the fight's start, so every run and every stage has
 * the same schedule. In every fight:
 *   - real frames 1..warm: warm-up, nothing counted;
 *   - the next <measured> real frames: the segment. A TICK is the guest main thread's work from the end of one wait for
 *     the display (ipc_vi.c's buffer queue: from its first "no free buffer" to the next buffer handed out - the game
 *     asks again and again meanwhile, bn_pace) to the start of the next, outside catch-ups:
 *     the real pass with what its safe point did (the save, the load, the frames run again). A catch-up's last frame waits
 *     for the next refresh (rb_vi_catchup: it is shown there): that wait is idle and left out ("lastwait"). At the end ONE
 *     line "BENCH <n> <stage>": the rollback ticks' median / p99 / share over 16.7 ms, the normal ticks' (no rollback), and
 *     the rollback ticks' parts (real pass, save, load, first frame run again, the others, the fight hash), the saves' and
 *     loads' own parts (hle_rb_state.c), the k counts;
 *   - then one stock left for both fighters and player 1 walks off the stage: the match ends, the sequence goes through the
 *     results to the next match;
 *   - after <stages> segments: "BENCH SUMMARY" (the mean of the stages' medians) and the game exits by itself.
 * SSBU_RB_STDBENCH_TICKS=<prefix>: every tick of each segment to <prefix>_<n>_<stage>.txt. */
static int bn_warm, bn_meas, bn_n, bn_done, bn_state;
static long long bn_fight = -1, bn_real;
static double bn_t_end, bn_acc, bn_w0, bn_pw_last;
static int bn_sp, bn_wkind;
static double bn_save, bn_load, bn_rr1, bn_rrn, bn_hash; static int bn_k, bn_nrb;
typedef struct { float work, save, load, rr1, rrn, hash, pwlast; unsigned char k, nrb; } BnTick;
static BnTick *bn_t; static int bn_nt, bn_cap;
static long long bn_waits[3], bn_rounds, bn_rounds0; static double bn_wait_ms[3];
static struct { double sp[4], lp[6]; long long sc, lc, rb, depth[16], waits[3]; double wait_ms[3]; } bn0;
static double bn_rb_med[16], bn_norm_med[16]; static char bn_name[16][48];
static void bn_pace(int phase);
static long long gc_n[2], gc_skipped; static double gc_ms[2];   /* (the Lua collector's counts: rb_gc_step, below) */
static double bn_gc0[2]; static long long bn_gcn0, bn_gcs0; static double bn_seg_t0;
static double gc_frame_ms; static volatile int gc_catch_tick;
/* SSBU_RB_STDBENCH_TRACE=<n> (round 6, test only): the first n rollback ticks of each segment, event by event (ms from the
 * tick's start): where a tick's time goes outside the parts the BENCH line names. */
typedef struct { double t; const char *what; unsigned key; int fast; } BnEv;
static BnEv bn_ev[96]; static int bn_nev, bn_trace = -1, bn_traced;
static void bn_mark(const char *what, unsigned key) {
    if (bn_trace < 0) { const char *e = getenv("SSBU_RB_STDBENCH_TRACE"); bn_trace = e ? atoi(e) : 0; }
    if (bn_trace <= 0 || bn_on_ <= 0 || bn_state != 1) return;
    if (bn_nev < 96) bn_ev[bn_nev++] = (BnEv){now_ms(), what, key, (int)rb_fast};
}
static void bn_trace_close(int k) {
    if (bn_trace > 0 && k > 0 && bn_traced < bn_trace && bn_nev) {
        char line[4000]; int at = 0; double t0 = bn_ev[0].t;
        for (int i = 0; i < bn_nev && at < 3800; i++) at += snprintf(line + at, sizeof line - at, " | %.2f %s %u f%d", bn_ev[i].t - t0, bn_ev[i].what, bn_ev[i].key, bn_ev[i].fast);
        fprintf(stderr, "[rb] BENCH TRACE %d (k %d)%s\n", bn_traced, k, line);
        bn_traced++;
    }
    bn_nev = 0;
}
static int bn_on(void) {
    if (bn_on_ < 0) {
        const char *e = getenv("SSBU_RB_STDBENCH");
        bn_on_ = 0;
        if (e && *e && sscanf(e, "%d,%d,%d", &bn_warm, &bn_meas, &bn_n) == 3 && bn_meas > 0 && bn_n > 0) {
            bn_on_ = 1;
            if (bn_n > 16) bn_n = 16;
            bn_cap = bn_meas * 2 + 64;
            bn_t = calloc((size_t)bn_cap, sizeof *bn_t);
            extern void (*kernel_pace_hook)(int phase);
            kernel_pace_hook = bn_pace;
            fprintf(stderr, "[rb] BENCH on: warm-up %d real frames, segment %d real frames, %d stages\n", bn_warm, bn_meas, bn_n);
            printf("[bench] on: warm-up %d, segment %d real frames, %d stages\n", bn_warm, bn_meas, bn_n); fflush(stdout);
        }
    }
    return bn_on_;
}
/* the stage of the n-th line (1-based) of SSBU_DEBUG_MATCH_LIST */
static void bn_stage_name(int n, char *out, size_t size) {
    snprintf(out, size, "stage%d", n);
    const char *l = getenv("SSBU_DEBUG_MATCH_LIST"); FILE *f = l ? fopen(l, "r") : NULL; char line[512]; int i = 0;
    while (f && fgets(line, sizeof line, f)) {
        if (line[0] == '#' || line[0] == '\n' || line[0] == '\r') continue;
        if (++i != n) continue;
        char *s = strstr(line, "stage=");
        if (s) { s += 6; size_t k = strcspn(s, ",\r\n"); snprintf(out, size, "%.*s", (int)(k < 47 ? k : 47), s); }
        break;
    }
    if (f) fclose(f);
}
/* ipc_vi.c's buffer queue: no free buffer for the game (2: its wait for the display begins, unless it is under way), a
 * buffer handed out (3: the wait is over). Between the two the guest main thread asks again and again (it waits on the
 * queue's buffer event, which stays signalled: thousands of rounds a frame, counted as "pacing waits"): idle time. Only
 * the guest main thread's calls count (S.thread). Phases 0 and 1 below are that wait's start and end. */
static void bn_tick_close(void);
static int bn_waiting;
static void bn_pace(int phase) {
    if (GetCurrentThreadId() != S.thread) return;
    if (phase == 2) { bn_rounds++; if (bn_waiting) return; bn_waiting = 1; phase = 0; }
    else if (phase == 3) { if (!bn_waiting) return; bn_waiting = 0; phase = 1; }
    else return;
    double now = now_ms();
    if (phase == 0) {
        bn_wkind = rb_fast <= 0 ? 0 : rb_fast == 1 ? 1 : 2;
        bn_w0 = now;
        bn_mark("wait", 0);
        if (bn_wkind == 0) {
            if (bn_t_end > 0) bn_acc += now - bn_t_end;
            if (bn_sp) bn_tick_close();
            bn_t_end = 0;
        }
        return;
    }
    double w = now - bn_w0;
    bn_mark("waitend", 0);
    bn_waits[bn_wkind]++; bn_wait_ms[bn_wkind] += w;
    if (bn_wkind == 0) bn_t_end = now;
    else if (bn_wkind == 1) bn_pw_last += w;
}
static void bn_tick_close(void) {
    if (bn_state == 1 && bn_fight == S.fights && bn_nt < bn_cap) {
        BnTick *t = &bn_t[bn_nt++];
        double rr1 = bn_rr1, rrn = bn_rrn;
        if (bn_k >= 2) rrn -= bn_pw_last; else rr1 -= bn_pw_last;   /* (the last frame's wait for the refresh: idle) */
        t->work = (float)(bn_acc - bn_pw_last); t->save = (float)bn_save; t->load = (float)bn_load; t->rr1 = (float)rr1; t->rrn = (float)rrn;
        t->hash = (float)bn_hash; t->pwlast = (float)bn_pw_last; t->k = (unsigned char)(bn_k < 255 ? bn_k : 255); t->nrb = (unsigned char)bn_nrb;
    }
    bn_trace_close(bn_k);
    bn_acc = 0; bn_sp = 0; bn_save = bn_load = bn_rr1 = bn_rrn = bn_hash = bn_pw_last = 0; bn_k = bn_nrb = 0;
}
static int bn_cmpf(const void *a, const void *b) { float x = *(const float *)a, y = *(const float *)b; return (x > y) - (x < y); }
static void bn_dist(int want_rb, double *med, double *p99, double *over, double *mean, int *n) {
    float *w = malloc((size_t)(bn_nt + 1) * sizeof *w); int m = 0; double s = 0, o = 0;
    for (int j = 0; w && j < bn_nt; j++) if ((bn_t[j].k > 0) == want_rb) { w[m++] = bn_t[j].work; s += bn_t[j].work; o += bn_t[j].work > 1000.0 / 60.0; }
    *n = m; *med = *p99 = *over = *mean = 0;
    if (m) { qsort(w, (size_t)m, sizeof *w, bn_cmpf); *med = w[m / 2]; *p99 = w[m * 99 / 100]; *over = 100.0 * o / m; *mean = s / m; }
    free(w);
}
static void bn_snap(void) {
    bn_gc0[0] = gc_ms[0]; bn_gc0[1] = gc_ms[1]; bn_gcn0 = gc_n[0]; bn_gcs0 = gc_skipped; bn_seg_t0 = now_ms();
    memcpy(bn0.sp, rb_save_parts, sizeof bn0.sp); memcpy(bn0.lp, rb_load_parts, sizeof bn0.lp); bn0.sc = rb_save_count; bn0.lc = rb_load_count;
    bn_rounds0 = bn_rounds;
    bn0.rb = net_rollbacks; memcpy(bn0.depth, net_depth, sizeof bn0.depth); memcpy(bn0.waits, bn_waits, sizeof bn0.waits); memcpy(bn0.wait_ms, bn_wait_ms, sizeof bn0.wait_ms);
}
static DWORD WINAPI bn_exit(LPVOID unused) { (void)unused; Sleep(300); fflush(NULL); ExitProcess(0); return 0; }
static void bn_segment_end(u32 key) {
    double med, p99, over, mean, nmed, np99, nover, nmean; int n, nn;
    bn_dist(1, &med, &p99, &over, &mean, &n);
    bn_dist(0, &nmed, &np99, &nover, &nmean, &nn);
    /* (round 6: the normal ticks apart by whether they hold a save - one in two does while pads are guessed, so their one
     * median sits between the two kinds and moves with their shares, not with the game's speed; and every tick's mean) */
    double ns_med = 0, sv_med = 0, all_mean = 0; int ns_n = 0, sv_n = 0;
    {   float *w = malloc((size_t)(bn_nt + 1) * sizeof *w);
        for (int pass = 0; w && pass < 2; pass++) {
            int m = 0;
            for (int j = 0; j < bn_nt; j++) if (!bn_t[j].k && (bn_t[j].save > 0) == pass) w[m++] = bn_t[j].work;
            if (m) qsort(w, (size_t)m, sizeof *w, bn_cmpf);
            if (pass) { sv_n = m; sv_med = m ? w[m / 2] : 0; } else { ns_n = m; ns_med = m ? w[m / 2] : 0; }
        }
        free(w);
        for (int j = 0; j < bn_nt; j++) all_mean += bn_t[j].work;
        if (bn_nt) all_mean /= bn_nt;
    }
    double pr[7] = {0}; long long kc[5] = {0};   /* real, save, load, first, others, hash, lastwait: means over the rollback ticks */
    long long rrn_frames = 0;
    for (int j = 0; j < bn_nt; j++) {
        const BnTick *t = &bn_t[j];
        if (!t->k) continue;
        pr[0] += t->work - t->save - t->load - t->rr1 - t->rrn; pr[1] += t->save; pr[2] += t->load; pr[3] += t->rr1; pr[4] += t->rrn; pr[5] += t->hash; pr[6] += t->pwlast;
        kc[t->k < 4 ? t->k : 4]++;
        if (t->k > t->nrb) rrn_frames += t->k - t->nrb;
    }
    double nr = n ? n : 1;
    double sc = (double)(rb_save_count - bn0.sc), lc = (double)(rb_load_count - bn0.lc);
    double sp[4], lp[6];
    for (int i = 0; i < 4; i++) sp[i] = sc > 0 ? (rb_save_parts[i] - bn0.sp[i]) / sc : 0;
    for (int i = 0; i < 6; i++) lp[i] = lc > 0 ? (rb_load_parts[i] - bn0.lp[i]) / lc : 0;
    long long rb = net_rollbacks - bn0.rb, d[16]; for (int i = 0; i < 16; i++) d[i] = net_depth[i] - bn0.depth[i];
    int s = bn_done; bn_stage_name(s + 1, bn_name[s], sizeof bn_name[s]);
    bn_rb_med[s] = med; bn_norm_med[s] = nmed;
    char line[2400];
    if (rb_prof_bench()) rb_prof_report("in the segment");
    snprintf(line, sizeof line, "BENCH %d %s | logic frames to %u | rbmed %.2f p99 %.2f over %.2f mean %.2f n %d | norm %.2f p99 %.2f over %.2f n %d | "
             "parts (ms per rollback tick) real %.3f save %.3f load %.3f first %.3f others %.3f (%.3f a frame) hash %.3f lastwait %.3f | "
             "rollbacks %lld (depth 1 %lld, 2 %lld, 3 %lld, 4+ %lld; ticks k1 %lld k2 %lld k3 %lld k4+ %lld) | "
             "saves %.0f: park %.3f gpu %.3f memory %.3f all %.3f | loads %.0f: hold %.3f stacks %.3f gpu %.3f memory %.3f host %.3f all %.3f | "
             "pacing waits %lld (%.1f ms; the buffer asked for %lld times), in last re-run frames %lld (%.1f ms), in other re-run frames %lld (%.1f ms)",
             s + 1, bn_name[s], key, med, p99, over, mean, n, nmed, np99, nover, nn,
             pr[0] / nr, pr[1] / nr, pr[2] / nr, pr[3] / nr, pr[4] / nr, rrn_frames ? pr[4] / (double)rrn_frames : 0.0, pr[5] / nr, pr[6] / nr,
             rb, d[1], d[2], d[3], rb - d[1] - d[2] - d[3], kc[1], kc[2], kc[3], kc[4],
             sc, sp[0], sp[1], sp[2], sp[3], lc, lp[0], lp[1], lp[2], lp[3], lp[4], lp[5],
             bn_waits[0] - bn0.waits[0], bn_wait_ms[0] - bn0.wait_ms[0], bn_rounds - bn_rounds0, bn_waits[1] - bn0.waits[1], bn_wait_ms[1] - bn0.wait_ms[1],
             bn_waits[2] - bn0.waits[2], bn_wait_ms[2] - bn0.wait_ms[2]);
    {   size_t at = strlen(line);
        snprintf(line + at, sizeof line - at, " | normal ticks apart: nosave %.2f n %d withsave %.2f n %d; every tick allmean %.3f n %d; "
                 "segment wall %.2f s for %d real frames (%.2f a second); "
                 "Lua collector in real frames %.3f ms a tick (%lld steps, %lld left out), in frames run again %.1f ms in all",
                 ns_med, ns_n, sv_med, sv_n, all_mean, bn_nt, (now_ms() - bn_seg_t0) / 1000.0, bn_meas, bn_meas * 1000.0 / (now_ms() - bn_seg_t0), bn_nt ? (gc_ms[0] - bn_gc0[0]) / bn_nt : 0.0, gc_n[0] - bn_gcn0, gc_skipped - bn_gcs0, gc_ms[1] - bn_gc0[1]); }
    fprintf(stderr, "[rb] %s\n", line); printf("[bench] %s\n", line); fflush(stdout);
    {   const char *e = getenv("SSBU_RB_STDBENCH_TICKS"); FILE *tf; char fn[600];   /* "<tick> <work> <k> <save> <load> <first> <others> <hash> <lastwait>" */
        if (e && *e) {
            snprintf(fn, sizeof fn, "%s_%d_%s.txt", e, s + 1, bn_name[s]);
            if ((tf = fopen(fn, "w"))) {
                for (int j = 0; j < bn_nt; j++)
                    fprintf(tf, "%d %.3f %d %.3f %.3f %.3f %.3f %.3f %.3f\n", j, bn_t[j].work, bn_t[j].k, bn_t[j].save, bn_t[j].load, bn_t[j].rr1, bn_t[j].rrn, bn_t[j].hash, bn_t[j].pwlast);
                fclose(tf);
            }
        }
    }
    bn_done++;
    if (bn_done >= bn_n) {
        double a = 0, b = 0; char lst[600]; int at = 0; lst[0] = 0;
        for (int k = 0; k < bn_done; k++) { a += bn_rb_med[k]; b += bn_norm_med[k]; at += snprintf(lst + at, sizeof lst - at > 0 ? sizeof lst - at : 0, "%s%s %.2f", k ? ", " : "", bn_name[k], bn_rb_med[k]); }
        snprintf(line, sizeof line, "BENCH SUMMARY %d stages: rollback tick mean of medians %.3f ms, normal %.3f ms | %s", bn_done, a / bn_done, b / bn_done, lst);
        fprintf(stderr, "[rb] %s\n", line); printf("[bench] %s\n", line); fflush(NULL);
        CloseHandle(CreateThread(NULL, 0, bn_exit, NULL, 0, NULL));
    }
}
/* one stock left for both fighters (FighterInformation record + 0xd8, as Arena's debug_mode.c): the walk-off ends the match */
static void bn_last_stock(void) {
    static u64 inst = 1;
    if (inst == 1) inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
    u64 mgr = inst ? ld64(inst) : 0, impl = mgr ? ld64(mgr) : 0;
    for (int id = 0; impl && id < 2; id++) {
        u64 entry = ld64(impl + 0x20 + 8ull * (u64)id), rec = entry ? ld64(entry + 0xf0 + 8) : 0;
        if (rec && ld32(rec + 0xd8) > 1 && ld32(rec + 0xd8) < 100) st32(rec + 0xd8, 1);
    }
}
static void bn_fight_start(void) {
    if (!bn_on()) return;
    char m[32]; snprintf(m, sizeof m, "rbb_fight%lld", S.fights); input_seq_mark(m);
    bn_fight = S.fights; bn_state = bn_done < bn_n ? 0 : 3; bn_real = 0; bn_walk_from = -1; bn_nt = 0;
    bn_acc = 0; bn_t_end = 0; bn_sp = 0; bn_save = bn_load = bn_rr1 = bn_rrn = bn_hash = bn_pw_last = 0; bn_k = bn_nrb = 0;
    fprintf(stderr, "[rb] BENCH: fight %lld begins (stage %d of %d)\n", S.fights, bn_done + 1, bn_n);
}
/* net_step, at a real pass's safe point (frame `key`), before its save */
static void bn_real_point(u32 key) {
    if (!bn_on() || bn_fight != S.fights) return;
    bn_sp = 1; bn_real++;
    if (bn_state == 0 && bn_real > bn_warm) { bn_state = 1; bn_nt = 0; bn_snap(); if (rb_prof_bench()) rb_prof_reset(); fprintf(stderr, "[rb] BENCH segment %d starts at logic frame %u\n", bn_done + 1, key); }
    else if (bn_state == 1 && bn_real > (long long)bn_warm + bn_meas) { bn_state = 2; bn_segment_end(key - 1); bn_walk_from = (long long)(key - net_key0) + 10; }
    if (bn_state == 2) bn_last_stock();   /* (again each frame: a load may bring the old count back) */
}
/* catch_done: a catch-up ended in this tick (its load's and frames' times: catch_at) */
static void bn_catch(void) {
    if (bn_on_ <= 0 || bn_fight != S.fights) return;
    bn_nrb++; bn_k += catch_depth;
    if (catch_n >= 1) { bn_rr1 += catch_at[1] - catch_at[0]; bn_rrn += catch_at[catch_n] - catch_at[1]; }
}

/* ---- THREAD PLACEMENT (SSBU Arena's PIN, e5c915e, and COPYCCX, 6cecfbe) ------------------------------------------------
 * Windows moves the guest main thread between cores (and, on a Ryzen with two L3 caches, between them): each move loses
 * its caches. During a rollback fight: the main thread alone on one physical core (its SMT sibling left free), every
 * other thread of the game on the other cores, and the rollback's copy threads on the other L3 cache when the processor
 * has one (else with the others). Given back when the fight is over. Never with fewer than 4 cores.
 * OFF BY DEFAULT: SSBU_RB_PIN=1 turns it on, SSBU_RB_PIN=<main>,<copies>,<others> gives the masks (hex). Applied to the
 * threads the process has at the fight's start and again every 10 s (threads made since).
 * Measured on the bench (Ryzen 5 3600, 16/11): as written it is WORSE - Battlefield 45.0 ms against 34.8 (saves 11.3 ms
 * against 8.5, loads 7.4 against 6.0, the normal tick 5.5 against 4.5), and in the next games a guest thread (24, the
 * busy one at sdk+0x338930) no longer parked for the saves ("hold: 24 of 25 threads parked"), so no state was saved.
 * It places EVERY thread of the process (the GPU's, the driver's, audio, the window) and the copy threads on the other
 * L3 for the saves too; Arena places only its copy helpers, the task workers and the render threads, and moves the
 * copies to the other L3 only for loads. To be redone that way before it is tried again. */
#ifdef _WIN32
#include <tlhelp32.h>
#endif
void rb_copy_threads_mask(u64 mask);   /* (hle_rb_state.c) */
static int pin_on; static u64 pin_m[3]; static DWORD pin_main;
#ifndef _WIN32
/* (Linux: /proc task enumeration and affinity are not wired to the placement yet; PIN is off by
 * default. The copy threads still get their mask, which the Linux layer ignores.) */
static int pin_topology(u64 m[3]) { (void)m; return 0; }
static void pin_apply(u64 mm, u64 mc, u64 mo) { (void)mm; (void)mo; rb_copy_threads_mask(mc); }
#else
static int pin_topology(u64 m[3]) {
    DWORD len = 0;
    GetLogicalProcessorInformationEx(RelationAll, NULL, &len);
    u8 *buf = malloc(len);
    if (!buf || !GetLogicalProcessorInformationEx(RelationAll, (PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX)buf, &len)) { free(buf); return 0; }
    u64 core[64], l3 = 0, all = 0; int nc = 0;
    for (u8 *p = buf; p < buf + len; p += ((PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX)p)->Size) {
        PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX x = (PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX)p;
        if (x->Relationship == RelationProcessorCore && nc < 64 && x->Processor.GroupMask[0].Group == 0) core[nc++] = x->Processor.GroupMask[0].Mask;
        else if (x->Relationship == RelationCache && x->Cache.Level == 3 && !l3 && x->Cache.GroupMask.Group == 0) l3 = x->Cache.GroupMask.Mask;
    }
    free(buf);
    DWORD_PTR pa = 0, sa = 0;
    GetProcessAffinityMask(GetCurrentProcess(), &pa, &sa);
    if (nc < 4) return 0;
    for (int i = 0; i < nc; i++) all |= core[i];
    if (!l3) l3 = all;
    if ((all & pa) != all) return 0;   /* (the process is already limited to some processors: left alone) */
    int in = 0, last = -1;
    for (int i = 0; i < nc; i++) if ((core[i] & l3) == core[i]) { in++; last = i; }
    if (in < 3) return 0;
    m[0] = core[last] & (~core[last] + 1);              /* main: one logical processor of the first L3's last core */
    m[2] = all & ~core[last];                           /* the others: every other core */
    m[1] = (all & ~l3) ? (all & ~l3) : m[2];            /* the copy threads: the other L3 cache */
    return 1;
}
static void pin_apply(u64 mm, u64 mc, u64 mo) {
    DWORD pid = GetCurrentProcessId();
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap != INVALID_HANDLE_VALUE) {
        THREADENTRY32 te; te.dwSize = sizeof te;
        for (BOOL ok = Thread32First(snap, &te); ok; ok = Thread32Next(snap, &te)) {
            if (te.th32OwnerProcessID != pid) continue;
            HANDLE h = OpenThread(THREAD_SET_INFORMATION | THREAD_QUERY_INFORMATION, FALSE, te.th32ThreadID);
            if (!h) continue;
            SetThreadAffinityMask(h, (DWORD_PTR)(te.th32ThreadID == pin_main ? mm : mo));
            CloseHandle(h);
        }
        CloseHandle(snap);
    }
    rb_copy_threads_mask(mc);
}
#endif   /* _WIN32 */

static void rb_pin(int on) {
    if (on) {
        const char *e = getenv("SSBU_RB_PIN");
        if (!e || !*e || (e[0] == '0' && !e[1])) return;   /* (OFF unless asked for: see the note above) */
        if (!pin_on) {
            if (e[0] == '1' && !e[1]) { if (!pin_topology(pin_m)) return; }
            else if (sscanf(e, "%llx,%llx,%llx", &pin_m[0], &pin_m[1], &pin_m[2]) != 3) return;
            fprintf(stderr, "[rb] threads placed for the fight: main %llx, copy threads %llx, others %llx\n", pin_m[0], pin_m[1], pin_m[2]);
        }
        pin_main = GetCurrentThreadId();
        pin_apply(pin_m[0], pin_m[1], pin_m[2]);
        pin_on = 1;
    } else if (pin_on) {
        DWORD_PTR pa = 0, sa = 0;
        GetProcessAffinityMask(GetCurrentProcess(), &pa, &sa);
        pin_on = 0;
        pin_apply(pa, 0, pa);
    }
}

static void net_rollback(Cpu *c, u64 frame, u32 key, u32 m);
static u32 we_sp_key; static int we_sp_ok;   /* (the last real safe point's logic frame: rb_wait_point) */
/* ---- (2026-11-20) the barrier before an irreversible event (SSBU_RB_IO_BARRIER, default on; =0: off) ----------------
 * A load is refused across a guest thread made or ended (the number of threads, "a guest thread was made since the
 * save") and across a game file closed that was open at the save (hle_fs.c; read-only RomFS files are put back by the
 * load instead: SSBU_RB_FS_ROM). Such an event can come in the middle of a fight: 30 s before a timed match's end the
 * game loads resources (rom:/data.arc opened and closed five times) and makes a loader thread. Every state before it
 * then became unloadable, a wrong guess for a frame just before it found no state ("ROLLBACK IMPOSSIBLE"), and the games
 * stayed apart (a Local Wireless room, 2:30, desynced at logic frame ~7208 in every run, 2026-11-19). So the event waits
 * until no rollback can ever need to cross it: until every other player's pads up to the frame after this one are real
 * and no wrong guess is pending. Then any later wrong guess is at a frame past it, and the state it loads was saved
 * after it.
 * - The event on another guest thread (the resource loader's, the usual case): that thread asks (rb_io_enter) and waits,
 *   parking for any savestate hold as a kernel wait does; the main thread, at its next normal safe point, once this
 *   game's pads for the frames ahead went out (rb_io_gate: with input delay 1 the other game's next pad comes only after
 *   its own went out), waits for the pads - receiving and sending as the wait for pads does - then lets the asking threads
 *   go and holds until they are past their event (rb_io_leave). The event so happens while the main thread stands at a
 *   safe point whose next frame's pads are real, and a state is saved at the next one. A wrong guess found while waiting
 *   is rolled back first (at the end of that net_step); the load puts the asking thread back where it was at the state's
 *   save, before its request.
 * - In a catch-up (frames run again after a rollback): the threads wait for its end, the first normal safe point.
 * - The event on the main thread itself (mid-frame): it waits there, receiving pads, for the frame after the last safe
 *   point's; a wrong guess pending then cannot be rolled back before it (counted as unguarded, said); a state is saved at
 *   the next safe point.
 * Waits are bounded (SSBU_RB_IO_BARRIER_MS, 1000: the main thread's whole wait, pads and hold, at most that + 100 ms). An
 * asking thread goes on unguarded - counted and said - when the main thread is neither at a safe point nor waiting for
 * the network for 500 ms (it may wait on the asking thread), or after twice the bound; a player silent for 500 ms is not
 * waited for (they may have left: counted, said); nothing waits once the fight is over.
 * Delaying a resource load by a frame or two is what a slower drive does too: the fight does not depend on its timing. */
extern int (*kernel_rb_io_enter)(void *kthread, const char *what);   /* (kernel.c's; kernel.c and hle_fs.c call them: set while a networked fight runs) */
extern void (*kernel_rb_io_leave)(int token);
void kernel_rb_nap(void *kthread, u32 ms);   /* (kernel.c) */
static volatile LONG io_want, io_inside, io_open, io_gen;   /* (asking, let in and not past their event yet, the window, loads seen) */
static SRWLOCK io_lock = SRWLOCK_INIT;
static int io_on = -1; static double io_max_ms = 1000;
static volatile LONG64 io_req, io_t_timeouts;
static long long io_granted, io_m_timeouts, io_inline, io_unguarded, io_sp_waits;
static int io_force_save;   /* (a state is saved at this safe point, after the event: the older ones cannot be loaded across it) */
static double io_wait_sum, io_wait_max;   /* (the main thread's time held for them: at safe points and inline) */
/* (2026-12-24) A WRONG GUESS THAT NO STATE CAN TAKE BACK ANY MORE is given up at once (SSBU_RB_GIVE_UP, default 1; 0: tried on, as before).
 * An event that went on with a guess outstanding (said above as "unguarded") leaves every state before it refused for good: a guest
 * thread made or ended, a game file closed. The guess stayed pending and was tried at every frame, 4 loads each, while only one frame in 9
 * was saved, until the last state from before it had left the ring: some 180 frames without a rollback, and every other wrong guess
 * of that time was lost with it (four times in three matches with Final Smash movies). Now it is dropped as soon as the states
 * that would be tried are all refused for good (rb_ring_never: never for a thread in a job or a hold that failed, which pass),
 * its later frames are rolled back from the first state after the event, and saves and rollbacks go on. What stays are
 * the frames up to the event: they ran on the wrong pads. Their hashes stay too, so a difference is found and said. */
static int io_give_up = -1;
static volatile LONG64 io_row;   /* (events gone on unguarded, whatever the reason: the fight's row) */
static int give_up_on(void) { if (io_give_up < 0) { const char *e = getenv("SSBU_RB_GIVE_UP"); io_give_up = !(e && *e == '0'); } return io_give_up; }
static int io_enabled(void) {
    if (io_on < 0) {
        const char *e = getenv("SSBU_RB_IO_BARRIER"), *m = getenv("SSBU_RB_IO_BARRIER_MS");
        io_on = !(e && *e == '0');
        if (m && atof(m) > 0) io_max_ms = atof(m);
        fprintf(stderr, "[rb] io barrier: %s (SSBU_RB_IO_BARRIER%s), waits bounded at %.0f ms\n", io_on ? "on" : "off", io_on ? "=0 turns it off" : "=0", io_max_ms);
    }
    return io_on;
}
/* (2026-11-21, the owner's review of #498) The main thread's heartbeat, io_main_ms: its fight safe points and every wait of
 * its own for the network (the wait for pads, the barrier's) - a main thread waiting for late pads is not a main thread
 * blocked on the asking thread. io_live: a networked fight's safe points run (cleared by the first frame outside one: the
 * fight is over, savestates). */
static volatile double io_main_ms;
static volatile LONG io_live;
static volatile LONG64 io_t_busy, io_t_over;
static long long io_silent;
static volatile LONG64 io_t_mainwait;   /* (let go while the main thread waited in the kernel, its next frame's pads real) */
double kernel_rb_main_wait_ms(void);   /* (kernel.c) */
static void io_beat(void) { io_main_ms = now_ms(); }
static int io_fighting(void) { return io_live && net_mode == 2 && S.in_fight; }
static void io_note_wait(double ms) { io_wait_sum += ms; if (ms > io_wait_max) io_wait_max = ms; }
/* (every other player still in the fight: a gone one's pads are all decided) */
static u32 io_remote_low(void) {
    u32 low = ~0u;
    for (int p = 0; p < net_n; p++) {
        if (p == net_local || rbn_gone_after(p)) continue;
        if (rbn_remote_newest(p) < low) low = rbn_remote_newest(p);
    }
    return low;
}
/* (the main thread: every other player's pads real through `upto`, and no wrong guess pending at or before it) */
static int io_confirmed(u32 upto) {
    u32 mm = rbn_peek_mismatch();
    return !(mm && mm <= upto) && io_remote_low() >= upto;
}
/* (review: a player who left was waited for, the bound each time, by every event until the 8 s that mark them gone. A
 * player still in the fight but heard from no more for 500 ms - pads come every frame - is not waited for: the event goes
 * on unguarded at once, counted and said) */
static int io_peer_silent(void) {
    double now = now_ms();
    for (int p = 0; p < net_n && p < RBN_PLAYERS; p++)
        if (p != net_local && !rbn_gone_after(p) && net_pads_heard_ms[p] > 0 && now - net_pads_heard_ms[p] > 500) return 1;
    return 0;
}
static void io_said_silent(u32 key, const char *who) {
    io_silent++;
    if (io_silent <= 5) fprintf(stderr, "[rb] io barrier: logic frame %u: %s: another player silent for 500 ms: the event goes on unguarded, not waited for\n", key, who);
}
static int rb_io_enter(void *kthread, const char *what) {
    if (!io_on || !io_fighting()) return 0;
    InterlockedIncrement64(&io_req);
    if (GetCurrentThreadId() == S.thread) {   /* the main thread itself, mid-frame */
        u32 sp = we_sp_key;
        double t0 = now_ms(), last = t0;
        io_inline++;
        if (rb_fast <= 0 && io_peer_silent()) io_said_silent(sp, what);
        else if (rb_fast <= 0)
            while (!io_confirmed(sp + 1) && now_ms() - t0 < io_max_ms) {
                u32 mm = rbn_peek_mismatch();
                if (mm && mm <= sp + 1) break;   /* (a wrong guess: its rollback cannot run mid-frame) */
                if (io_peer_silent()) { io_said_silent(sp, what); break; }
                Sleep(1);
                net_receive(sp);
                if (now_ms() - last > 16) { net_send(sp); last = now_ms(); }
            }
        double w = now_ms() - t0; io_note_wait(w);
        if (!io_confirmed(sp + 1)) {
            io_unguarded++; InterlockedIncrement64(&io_row);
            if (io_unguarded <= 5) fprintf(stderr, "[rb] io barrier: %s by the main thread at logic frame %u%s: %s after %.1f ms: unguarded\n", what, ld32(LOGIC_FRAME),
                                           rb_fast > 0 ? " (a catch-up)" : "", rbn_peek_mismatch() ? "a wrong guess pending" : "pads still guessed", w);
        }
        /* (review: a state saved at the next safe point, after the event, as for another thread's) */
        if (rb_fast <= 0 || give_up_on()) io_force_save = 1;   /* (in a catch-up too: the state after it is the one a later rollback needs) */
        return 0;
    }
    AcquireSRWLockExclusive(&io_lock); io_want++; LONG gen = io_gen; ReleaseSRWLockExclusive(&io_lock);
    double t0 = now_ms();
    for (;;) {
        AcquireSRWLockExclusive(&io_lock);
        if (gen != io_gen) { gen = io_gen; io_want++; }   /* (a load reset the counts and kept this thread here: asked again) */
        if (io_open) { io_want--; io_inside++; ReleaseSRWLockExclusive(&io_lock); return 2; }   /* (let in: rb_io_leave once past it) */
        double now = now_ms();
        /* (the fight over; the main thread neither at a safe point nor waiting for the network for 500 ms: it may wait on
         * this thread; the bound - twice the main thread's, which decides first while it beats) */
        /* (the main thread in a kernel wait for 50 ms, mid-frame - a frame waits on the display for less - and no safe point
         * since: it waits on this thread, or something this thread holds (a fight run, 2026-11-21: 497 ms, the bound of the
         * heartbeat). It does nothing meanwhile, so the pads it got are what an inline event would see: through the frame
         * after its last safe point real and no wrong guess pending, the event goes on guarded, a state saved at the next
         * safe point; else unguarded, counted) */
        static int mw_on = -1;   /* (SSBU_RB_IO_MAINWAIT=0: not looked at - the 500 ms heartbeat alone) */
        if (mw_on < 0) { const char *e = getenv("SSBU_RB_IO_MAINWAIT"); mw_on = !(e && *e == '0'); }
        int main_waits = mw_on && now - io_main_ms > 50 && kernel_rb_main_wait_ms() > 50;
        if (main_waits && io_confirmed(we_sp_key + 1)) {
            u32 sp = we_sp_key;
            io_want--; io_inside++; ReleaseSRWLockExclusive(&io_lock);
            io_force_save = 1;
            if (InterlockedIncrement64(&io_t_mainwait) <= 5)
                fprintf(stderr, "[rb] io barrier: %s let go while the main thread waits in the kernel (pads real through %u)\n", what, sp + 1);
            return 2;
        }
        int over = !io_fighting(), busy = !over && (now - io_main_ms > 500 || main_waits), late = !over && !busy && now - t0 > 2 * io_max_ms + 100;
        if (over || busy || late) io_want--;
        ReleaseSRWLockExclusive(&io_lock);
        if (over || busy || late) {
            if (!over) InterlockedIncrement64(&io_row);
            if (over) InterlockedIncrement64(&io_t_over);
            else if (busy ? InterlockedIncrement64(&io_t_busy) <= 5 : InterlockedIncrement64(&io_t_timeouts) <= 5)
                fprintf(stderr, "[rb] io barrier: %s waited %.0f ms and goes on unguarded (%s)\n", what, now - t0,
                        busy ? "the main thread waits in the kernel (its pads still guessed), or is neither at a safe point nor waiting for the network for 500 ms: it may wait on this thread" : "the bound");
            return !over && give_up_on() ? 3 : 0;   /* (3: a state saved once it is past its event) */
        }
        kernel_rb_nap(kthread, 1);   /* (a kernel wait, as SleepThread's under rollback: a savestate's hold parks this thread there) */
    }
}
/* (2026-12-24, SSBU_RB_LATE_START, default 1; 0: the wait in the middle of the frame, above) A guest thread the MAIN thread makes
 * and starts - a Final Smash movie's set-up and end do - is made at once, without a wait, and its host thread only when no
 * rollback can go behind it (kernel.c, "late starts"): in rb_io_gate, at the next normal safe point, once the pads through the frame
 * after it are real. A wrong guess found before that is rolled back as any other; the load drops the thread.
 * The main thread may need the thread before its frame is over (rb_late_wait): it then takes in pads and starts it as soon as
 * those through the frame after its last safe point are real, no wrong guess among them: guarded, as at a safe point. With a
 * wrong guess open the frame cannot be rolled back before it ends, and it ends only with that thread's help: started when the
 * main thread waits for the thread itself, else after the barrier's bound of waiting or polling (it may be waiting for something
 * else, and the game must not stop for good). That, a silent player and one whose pads do not come within the bound are counted as
 * unguarded and said. A slow frame alone starts nothing. After the fight: at once. */
extern int (*kernel_rb_io_late)(void *kthread, int start);
extern int (*kernel_rb_late_wait)(int how, double ms);
u32 kernel_rb_late(void); u32 kernel_rb_start_late(void); u32 kernel_rb_thread_count(void); u32 kernel_rb_dropped(void);
static int late_on = -1;
static volatile u32 late_key;          /* (the first late start's frame, as we_sp_key: the oldest guess it was asked with) */
static long long late_asked, late_at_gate, late_in_frame, late_stuck, late_real, late_made, late_catch, late_why[4], late_stuck_catch; static u32 late_drop0;
static int rb_io_late(void *kthread, int start) {
    (void)kthread;
    if (!io_on || late_on <= 0 || !io_fighting() || GetCurrentThreadId() != S.thread) return 0;
    if (!start) { late_made++; return 1; }
    if (rb_fast <= 0 && io_confirmed(we_sp_key + 1)) { late_real++; return 0; }   /* (nothing guessed: started now, by the barrier's own way) */
    if (!kernel_rb_late()) late_key = we_sp_key;
    late_asked++; if (rb_fast > 0) late_catch++;
    return 1;
}
/* how: 0 the main thread waits in the kernel, 1 for a thread not started yet, 2 it polls; ms: how long it has waited */
static int rb_late_wait(int how, double ms) {
    static double sent;
    if (!io_fighting()) return 1;
    u32 sp = we_sp_key;
    int silent = io_peer_silent();
    if (how == 2) ms = now_ms() - io_main_ms;   /* (since the last safe point; only a loop of 8 short waits or more comes here) */
    if (!silent && !io_confirmed(sp + 1)) {   /* (in a catch-up too: else the other game takes this one for silent after 500 ms, and nobody sees the missing pads
                                                * come. A guess found wrong in a frame still to be run again costs one more rollback) */
        u32 at = rb_fast > 0 ? sp + (u32)rb_fast : sp;   /* (where the game was: the frame the time sync goes by. The hashes of frames not run again yet are 0) */
        net_receive(at);
        if (now_ms() - sent > 16) { net_send(at); sent = now_ms(); }
    }
    u32 n = kernel_rb_late();
    if (io_confirmed(sp + 1)) {
        late_in_frame += n; io_force_save = 1;
        if (late_in_frame <= 10) fprintf(stderr, "[rb] late start: %u guest thread(s) started in logic frame %u, the main thread %s for %.0f ms (pads real through %u)\n", n, ld32(LOGIC_FRAME), how == 2 ? "polling" : "waiting", ms, rbn_confirmed());
        return 1;
    }
    u32 mm = rbn_peek_mismatch();
    int wrong = mm && mm <= sp + 1;
    /* (polling: 400 ms, under the 500 ms without a safe point after which the other threads' events go on unguarded. A wait in the kernel
     * lets those go after 50 ms already, so the barrier's bound is no second hole there) */
    int over = ms > (how == 2 && io_max_ms > 400 ? 400 : io_max_ms);
    if (!silent && !over && !(how == 1 && wrong)) return 0;
    late_why[silent ? 0 : how == 1 && wrong ? 1 : wrong ? 2 : 3] += n; if (rb_fast > 0) late_stuck_catch += n;
    late_stuck += n; io_unguarded++; InterlockedIncrement64(&io_row); io_force_save = 1;
    if (late_stuck <= 10) fprintf(stderr, "[rb] late start: %u guest thread(s) started UNGUARDED in logic frame %u%s: the main thread %s for %.0f ms, %s\n", n, ld32(LOGIC_FRAME), rb_fast > 0 ? " (a catch-up)" : "",
                                  how == 1 ? "waits for it" : how == 2 ? "polling" : "waiting", ms, silent ? "another player silent" : wrong ? "a wrong guess open" : "pads still guessed");
    return 1;
}
/* (2026-12-24, SSBU_RB_LATE_END, default 1; 0: the wait for the pads before the end, above) A guest thread that ends in the fight ends
 * for the game at once, with no wait; only its host thread stays parked while a state kept has it alive (kernel.c, "late ends"). */
extern int (*kernel_rb_end_late)(void);
void kernel_rb_leaving_said(long long out[6]);
void rb_ring_let_go(void);
static int end_on = -1;
#define END_MOST 64   /* (parked at once at most, kernel_rb_let_go's list: a movie's end makes 14; one more waits for the pads as before) */
u32 kernel_rb_leaving(void);
static int rb_end_late(void) { return io_on > 0 && end_on > 0 && io_fighting() && kernel_rb_leaving() < END_MOST; }
static void rb_io_leave(int token) {
    if (token == 3) { io_force_save = 1; return; }
    if (token != 2) return;
    AcquireSRWLockExclusive(&io_lock); if (io_inside > 0) io_inside--; ReleaseSRWLockExclusive(&io_lock);
}
/* every fight safe point (net_step's start): the heartbeat, and the hooks set once */
static void rb_io_tick(void) {
    io_beat(); io_live = 1;
    if (!kernel_rb_io_enter && io_enabled()) {
        const char *e = getenv("SSBU_RB_LATE_START"), *st = getenv("SSBU_RB_IO_START");
        late_on = !(e && *e == '0') && !(st && *st == '0');
        fprintf(stderr, "[rb] late start: %s (SSBU_RB_LATE_START)\n", late_on ? "on" : "off");
        kernel_rb_late_wait = rb_late_wait; kernel_rb_io_late = rb_io_late;
        const char *en = getenv("SSBU_RB_LATE_END");
        end_on = !(en && *en == '0');
        fprintf(stderr, "[rb] late end: %s (SSBU_RB_LATE_END)\n", end_on ? "on" : "off");
        kernel_rb_end_late = rb_end_late;
        kernel_rb_io_enter = rb_io_enter; kernel_rb_io_leave = rb_io_leave;
    }
    rb_ring_let_go();
}
/* a normal fight safe point, after this game's pads went out (review: before them, with input delay 1 both games waited
 * for the other's pad of the next frame, which each sends only after its own wait - a second each, then unguarded: at the
 * 30 s load that comes to both games at once). The asking threads let go once nothing can roll back across their event;
 * then a state saved at the next safe point, after it. The whole wait bounded once (review: up to 2 s before). */
static void rb_io_gate(u32 key) {
    if ((!io_want && !kernel_rb_late()) || !io_on) return;
    double t0 = now_ms(), last = t0, deadline = t0 + io_max_ms;
    if (io_peer_silent()) { io_said_silent(key, "a guest thread's event"); InterlockedIncrement64(&io_row); }
    else while (!io_confirmed(key + 1)) {
        u32 mm = rbn_peek_mismatch();
        if (mm && mm <= key + 1) return;   /* (its rollback first, at this net_step's end; the load sets the asking threads back) */
        if (now_ms() > deadline) {
            io_m_timeouts++; InterlockedIncrement64(&io_row);
            if (io_m_timeouts <= 5) fprintf(stderr, "[rb] io barrier: logic frame %u: the pads through %u still guessed after %.0f ms: the event goes on unguarded\n", key, key + 1, now_ms() - t0);
            break;
        }
        if (io_peer_silent()) { io_said_silent(key, "a guest thread's event"); InterlockedIncrement64(&io_row); break; }
        Sleep(1); io_beat();
        net_receive(key);
        if (now_ms() - last > 16) { net_send(key); last = now_ms(); }
        net_gone_check(key, now_ms() - t0);
    }
    u32 late = kernel_rb_start_late();   /* (SSBU_RB_LATE_START: the main thread's own, first: another may wait for them) */
    if (late) {
        late_at_gate += late;
        if (late_at_gate <= 20) fprintf(stderr, "[rb] late start: %u guest thread(s) asked for at logic frame %u, started at the safe point of %u after %.1f ms (pads real through %u)\n", late, late_key, key, now_ms() - t0, rbn_confirmed());
    }
    io_granted++;
    AcquireSRWLockExclusive(&io_lock); io_open = 1; ReleaseSRWLockExclusive(&io_lock);
    double hold_end = now_ms() + 100; if (hold_end < deadline) hold_end = deadline;
    for (;;) {   /* (until every thread let in is past its event and none still asks; one asking after this waits for the next) */
        AcquireSRWLockExclusive(&io_lock);
        int done = io_want <= 0 && io_inside <= 0, late = now_ms() >= hold_end;
        if (done || late) io_open = 0;
        ReleaseSRWLockExclusive(&io_lock);
        if (done || late) break;
        Sleep(0); io_beat();
        if (now_ms() - last > 16) { net_receive(key); net_send(key); last = now_ms(); }
    }
    /* (and a state saved at the next safe point, after the event, whatever the pads: the next wrong guess loads the newest
     * state before it, and without this one that was a state from before the event - the pads being real, the safe points
     * after it saved nothing - which the load refused: "another number of guest threads than at the save") */
    io_force_save = 1;
    double w = now_ms() - t0;
    io_sp_waits++; io_note_wait(w);
    pace_excused = 1;
    if (io_sp_waits <= 20 || w > 50) fprintf(stderr, "[rb] io barrier: logic frame %u: a guest thread's event let go after %.1f ms (pads real through %u)\n", key, w, key + 1);
}
static void rb_io_loaded(void) { io_force_save = 0; AcquireSRWLockExclusive(&io_lock); io_want = io_inside = io_open = 0; io_gen++; ReleaseSRWLockExclusive(&io_lock); }
static void rb_io_summary(void) {
    if (late_made) fprintf(stderr, "[rb] late start (%s): the main thread made %lld guest thread(s) in this fight, frames run again included; %lld started at once with nothing guessed, %lld put off, %lld of them in a catch-up; %u dropped by a load; %lld started at safe points, %lld in a frame with nothing guessed, %lld UNGUARDED (a player silent %lld, it waited for that thread %lld, over the bound with a wrong guess open %lld, with pads missing %lld; %lld in a catch-up); %u guest threads in the kernel's table\n",
                           late_on > 0 ? "on" : "off", late_made, late_real, late_asked, late_catch, kernel_rb_dropped() - late_drop0, late_at_gate, late_in_frame, late_stuck, late_why[0], late_why[1], late_why[2], late_why[3], late_stuck_catch, kernel_rb_thread_count());
    static long long was[6];
    long long now[6]; kernel_rb_leaving_said(now);
    if (now[0] > was[0]) fprintf(stderr, "[rb] late end (%s): %lld guest thread(s) ended in this fight with no wait, ends run again included; %lld put back to before their end by a load; "
                                 "%lld parked at once at most this session; %lld slow to go; %lld looks at a thread with a time limit (0 included), %lld found it ended\n",
                                 end_on > 0 ? "on" : "off", now[0] - was[0], now[1] - was[1], now[2], now[3] - was[3], now[4] - was[4], now[5] - was[5]);
    memcpy(was, now, sizeof was);
    if (!io_req && io_on <= 0) return;
    fprintf(stderr, "[rb] io barrier (%s): %lld events asked in this fight (%lld on the main thread); %lld let go at safe points; waits %.1f ms in all, %.1f at most; "
            "timeouts: %lld asking thread (bound), %lld asking thread (main thread busy), %lld main; another player silent %lld; unguarded %lld; after the fight %lld; "
            "let go while the main thread waited in the kernel (pads real) %lld\n",
            io_on > 0 ? "on" : "off", (long long)io_req, io_inline, io_granted, io_wait_sum, io_wait_max,
            (long long)io_t_timeouts, (long long)io_t_busy, io_m_timeouts, io_silent, io_unguarded, (long long)io_t_over, (long long)io_t_mainwait);
}
/* (2026-11-20) SSBU_RB_PERF=1 (off by default; off, one flag test a frame): a networked fight's costs in one line at its
 * end, "[rb] perf: ...". A game frame: from the end of a normal safe point's net work to the moment the game asks for the
 * next display buffer (rb_wait_point) - the game's own work for the frame, without the wait for the display, its save
 * included; frames that follow a catch-up are not timed. A rollback: from its load to the end of its catch-up (the frames
 * run again), with the frames run again a rollback. Logic frames a second over the fight (to its last normal frame). The
 * barrier's waits (SSBU_RB_IO_BARRIER). */
static int perf_on = -1, perf_n, perf_open;
static float *perf_ms;
static double perf_t0;
#define PERF_CAP 65536
static int perf_enabled(void) { if (perf_on < 0) { const char *e = getenv("SSBU_RB_PERF"); perf_on = e && *e == '1'; } return perf_on; }
static void perf_frame_start(void) { if (perf_enabled()) { perf_open = 1; perf_t0 = now_ms(); } }
static void perf_frame_point(void) {
    if (!perf_open) return;
    perf_open = 0;
    if (!perf_ms) perf_ms = malloc(PERF_CAP * sizeof *perf_ms);
    if (perf_ms && perf_n < PERF_CAP) perf_ms[perf_n++] = (float)(now_ms() - perf_t0);
}
static void perf_reset(void) { perf_n = 0; perf_open = 0; }
static int perf_cmpf(const void *a, const void *b) { float x = *(const float *)a, y = *(const float *)b; return (x > y) - (x < y); }
static void perf_summary(double sec, u32 logic) {
    if (perf_on <= 0) return;
    double avg = 0, p95 = 0, p99 = 0, mx = 0;
    if (perf_n) {
        for (int i = 0; i < perf_n; i++) avg += perf_ms[i];
        avg /= perf_n;
        qsort(perf_ms, (size_t)perf_n, sizeof *perf_ms, perf_cmpf);
        p95 = perf_ms[(int)(0.95 * (perf_n - 1))]; p99 = perf_ms[(int)(0.99 * (perf_n - 1))]; mx = perf_ms[perf_n - 1];
    }
    double fps = sec > 0 ? logic / sec : 0;
    fprintf(stderr, "[rb] perf: game frame %.2f ms on average, p95 %.2f, p99 %.2f, max %.2f (%d frames timed, without the wait for the display); "
            "rollbacks %lld, %.2f frames run again each, %.2f ms each (load and frames run again; %.1f ms in all); "
            "%.1f logic frames/s (%.0f%% of 60) over %.1f s; io barrier: %lld events, %lld waits at safe points, %.1f ms in all, %.1f ms at most, "
            "timeouts %lld + %lld, unguarded %lld\n",
            avg, p95, p99, mx, perf_n, net_rollbacks, net_rollbacks ? (double)net_rerun / net_rollbacks : 0.0,
            net_rollbacks ? net_catch_ms / net_rollbacks : 0.0, net_catch_ms, fps, 100 * fps / 60, sec,
            (long long)io_req, io_sp_waits, io_wait_sum, io_wait_max, (long long)io_t_timeouts, io_m_timeouts, io_unguarded);
}
static void rb_io_reset(void) { late_drop0 = kernel_rb_dropped(); late_why[0] = late_why[1] = late_why[2] = late_why[3] = late_stuck_catch = late_catch = late_asked = late_at_gate = late_in_frame = late_stuck = late_real = late_made = 0; io_row = 0; io_req = io_t_timeouts = io_t_busy = io_t_over = io_t_mainwait = 0; io_silent = 0; io_granted = io_m_timeouts = io_inline = io_unguarded = io_sp_waits = 0; io_wait_sum = io_wait_max = 0; }
int rb_load_anyframe;        /* (hle_rb_state.c check: this load comes from the wait for the display, not from a safe point) */
/* INPUT_LOG begin */
/* The split log (SSBU_RB_SPLIT_LOG=0: off). For every frame run, the middle of a catch-up too: each fighter as the hash reads it (action,
 * motion, position, body area) and what it remembers of its inputs, which no hash holds. All of that last is in the fighter's control
 * module (13.0.5: its table main+0x4f85de0; the only one read here): the pad as the fighter has it at +0x30, four groups of
 * commands, each with its flags (+0x568, 0x28 apart), how many there are and how long each lives on (a byte each). Reads only; kept
 * in a ring in this program's memory, and said at the first DESYNC: in the order run, so a frame run twice stands there twice.
 * Why: two games split though both ended with the same pads (25/12), Sephiroth leaving special_n_start at its 16th frame, where the
 * game cannot before the 20th. The state before was right, and the same frames run again came out right: one game had been wrong
 * in one run. So each frame run again from the same state with the same pads is compared with this game's own earlier run of it,
 * after a resync and after every other rollback: "OWN RUN DIFFERS" is a fault of one PC, and none of the other game's doing. */
#define IN_KEEP 1024
#define IN_CTRL_TABLE 0x7104f85de0ull
typedef struct InFighter { FRec r; u32 body[4]; u8 nlife, life[24][3]; u32 sum, held, prev, fresh, cat[4]; float lx, ly, rx, ry; } InFighter;   /* (life: group, command, frames left) */
typedef struct InRec { long long run; u32 key, pads; u64 gens; u8 again, guess, n; InFighter f[4]; } InRec;
static InRec *in_recs; static long long in_runs;
static long long in_at[IN_KEEP];        /* (by logic frame: its newest run) */
static u32 in_last, in_top, in_from; static int in_chain, in_after;   /* (in_chain: since the load every frame had the pads of its earlier run; in_after: this pass is a resync's) */
static int in_resync;                   /* (ap_resync_ran: the next pass is a resync's) */
static struct { long long same, diff, rs_same, rs_diff; u32 frame; int what, rs_said; } in_own;
static double in_ms[2]; static long long in_n[2];   /* (what it costs: a normal frame, and one run again, whose fighters are read for it alone) */
static void in_cost(double ms, int again) { in_ms[again] += ms; in_n[again]++; }
static const char *const IN_WHAT[] = {"nothing", "the fighters in it", "the action", "the motion", "the position", "the speed", "the damage", "the inputs remembered", "the generators", "the body area"};
static int in_log_on(void) { static int v = -1; if (v < 0) { const char *e = getenv("SSBU_RB_SPLIT_LOG"); v = !(e && *e == '0'); } return v && (net_mode == 1 || net_mode == 2); }
static void in_reset(void) { in_runs = 0; memset(in_at, 0, sizeof in_at); in_last = in_top = in_from = 0; in_chain = in_after = in_resync = 0; memset(&in_own, 0, sizeof in_own); memset(in_ms, 0, sizeof in_ms); memset(in_n, 0, sizeof in_n); }
static u32 in_words(u32 h, u64 a, u64 e) { for (; a < e; a += 4) h = (h ^ ld32(a)) * 0x01000193u ^ h >> 15; return h; }
static void in_inputs(InFighter *f, u64 m) {
    if (!m || ld64(m) != IN_CTRL_TABLE) return;
    u32 w[4]; for (int i = 0; i < 4; i++) w[i] = ld32(m + 0x30 + 4ull * i);
    memcpy(&f->lx, &w[0], 4); memcpy(&f->ly, &w[1], 4);
    w[0] = ld32(m + 0x60); w[1] = ld32(m + 0x64); memcpy(&f->rx, &w[0], 4); memcpy(&f->ry, &w[1], 4);
    f->held = ld32(m + 0x9c); f->prev = ld32(m + 0xa0); f->fresh = ld32(m + 0xa8);
    u32 h = in_words(0, m + 0x30, m + 0xe8);   /* (the pad, its flicks and counters) */
    h = in_words(h, m + 0x148, m + 0x228);     /* (every command's life and the hold beside it) */
    h = in_words(h, m + 0x608, m + 0x610);
    for (int g = 0; g < 4; g++) {
        u64 a = m + 0x568 + 0x28ull * g, n = ld64(a + 8), life = ld64(a + 16);
        f->cat[g] = ld32(a); h = (h ^ f->cat[g]) * 0x01000193u;
        for (u32 i = 0; i < n && i < 32 && life >= m && life < m + 0x228; i++) {
            u8 left = *(const u8 *)G2H(life + i);
            if (!(f->cat[g] >> i & 1) || f->nlife >= 24) continue;
            f->life[f->nlife][0] = (u8)(g + 1); f->life[f->nlife][1] = (u8)i; f->life[f->nlife++][2] = left;
        }
    }
    f->sum = h;
}
static void in_line(const InRec *r, int k, const char *what) {
    const InFighter *f = &r->f[k]; char t[250];
    size_t at = (size_t)snprintf(t, sizeof t, "[rb]    %s%u%s%s P%d %08x st %x mot %.1f at %.2f,%.2f pads %08x stick %.2f,%.2f c %.2f,%.2f held %x was %x new %x cmd %x %x %x %x life", what, r->key, r->again ? "a" : "", r->guess ? "g" : "",
                                 f->r.entry + 1, f->sum, f->r.st, f->r.mf, f->r.x, f->r.y, r->pads, f->lx, f->ly, f->rx, f->ry, f->held, f->prev, f->fresh, f->cat[0], f->cat[1], f->cat[2], f->cat[3]);
    for (int j = 0; j < f->nlife && at < sizeof t - 12; j++) at += (size_t)snprintf(t + at, sizeof t - at, " %d.%d:%d", f->life[j][0], f->life[j][1], f->life[j][2]);
    fprintf(stderr, "%s\n", t);
}
/* What differs between two runs of a frame, the most telling first (0: nothing), and in which fighter (*k). */
static int in_differs(const InRec *a, const InRec *b, int *k) {
    *k = 0;
    if (a->n != b->n) return 1;
    for (int what = 1; what <= 9; what++) {
        if (what == 8 && a->gens != b->gens) { *k = 0; return 8; }
        for (int i = 0; i < a->n; i++) {
            const InFighter *p = &a->f[i], *q = &b->f[i];
            int d = what == 1 ? p->r.entry != q->r.entry : what == 2 ? p->r.st != q->r.st || p->r.sit != q->r.sit :
                    what == 3 ? p->r.mot != q->r.mot || memcmp(&p->r.mf, &q->r.mf, 4) : what == 4 ? memcmp(&p->r.x, &q->r.x, 8) || p->r.lr != q->r.lr :
                    what == 5 ? memcmp(&p->r.sx, &q->r.sx, 8) != 0 : what == 6 ? memcmp(&p->r.dmg, &q->r.dmg, 4) != 0 :
                    what == 7 ? p->sum != q->sum : what == 9 ? memcmp(p->body, q->body, sizeof p->body) != 0 : 0;
            if (d) { *k = i; return what; }
        }
    }
    return 0;
}
static void in_value(char *t, size_t n, const InRec *r, int k, int what) {
    const InFighter *f = &r->f[k];
    if (what == 1) snprintf(t, n, "%d", r->n);
    else if (what == 2) snprintf(t, n, "%x/%x", f->r.st, f->r.sit);
    else if (what == 3) snprintf(t, n, "%llx/%.4f", (unsigned long long)f->r.mot, f->r.mf);
    else if (what == 4) snprintf(t, n, "%.6f,%.6f/%d", f->r.x, f->r.y, f->r.lr);
    else if (what == 5) snprintf(t, n, "%.6f,%.6f", f->r.sx, f->r.sy);
    else if (what == 6) snprintf(t, n, "%.4f", f->r.dmg);
    else if (what == 7) snprintf(t, n, "%08x", f->sum);
    else if (what == 8) snprintf(t, n, "%016llx", (unsigned long long)r->gens);
    else snprintf(t, n, "%08x %08x %08x %08x", f->body[0], f->body[1], f->body[2], f->body[3]);
}
static const InRec *in_run(long long run, u32 key) { const InRec *r = run > 0 ? &in_recs[(run - 1) % IN_KEEP] : NULL; return r && r->run == run && r->key == key ? r : NULL; }
/* A frame run: key, its fighters, the generators the hash takes, and the pads it was given (their sum). */
static void in_note(u32 key, const FFrame *f, u64 gens, u32 pads) {
    if (!in_recs && !(in_recs = calloc(IN_KEEP, sizeof *in_recs))) return;
    long long slot = in_runs % IN_KEEP, was = in_at[key % IN_KEEP];
    const InRec *old = in_run(was, key); InRec before; int have = old != NULL;
    if (have && old == &in_recs[slot]) { before = *old; old = &before; }   /* (its place is taken now) */
    InRec *r = &in_recs[slot];
    memset(r, 0, sizeof *r);
    r->run = ++in_runs; r->key = key; r->pads = pads; r->gens = gens; r->again = rb_fast > 0 || catch_last; r->guess = key && rbn_confirmed() + 1 < key;
    for (u32 k = 0; k < f->n && r->n < 4; k++) {
        InFighter *o = &r->f[r->n++];
        o->r = f->f[k]; memcpy(o->body, f->body[k], sizeof o->body);
        in_inputs(o, ld64(in_boma[k] + 0x48));
    }
    if (in_runs > 1 && key <= in_last) { in_chain = 1; in_from = key; in_after = in_resync; in_resync = 0; }   /* (a state was loaded) */
    in_last = key;
    if (in_chain && (key > in_top || !have || old->pads != pads)) {   /* (new ground, or other pads: nothing more to compare) */
        if (in_after && key > in_from && in_own.rs_said++ < 5)
            fprintf(stderr, "[rb] split log: after the RESYNC this game ran logic frames %u..%u again with the same pads: all as before\n", in_from, key - 1);
        in_chain = in_after = 0;
    }
    if (in_chain) {
        int k, what = in_differs(old, r, &k);
        if (!what) { in_own.same++; in_own.rs_same += in_after; }
        else {
            char a[80], b[80]; in_value(a, sizeof a, old, k, what); in_value(b, sizeof b, r, k, what);
            if (!in_own.diff++) { in_own.frame = key; in_own.what = what; }
            in_own.rs_diff += in_after;
            if (in_own.diff <= 3) {
                fprintf(stderr, "[rb] split log: OWN RUN DIFFERS %lld: logic frame %u, player %d, %s: %s first, %s run again (%s; same pads from frame %u)\n",
                        in_own.diff, key, r->n ? r->f[k].r.entry + 1 : 0, IN_WHAT[what], a, b, in_after ? "after a RESYNC" : "after a rollback", in_from);
                const InRec *p = in_run(old->run - 1, key - 1), *q = in_run(r->run - 1, key - 1);   /* (each run's frame before it) */
                if (p && k < p->n) in_line(p, k, "first ");
                if (k < old->n) in_line(old, k, "first ");
                if (q && k < q->n) in_line(q, k, "again ");
                if (k < r->n) in_line(r, k, "again ");
            }
            in_chain = in_after = 0;   /* (the frames after it differ because of it) */
        }
    }
    if (key > in_top) in_top = key;
    in_at[key % IN_KEEP] = in_runs;
}
static void in_show(u32 from, u32 to) {
    if (!in_recs || !in_runs) return;
    fprintf(stderr, "[rb]   each fighter and the inputs it remembers, logic frames %u..%u, every run of them in order (a: run again, g: on a guess; life: group.command:frames left). To be the same in both games where the last run had its real pads\n", from, to);
    int lines = 0;
    for (long long i = in_runs > IN_KEEP ? in_runs - IN_KEEP : 0; i < in_runs; i++) {
        const InRec *r = &in_recs[i % IN_KEEP];
        if (r->key < from || r->key > to) continue;
        for (int k = 0; k < r->n && lines < 160; k++, lines++) in_line(r, k, "");
    }
}
/* The page faults that came with the upper halves of ymm0-15 in use (hle_rb_state.c; Windows alone), since the last call with `start`. */
void rb_upper_get(long long *used, long long *unmarked, char *where, size_t cap);
static long long in_upper0[2];
static void in_say(int start) {
    long long used = -1, unmarked = -1; char where[160] = "";
    rb_upper_get(&used, &unmarked, where, sizeof where);
    if (start) { in_upper0[0] = used; in_upper0[1] = unmarked; return; }
    if (!in_runs) return;
    fprintf(stderr, "[rb] split log: %lld frames run again with the same pads, %lld DIFFERENT from this game's own earlier run (after RESYNCs: %lld, %lld different); its cost: %.1f us a frame, %.1f us one run again\n",
            in_own.same + in_own.diff, in_own.diff, in_own.rs_same + in_own.rs_diff, in_own.rs_diff, in_n[0] ? in_ms[0] * 1000.0 / (double)in_n[0] : 0.0, in_n[1] ? in_ms[1] * 1000.0 / (double)in_n[1] : 0.0);
    if (used >= 0) fprintf(stderr, "[rb] split log: page faults with upper register halves in use: %lld; at a 32-byte write with them marked unused: %lld%s%s\n",
                           used - in_upper0[0], unmarked - in_upper0[1], *where ? "; the first ones since the start at" : "", where);
}
static void in_resync_ran(void) { in_resync = 1; }
static u32 in_pad(u32 h, RbnPad p) {   /* (field by field: the struct has bytes no field uses) */
    u32 w[5] = {(u32)p.buttons, (u32)(p.buttons >> 32), (u16)p.lx | (u32)(u16)p.ly << 16, (u16)p.rx | (u32)(u16)p.ry << 16, (u16)p.lt | (u32)(u16)p.rt << 16};
    for (int i = 0; i < 5; i++) h = ((h ^ w[i]) * 0x01000193u) ^ h >> 15;
    return h;
}
/* INPUT_LOG end */
static void net_step(Cpu *c, u64 frame) {
    int bn_was_real = rb_fast <= 0;
    if (bn_was_real) { gc_catch_tick = 0; gc_frame_ms = 0; }   /* (rb_gc_step) */
    pace_spin();
    if (rb_fast > 0) pace_excused = 1;   /* (a catch-up's frames, the one that ends it too, are not timed) */
    u32 key = ld32(LOGIC_FRAME);
    bn_mark("sp", key);
    int lf_new = logic_frame_new(key);
    static long long net_fight = -1;
    if (net_fight != S.fights || !net_got) {   /* a fight starts (by its number: S.frames == 1 came twice once) */
        net_fight = S.fights;
        if (!net_got) { net_got = calloc(1u << 20, 1); net_final = calloc(1u << 20, sizeof *net_final); }
        else { memset(net_got, 0, 1u << 20); memset(net_final, 0, (1u << 20) * sizeof *net_final); }
        if (net_delay < 0) { net_delay = 2; net_delay_how = NET_DELAY_FIXED; fprintf(stderr, "[rb] net mode: no input delay agreed (no handshake): 2\n"); }
        if (net_mode == 2) {
            int measured = 0;
            for (int p = 0; p < RBN_PLAYERS; p++) measured |= hs_rtt_n[p] > 0;
            fprintf(stderr, "[rb] net mode: %d players, this game player %d; input delay %d this fight%s\n", net_n, net_local + 1, net_delay,
                    measured ? "" : " (no round trip measured)");
        }
        rbn_reset(net_mode == 2 ? net_n : 2, net_mode == 2 ? net_local : 0, net_delay);
        if (net_mode == 2) {
            path_reset();
            if (!online_reported_path) net_path_since();   /* (counted from the match's first fight: online_report_match) */
            online_reported_path = 1;
            /* (#389) The states kept reach back as far as a RESYNC must go: to the frame after the last one both games
             * hashed alike, which a game learns a round trip plus the input delay after playing it. A ring of
             * RBN_MAX_BACK + 3 states held 19 logic frames; at 300 ms (input delay 9) the frames last alike were older
             * than that, and every resync was "ROLLBACK IMPOSSIBLE". Older states cost only their undo pages, and
             * rollbacks still go back RBN_MAX_BACK frames at most. SSBU_RB_RING_STATES=<n>: that many. */
            double worst = 0;
            for (int p = 0; p < RBN_PLAYERS; p++) if (p != net_local && hs_rtt_n[p] > 0 && hs_rtt_min[p] > worst) worst = hs_rtt_min[p];
            int want = rbn_max_back() + 3 + (int)(worst / 16.6667 + 0.999) + net_delay + 4 + (net_rb_straight_now() ? 6 : 0);   /* (6: should the direct path be lost, the relay's longer trip) */
            const char *e = getenv("SSBU_RB_RING_STATES");
            if (e && atoi(e) > 0) want = atoi(e);
            if (want < rbn_max_back() + 3) want = rbn_max_back() + 3;
            if (want > 60) want = 60;
            static int ring_now = 0; if (!ring_now) ring_now = rbn_max_back() + 3;
            if (want != ring_now) {
                rb_ring_size(want); ring_now = want;
                fprintf(stderr, "[rb] net mode: %d states kept (round trip %.0f ms, input delay %d): a resync reaches back as far as the frames last hashed alike\n",
                        want, worst, net_delay);
            }
        }
        rbn_sync_reset(); display_tick_stretch_reset();
        /* (the first frame's local pad is taken before this fight's first read: without this it was the last fight's last
         * controls, a press nobody made - a lone up + B at the start sent Steve off the stage) */
        net_live_pad = (RbnPad){0};
        memset(net_last_pad, 0, sizeof net_last_pad);
        for (int p = 0; p < net_n; p++) {
            if (p == net_local || net_mode != 2) continue;
            if (!net_peer_check[p]) net_peer_check[p] = calloc(1u << 20, sizeof *net_peer_check[p]);
            else memset(net_peer_check[p], 0, (1u << 20) * sizeof *net_peer_check[p]);
        }
        memset(net_acked_by, 0, sizeof net_acked_by); memset(net_heard, 0, sizeof net_heard); net_checked = key;
        net_countdown = 0;
        /* (every count of the report from zero: it added up over a session's fights, twopc14) */
        first_load = 0;
        net_rollbacks = net_rerun = net_waits = net_too_deep = net_saves_made = net_saves_skipped = net_saves_same = net_saves_sparse = net_saves_threads = net_saves_pending = net_older = 0;
        net_resyncs = net_impossible = 0; net_resync_last = net_resync_key = net_last_good = net_resync_seen = 0; net_resync_pending = 0;
        net_alike_from = net_last_bad = net_resync_min = 0; net_saves_refused = net_resync_impossible = 0; net_desyncs_at_resync = 0;
        net_resync_good_at = 0; net_resync_same = net_resync_off = 0; net_resync_too_deep = 0;   /* (net_resync_deep: read once) */
        net_resync_hopeless = 0; net_resync_hopeless_skipped = 0;
        rb_io_reset(); perf_reset();
        rb_fiber_refused = rb_fiber_retried_ok = 0;
        memset(net_depth, 0, sizeof net_depth);
        net_save_spacing(0, 0, 0, 0, 1);
        net_catch_ms = net_catch_max = net_wait_ms = 0; net_saves_real = 0; net_rerun_saved = net_rerun_left = net_extra = net_saves_after_catch = 0; catch_last = 0;
        {   /* (the draws and clears of a catch-up's frames left out on the GPU thread, all but the last frame's, as run-ahead's
             * hidden frames: nobody sees them, and the GPU's queue a load or save waits for is shorter. A frame run again
             * went from 2.5 to 1.7 ms; SSBU_RB_NET_HIDE=0: drawn, as before) */
            extern volatile int gpu_hide_fast;
            const char *e = getenv("SSBU_RB_NET_HIDE");
            if (!(e && *e == '0')) gpu_hide_fast = 2;
        }
        memset(catch_d_n, 0, sizeof catch_d_n); memset(catch_d_ms, 0, sizeof catch_d_ms); memset(catch_d_load, 0, sizeof catch_d_load);
        memset(catch_s_n, 0, sizeof catch_s_n); memset(catch_s_ms, 0, sizeof catch_s_ms); memset(catch_s_load, 0, sizeof catch_s_load);
        catch_over = catch_lines = 0; memset(rbn_miss, 0, sizeof rbn_miss); catch_hash_from = 0;
        net_checks = net_desyncs = net_msgs_in = net_msgs_out = net_sync_waits = net_saves_anchor = 0; net_last_cmp = net_gap_max = 0; net_ts_n = 0; net_ts_ms = 0;
        net_first_desync = -1; gen_reset();
        lw_n = 0; lw_ms = 0; lw_p = -1; memset(net_arrived_ms, 0, sizeof net_arrived_ms);
        memset(check_recs, 0, sizeof check_recs); net_again = net_again_bad = 0; ap_reset(); in_reset(); in_say(1);
        net_rtt_min_s = 1e9; net_rtt_sum = 0; net_rtt_n = 0; net_adv_ours = net_adv_peer = 0;
        memset(net_sent_at, 0, sizeof net_sent_at);
        rbl_stats(&net_link_base[0], &net_link_base[1], &net_link_base[2]);
        rg_start(key);
        net_key0 = net_low = key; net_t0 = now_ms(); net_done = 0;
        early_key = 0; early_sends = early_skipped = 0;   /* (SSBU_RB_EARLY_SEND) */
        we_sp_ok = 0;
        pace_reset(key);
        fprintf(stderr, "[rb] loop mode: fight starts at logic frame %u\n", key);
        if (net_mode == 2 && online_match) {
            u32 id = watch_match_id(++watch_fight);
            if (net_watching) { rbw_watch_begin(watch_host, id, net_n); rbw_watch_ready(); }
            else if (net_local == 0) rbw_host_fight(id, net_n);
        }
        bn_fight_start();
        rb_pin(1);
        if (net_mode == 2) fprintf(stderr, "[rb] net mode: the match seed %s (%016llx)\n", hs_agreed ? "was agreed" : "was NOT agreed: the start may differ", (unsigned long long)hs_seed);
        /* SSBU_RB_SEED=<n>: the 9 script random generators (4 state words and a call count each) set
         * from <n> now, so two fights can start alike (two runs differed from frame 0: loop2). A
         * stand-in for step 3's handshake, which agrees on a seed between two PCs. */
        const char *sd = getenv("SSBU_RB_SEED"), *sf = getenv("SSBU_RB_SEED_FIGHT");
        u64 rb = rng_base();
        if (sf && *sf == '0') sd = NULL;   /* (step 3b's test: the match seed alone, net mode's global generator, outside fights) */
        if (sd && *sd && rb) {
            u64 z = strtoull(sd, NULL, 0);
            for (int g = 0; g < 9; g++) {
                for (int w = 0; w < 4; w++) {   /* (splitmix64: never all zero) */
                    z += 0x9e3779b97f4a7c15ull;
                    u64 x = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9ull; x = (x ^ (x >> 27)) * 0x94d049bb133111ebull; x ^= x >> 31;
                    st32(rb + 20ull * g + 4ull * w, (u32)x | 1);
                }
                st32(rb + 20ull * g + 16, 0);
            }
            fprintf(stderr, "[rb] loop mode: script random generators seeded from %s\n", sd);
        }
        const char *dt = getenv("SSBU_DETERMINISTIC");
        if (net_mode == 1 && dt && *dt && *dt != '0' && readable(0x71052391c0ull, 16)) {   /* (the game's global one too: the loading draws from it as well) */
            u64 z = (sd && *sd ? strtoull(sd, NULL, 0) : 1) ^ 0x5eed5eedull;
            for (int k = 0; k < 4; k++) { z = z * 0xd1342543de82ef95ull + 0x9e3779b97f4a7c15ull; st32(0x71052391c0ull + 4ull * k, (u32)(z >> 32) | (k == 0)); }
            fprintf(stderr, "[rb] loop mode: the game's global generator set to a fixed state\n");
        }
    }
    if (bn_was_real && pin_on && S.frames % 600 == 599) rb_pin(1);   /* (threads made since) */
    if (bn_was_real && bn_on_ > 0) bn_real_point(key);   /* (the rollback bench: a real pass's safe point) */
    if (S.frames > 8 && S.frames <= 300) {   /* (then, to 5 s: each generator's calls whenever they change) */
        static u32 prev[9];
        u64 rb = rng_base();
        int changed = 0;
        char g[200] = ""; size_t k = 0;
        for (int q = 0; q < 9 && rb; q++) { u32 v = ld32(rb + 20ull * q + 16); if (v != prev[q]) changed = 1; prev[q] = v; k += snprintf(g + k, sizeof g - k, " %u", v); }
        if (changed) fprintf(stderr, "[rb] loop mode, fight frame %lld (logic %u): generator calls now%s\n", S.frames, key, g);
    }
    if (S.frames <= 8) {   /* (what two runs' first frames hold, to see what differs: fighters, each generator's calls, the pads) */
        FFrame f; fight_frame(c, &f);
        char t[256];
        for (u32 k = 0; k < f.n; k++) { frec_text(t, sizeof t, &f.f[k]); fprintf(stderr, "[rb] loop mode, fight frame %lld: %s\n", S.frames, t); }
        char g[200] = ""; size_t k = 0;
        u64 rb = rng_base();
        for (int q = 0; q < 9 && rb; q++) k += snprintf(g + k, sizeof g - k, " %u", ld32(rb + 20ull * q + 16));
        fprintf(stderr, "[rb] loop mode, fight frame %lld (logic %u): generators %u calls (each:%s), %016llx; pads slot 0 %#llx %d,%d, slot 1 %#llx %d,%d\n",
                S.frames, key, f.rng_calls, g, (unsigned long long)f.rng, (unsigned long long)net_last_pad[0].buttons, net_last_pad[0].lx, net_last_pad[0].ly,
                (unsigned long long)net_last_pad[1].buttons, net_last_pad[1].lx, net_last_pad[1].ly);
    }
    if (rb_fast > 0 && InterlockedDecrement(&rb_fast) == 0) {
        rb_catchup = 0;
        double ms = now_ms() - ring_load_t0;
        net_catch_ms += ms; if (ms > net_catch_max) net_catch_max = ms;
        if (catch_n < 16) catch_at[++catch_n] = ring_load_t0 + ms;
        catch_done(key, ms);
        catch_last = 1;
        gc_catch_tick = 1; gc_frame_ms = 0;
    } else if (rb_fast > 0 && catch_n < 16) catch_at[++catch_n] = now_ms();
    lite_in_post = rb_fast > 0;   /* (a frame run again, from its safe point to its poll: rb_pad clears it) */
    if (lf_new) rg_frame(key);
    {   /* (tests: SSBU_RB_TEST_OWN=<logic frame>: on player 1's game a script generator is one bit off from that frame on, in every run of
         * it until the first resync: a fault of this PC alone, with every pad right. The split log's line for it is "OWN RUN DIFFERS") */
        static long own_at = -2;
        if (own_at == -2) { const char *e = getenv("SSBU_RB_TEST_OWN"); own_at = e && *e ? strtol(e, NULL, 0) : -1; }
        if (own_at >= 0 && (long)key == own_at && lf_new && net_mode == 2 && net_local == 0 && !net_resyncs && rng_base()) {
            st32(rng_base(), ld32(rng_base()) ^ 1);
            fprintf(stderr, "[rb] TEST: a generator one bit off here alone, logic frame %u\n", key);
        }
    }
    FFrame lf; int lf_read = lf_new && !net_done && in_log_on();   /* (the split log: every frame run; the hash below takes the same reading) */
    if (lf_read) {
        double t0 = now_ms();
        fight_frame(c, &lf);
        if (rb_fast <= 0) t0 = now_ms();   /* (the hash's own work, done here) */
        u32 pads = 0x811c9dc5u;
        for (int p = 0; p < (net_mode == 2 ? net_n : 2); p++) {   /* (the pad last read, and this frame's own: part of a frame follows it, net_final_frame) */
            pads = in_pad(pads, net_last_pad[p]);
            if (net_mode == 2 || p) pads = in_pad(pads, rbn_get(p, key, NULL));
        }
        in_note(key, &lf, gens_hash(0xcbf29ce484222325ull), pads);
        in_cost(now_ms() - t0, rb_fast > 0);
    }
    u32 i = key - net_key0;
    if (i < 1u << 20) {
        if (net_every < 0) { const char *e = getenv("SSBU_RB_NET_CHECK_EVERY"); net_every = e && atoi(e) > 0 ? atoi(e) : 1; }   /* (v0.9.6: every frame, was 10: a desync's first frame exact) */
        /* (#389) A frame run again in a catch-up with every pad real is final: hashed too, one in 4 and the newest such,
         * so that hashes keep reaching the other game while nearly every frame is run again. Before, only a first pass
         * was hashed and a rollback cleared it: with an analog stick moving under a high ping no frame stayed hashed,
         * and in #389 nothing was compared for 100 frames before a DESYNC, whose resync then had to go back further
         * than any state kept) */
        u32 conf = rbn_confirmed();
        static int catch_hash = -1;
        if (catch_hash < 0) { const char *e = getenv("SSBU_RB_CATCH_HASH"); catch_hash = !(e && *e == '0'); }   /* (0: as before, first passes only) */
        int catch_final = catch_hash && rb_fast > 0 && key >= catch_hash_from && key <= conf && (key % 4 == 0 || key == conf);
        if ((rb_fast <= 0 || catch_final) && !net_done && key % (u32)net_every == 0 && lf_new) {
            /* the fighters and the generators, all but generator 1: something outside the fight (on Final
             * Destination; its background?) draws from it every other frame, starting at a different frame
             * each run, while the fighters stay the same to the last bit (dbg1-3, seed6: 30 s alike) */
            double t0 = now_ms();
            FFrame f; if (lf_read) f = lf; else fight_frame(c, &f);
            u64 h = gens_hash(hfnv(0xcbf29ce484222325ull, f.f, sizeof(FRec) * f.n));
            net_final[i] = h ? h : 1;
            gen_note(key);
            net_work(0, t0);
            if (bn_on_ > 0) bn_hash += now_ms() - t0;
            check_again(key, &f, net_final[i]);
            if (net_mode == 2) ap_ours(key, (u32)net_final[i]);
        }
        else if (lf_new && !(rb_fast > 0 && key < catch_hash_from)) net_final[i] = 0;   /* (run again in the middle of a catch-up: not hashed, but for the frames before the wrong guess; a later frame of the same logic frame keeps its first's) */
    }
    if (!net_done && S.frames >= net_frames) { net_done = 1; net_report(); }
    if (rb_fast <= 0 && S.frames % 60 == 0 && S.frames <= net_frames) {   /* (once a second: who reads which pad, where the fighters are) */
        double t0 = now_ms();
        FFrame f; fight_frame(c, &f);
        char t[1024]; size_t k = 0;
        for (int p = 0; p < 8; p++) if (net_reads[p])
            k += snprintf(t + k, sizeof t - k, " | slot %d: %lld reads (key %u), last %#llx %d,%d", p, net_reads[p], net_last_key[p],
                          p < 2 ? (unsigned long long)net_last_pad[p].buttons : 0ull, p < 2 ? net_last_pad[p].lx : 0, p < 2 ? net_last_pad[p].ly : 0);
        for (u32 q = 0; q < f.n; q++) k += snprintf(t + k, sizeof t - k, " | P%d st %#x pos %.1f,%.1f", f.f[q].entry + 1, f.f[q].st, f.f[q].x, f.f[q].y);
        fprintf(stderr, "[rb] loop mode, fight frame %lld:%s\n", S.frames, t);
        memset(net_reads, 0, sizeof net_reads);
        net_work(2, t0);
    }
    rb_io_tick();   /* (SSBU_RB_IO_BARRIER: the main thread's heartbeat; the events wait for rb_io_gate, after this frame's pads went out) */
    if (rb_fast > 0) {   /* the middle of a catch-up: a save every n-th frame, nothing else */
        LONG done = catch_total - rb_fast;
        /* SSBU_RB_RERUN_REAL=1 (a test): the one save of a catch-up at the newest frame whose pads are all real - the
         * newest state no later wrong guess can be before - not at every n-th frame, which may be a guessed one. */
        static int rerun_real = -1;
        if (rerun_real < 0) { const char *e = getenv("SSBU_RB_RERUN_REAL"); rerun_real = e && *e == '1'; }
        /* A catch-up's frames saved only where a later rollback can come back to (SSBU_RB_RERUN_LAZY, default on). A wrong
         * guess still to come is at a frame past L, the newest whose pads are all real now, and its rollback loads the
         * newest state at or before the frame before it. So no state is needed before L (none of those frames' next pads
         * can be wrong), and the one at L is the newest no later guess can be before: the next wrong guess is nearly
         * always the first pad that changed after L, and the frames past L, all guessed, were saved for little. The
         * catch-up's last frame is saved by the normal frames' rule below. SSBU_RB_RERUN_GUESS_EVERY=<n>: the guessed
         * frames past L saved too, one every n frames. A state is kept anyway when a guest thread came or went since the
         * newest (a load is refused across that). It was every 3rd frame whatever its pads (SSBU_RB_RERUN_SAVE: set, or
         * SSBU_RB_RERUN_LAZY=0, as before), and a save in a catch-up waits for the GPU's work of the frames before it and
         * copies what they wrote: 7-8 ms a save at 120 ms one way, a third of every frame run again. */
        static int rerun_lazy = -1;
        if (rerun_lazy < 0) { const char *e = getenv("SSBU_RB_RERUN_LAZY"), *s = getenv("SSBU_RB_RERUN_SAVE"); rerun_lazy = !(e && *e == '0') && !(s && *s); }
        int keep;
        if (rerun_real && net_mode == 2) keep = key == net_remote_low();
        else if (rerun_lazy && (net_mode == 1 || net_mode == 2)) {
            u32 low = net_remote_low();
            static int every = -1;
            if (every < 0) { const char *e = getenv("SSBU_RB_RERUN_GUESS_EVERY"); every = e && *e ? atoi(e) : 0; }
            static int anchor_left = -1;
            if (anchor_left < 0) { const char *e = getenv("SSBU_RB_RERUN_ANCHOR_LEFT"); anchor_left = e && *e ? atoi(e) : 1 << 30; }
            if (key < low) { keep = 0; net_rerun_left++; }   /* (its next pad is real) */
            else if (rb_ring_count() && rb_ring_tag(0) == key) { keep = 0; net_rerun_left++; }   /* (its logic frame's state already kept: #181's one a logic frame) */
            else if (!rb_ring_count() || rb_ring_tag(0) > key) keep = 1;
            /* (SSBU_RB_RERUN_ANCHOR_LEFT=<n>: L saved only with n frames or more left to run. Default: never - a catch-up
             * saves nothing, and its last frame neither (below): the state after it is saved by the next frame, outside
             * the frame the player waits for. A save there was 5-7 ms of a 16.7 ms frame, the rest of the catch-up 2 ms a
             * frame and the load 5. A later wrong guess before that save loads the state the catch-up started from and
             * runs a few frames more, 1.6-2 ms each. 40/1/5, delay 2: catch-ups over a frame 68 % / 54 % -> 0 % / 0.2 %.
             * 1: the rule before, L saved) */
            /* (SSBU_RB_RERUN_KEEP_BACK=<n>, 8: a state kept anyway at the first frame from L on that is more than n frames past
             * the newest: wrong guesses in a row - a stick swept, every frame of it guessed wrong - each loaded the same old
             * state, one frame deeper each time, 11-14 frames. 4 kept many more states inside catch-ups at 120 ms one way
             * (15 % of them over a frame, against 4 % with 8)) */
            else if (key >= low && key - rb_ring_tag(0) > (u32)rerun_keep_back()) keep = 1;
            else if (key == low && rb_fast >= anchor_left) keep = 1;
            else if (every > 0 && key - rb_ring_tag(0) >= (u32)every) keep = 1;
            else {   /* (left out, unless a guest thread came or went since the newest state: a load is refused across that) */
                u32 alive, waiting, sleeping, nbusy; u64 busy[1];
                kernel_rb_census(c->thread, &alive, &waiting, &sleeping, busy, 0, &nbusy);
                keep = alive != rb_ring_threads(0);
                if (!keep) net_rerun_left++;
            }
            if (io_force_save && give_up_on()) { keep = 1; io_force_save = 0; }   /* (an event in this catch-up: the state after it) */
            if (keep) net_rerun_saved++;
        } else keep = rerun_save == 1 || (rerun_save != 0 && done % rerun_save == 0);
        if (keep && rerun_real) net_saves_real++;
        if (!keep) { rb_save_ms[0] = rb_save_ms[1] = rb_save_ms[2] = 0; return; }
    }
    /* A save only where a rollback could come back to it: a wrong guess at frame m loads a state tagged m - 1 or
     * before, so a state is needed at `key` only while the other player's pad for key + 1 hasn't come (it will be
     * guessed). When it has, no guess can go wrong before key + 2, whose own safe point saves if needed. The game
     * behind never guesses and saved every frame for nothing: some 9 ms a frame on PC 2 (GTX 1660 Ti), which ran at
     * about 20 ms a frame and held PC 1 back (twopc10, twopc14). SSBU_RB_NET_LAZY=0: a save every frame. */
    static int lazy = -1;
    if (lazy < 0) { const char *e = getenv("SSBU_RB_NET_LAZY"); lazy = !(e && *e == '0'); }
    /* (the pads come since the last frame first: at 40 ms round trip and delay 2 the peer's pad for key + 1 came some
     * 0.2 frame after this safe point, just too late to leave the save out - 24 of 1080 left out - though no guess
     * was ever wrong) */
    if (lazy && rb_fast <= 0 && net_mode == 2) net_receive(key);
    /* (round 4, the loop mode - the bench's: its pads were "received" only after the save below, so the safe point that
     * finds a wrong guess first saved the state built on it, 8 ms, and loaded an older one at once: two saves in every
     * tick with a rollback where a networked fight, which receives first (the line above), pays one. Now the loop
     * mode's arrivals come first too. SSBU_RB_LOOP_EARLY=0: as before, for the numbers up to round 3) */
    {   static int loop_early = -1;
        if (loop_early < 0) { const char *e = getenv("SSBU_RB_LOOP_EARLY"); loop_early = !(e && *e == '0'); }
        if (loop_early && lazy && rb_fast <= 0 && net_mode == 1) net_deliver(key, 0);
    }
    int skip_save = lazy && rb_fast <= 0 && net_remote_low() >= key + 1;   /* (every other player's: M7) */
    {   static int anchor = -1;   /* (SSBU_RB_RESYNC_ANCHOR, at net_resync) */
        if (anchor < 0) { const char *e = getenv("SSBU_RB_RESYNC_ANCHOR"); anchor = e && atoi(e) > 0 ? atoi(e) : 0; }
        if (anchor && skip_save && net_mode == 2 && rb_ring_count() > 0 && key >= rb_ring_tag(0) + (u32)anchor) { skip_save = 0; net_saves_anchor++; }
    }
    /* SSBU_RB_NET_SAVE_EVERY=<n> (default 2): a state at least every n-th logic frame while pads are guessed, not every
     * one. A wrong guess at m then loads the newest state at m - 1 or before (rb_ring_find): at most n - 1 frames more
     * run again, and only on a rollback, while a save is paid at every guessed frame (a save cost 6.7 ms on average,
     * 25 ms with the PC busy; a frame run again in a catch-up draws nothing). The ring then reaches n times as far back.
     * 1: a save at every guessed frame, as before. */
    static int save_every = -1;
    if (save_every < 0) {
        const char *e = getenv("SSBU_RB_NET_SAVE_EVERY");
        save_every = e && !strcmp(e, "auto") ? 0 : e && atoi(e) >= 1 ? atoi(e) : 2;
        if (save_every > 4) save_every = 4;
    }
    /* (2026-11-16) SSBU_RB_NET_SAVE_EVERY=auto (experimental): the spacing is chosen each second from what this PC
     * measured (net_save_spacing): the fewer saves the fewer frames that pay one, the more frames a rollback runs again.
     * Not the default: back-to-back pairs with the GPU busy (60 ms one way, saves 12-14 ms) gave as many frames shown
     * late with it as without, and more of them over 34 ms (121 against 34 in one pair, 35 against 111 in another). */
    int every = save_every ? save_every : net_save_every;
    if (!skip_save && lazy && every > 1 && rb_fast <= 0 && rb_ring_count() > 0 && rb_ring_tag(0) < key && key - rb_ring_tag(0) < (u32)every) {
        /* (not when a guest thread came or went since that state: a load is refused across it - "another number of
         * guest threads" - and a wrong guess after it would find no state it can load) */
        u32 alive, waiting, sleeping, nbusy; u64 busy[1];
        kernel_rb_census(c->thread, &alive, &waiting, &sleeping, busy, 0, &nbusy);
        if (alive == rb_ring_threads(0)) { skip_save = 1; net_saves_sparse++; }
        else net_saves_threads++;
    }
    /* (#181) One state per logic frame. The logic frame can stand still over several safe points (a slow motion, and
     * more often than that: a one-PC room match saved one logic frame 2 to 5 times in a row, about 100 times a fight),
     * and every such save took a slot of the ring (RBN_MAX_BACK + 3 states), which then held only 5 or 6 logic frames:
     * "419 418 417 417 416 416 416 415 414 413". A wrong guess 6 or 7 frames back found no state before it, was left
     * as it was (too deep), and that game went on from the guess: a desync with every pad alike on both PCs, most often
     * just after an analog push (the C-stick), which is guessed wrong frame after frame. The state kept is the logic
     * frame's first: any of them is a state before the next logic frame, whose pads only its run reads. A catch-up from
     * it runs the logic frame's still frames again too, and may end a frame or two behind; the next frames run as
     * usual. SSBU_RB_RING_SAME=1: a save at every safe point, as before. */
    static int ring_same = -1;
    if (ring_same < 0) { const char *e = getenv("SSBU_RB_RING_SAME"); ring_same = e && *e == '1'; }
    if (!skip_save && !ring_same && rb_fast <= 0 && rb_ring_count() > 0 && rb_ring_tag(0) == key) { skip_save = 1; net_saves_same++; }
    /* (a wrong guess not rolled back yet - this frame's, or a load refused before: a state now is built on it, and saving
     * it would push out the older states the rollback needs) */
    static int pending_save = -1;
    if (pending_save < 0) { const char *e = getenv("SSBU_RB_PENDING_SAVE"); pending_save = e && *e == '1'; }   /* (=1: saved all the same, as before) */
    /* (at most SSBU_RB_PENDING_MAX in a row, 8: a rollback that keeps failing must not stop the saves for good) */
    static int pending_max = -1, pending_run;
    if (pending_max < 0) { const char *e = getenv("SSBU_RB_PENDING_MAX"); pending_max = e && *e ? atoi(e) : 8; }
    if (!skip_save && !pending_save && rb_fast <= 0 && rbn_peek_mismatch() && rbn_peek_mismatch() <= key && pending_run < pending_max) { skip_save = 1; net_saves_pending++; pending_run++; }
    else if (!skip_save) pending_run = 0;
    /* (the catch-up's last frame: not saved when the catch-up kept a state of its own past the one it loaded - the newest
     * no later wrong guess can be before, L, above. The next frame saves by the rule above if its next pad is guessed: a
     * wrong guess at this frame's next one runs one frame more, and the catch-up, the frame the player waits for, is
     * spared a save of every page its frames wrote (7-9 ms at 120 ms one way). SSBU_RB_RERUN_LAST_SAVE=1: saved. Also when the
     * catch-up kept no state of its own (the default, above): the next frame saves; SSBU_RB_RERUN_LAST_DEFER=0: saved
     * then, as before.) */
    int caught_up;
    {   static int last_save = -1;
        if (last_save < 0) { const char *e = getenv("SSBU_RB_RERUN_LAST_SAVE"); last_save = e && *e == '1'; }
        static int last_defer = -1;
        if (last_defer < 0) { const char *e = getenv("SSBU_RB_RERUN_LAST_DEFER"); last_defer = !(e && *e == '0'); }
        if (catch_last && !skip_save && !last_save && rb_fast <= 0 && rb_ring_count() && (last_defer ? key - rb_ring_tag(0) <= (u32)rerun_keep_back() : rb_ring_tag(0) > catch_from) && rb_ring_tag(0) < key) {
            u32 alive, waiting, sleeping, nbusy; u64 busy[1];
            kernel_rb_census(c->thread, &alive, &waiting, &sleeping, busy, 0, &nbusy);
            if (alive == rb_ring_threads(0)) { skip_save = 1; net_saves_after_catch++; }
        }
        caught_up = catch_last; catch_last = 0;
    }
    if (io_force_save && rb_fast <= 0) { skip_save = 0; io_force_save = 0; }   /* (SSBU_RB_IO_BARRIER: the state after the event) */
    if (skip_save) { net_saves_skipped++; rb_save_ms[0] = rb_save_ms[1] = rb_save_ms[2] = 0; bn_mark("nosave", key); }
    else {
        rb_save_tag = key;
        double t0 = now_ms();
        bn_mark("save", key);
        int r = rb_save(c, frame);
        bn_mark(r == 2 ? "loaded" : "saved", key);
        if (r == 2) {
            rb_io_loaded();
            rb_load_anyframe = 0; lite_in_post = 1;
            logic_frame_loaded(); catch_total = pending_fast; rb_fast = pending_fast; catch_from = ld32(LOGIC_FRAME);
            catch_depth = (int)pending_fast; catch_n = 0; catch_at[0] = now_ms(); catch_load_ms = catch_at[0] - ring_load_t0;
            if (bn_on_ > 0) bn_load += catch_load_ms;
            if (first_load == 1) { first_load = 2; fprintf(stderr, "[rb] the fight's first rollback: the older state is back (%.1f ms)\n", catch_load_ms); fflush(stderr); }
            return;
        }
        if (rb_fast <= 0) { net_work(1, t0); if (bn_on_ > 0) bn_save += now_ms() - t0; }
        if (r == 1) net_saves_made++; else net_saves_refused++;
    }
    if (rb_fast > 0) return;
    if (net_mode == 2) {
        pace_frame(key, lf_new, now_ms());   /* (after the save: this PC's own saves are part of its frame) */
        /* this game's pad for the frame `delay` on; the peer's that came; ours to the peer; then the next
         * frame waits while it would run too far ahead of the peer's pads, or for the frame advantage */
        rbn_local(key, net_live == 1 ? net_live_pad : net_pad(net_local, key));
        u32 nw = rbn_local_newest();
        if (net_sent_at[nw & (RBN_RING - 1)] != nw) { net_sent_at[nw & (RBN_RING - 1)] = nw; net_sent_ms[nw & (RBN_RING - 1)] = now_ms(); }
        net_receive(key);
        net_compare(key);
        if (net_local == 0 && online_match) watch_give(key, 0);
        gen_step(key);
        if (early_send_on() == 1 && early_key && early_key + 1 == key) early_skipped++;   /* (SSBU_RB_EARLY_SEND: sent at the frame's first read) */
        else net_send(key);
        { u32 fiber_rb_sweep_fight(int busy); fiber_rb_sweep_fight(caught_up || rbn_peek_mismatch()); }   /* (hle_fiber.c SSBU_RB_FIBER_FIGHT: stacks no state has any more; busy: a rollback's last frame, or one waiting) */
        net_gone_check(key, 0);
        rb_io_gate(key);   /* (SSBU_RB_IO_BARRIER: a guest thread's irreversible event let go here) */
        if (!rbn_can_run(key + 1)) {
            net_waits++; pace_excused = 1;
            double w0 = now_ms(), last = w0;
            /* (10 min: two PCs a room apart, started by one person; but a player heard from this fight and quiet for
             * NET_GONE_MS, or whose fight is over, is gone and waited for no more: rb_net - v0.9) */
            int noted = 0;
            LongWait lw = {0}; lw_gap = 0; lw_p = lw_whom(); if (lw_p >= 0) lw = lw_look(lw_p);
            while (!rbn_can_run(key + 1) && now_ms() - w0 < 600000) {
                Sleep(1);
                net_receive(key);
                if (now_ms() - last > 16) { net_send(key); last = now_ms(); }   /* (our pads and acks again: the peer may be waiting too) */
                io_beat();   /* (SSBU_RB_IO_BARRIER: waiting for late pads, not blocked) */
                net_gone_check(key, now_ms() - w0);
                if (!noted && now_ms() - w0 > 1000 && net_wait_note_on()) { noted = 1; net_wait_note(key, 1); }   /* (SSBU_RB_WAIT_NOTE) */
            }
            if (noted) net_wait_note(key, 0);
            net_wait_ms += now_ms() - w0;
            lw_over(lw_p, &lw, key, now_ms() - w0); lw_p = -1;
            if (!rbn_can_run(key + 1)) fprintf(stderr, "[rb] net mode: no pads from the peer for 10 min (logic frame %u): going on with guesses\n", key);
        }
        if (net_hold_sleep < 0) { const char *e = getenv("SSBU_RB_NET_HOLD"); net_hold_sleep = e && !strcmp(e, "sleep"); }
        /* The time sync (2026-11-16, after GGPO's timesync.cpp and SSBU Arena's rb_timesync.c: hle_rb_net.c
         * rbn_sync_extra_ms): the game ahead runs a few ms a frame slower until half its lead is given back, the next
         * refreshes a little later (display_tick_stretch), instead of a whole refresh left out every few frames - a frame
         * shown twice, a hitch the player saw, both games taking turns. SSBU_RB_TS=frames (or SSBU_RB_NET_HOLD=sleep):
         * whole frames, as before. */
        if (net_ts_frames < 0) { const char *e = getenv("SSBU_RB_TS"); net_ts_frames = e && !strcmp(e, "frames"); }
        if (net_ts_frames || net_hold_sleep) {
            if (rbn_sync_wait(key + 1)) {
                net_sync_waits++; pace_excused = 1;
                if (net_hold_sleep) Sleep(16); else InterlockedIncrement(&rb_vsync_skip);
            }
        } else {
            if (net_watching) watch_catch_up(key);
            double ex = net_watching ? 0 : rbn_sync_extra_ms(key + 1, 1000.0 / 60);
            if (ex > 0) { pace_excused = 1; net_ts_n++; net_ts_ms += ex; if (display_tick_stretch(ex)) InterlockedIncrement(&rb_vsync_skip); }
        }
        if (S.frames % 60 == 1) perf_net_live();
        if (ap_nwin) ap_step(key, 0);
        {   static int odd_at = -1;   /* (SSBU_RB_TEST_FPMODE=<logic frame>[,<mode, hex>], tests: from that frame on every system call of a guest thread leaves that mode, as a driver would: kernel.c) */
            if (odd_at < 0) { const char *e = getenv("SSBU_RB_TEST_FPMODE"); odd_at = e && atoi(e) > 0 ? atoi(e) : 0; }
            if (odd_at && key >= (u32)odd_at && !fp_test_mode) {
                const char *m = strchr(getenv("SSBU_RB_TEST_FPMODE"), ',');
                fp_test_mode = (m ? (u32)strtoul(m + 1, NULL, 16) : FP_MODE_USUAL ? 0x9FC0u : 1u << 24) & FP_MODE_MASK;
                fprintf(stderr, "[rb] TEST: from logic frame %u on every system call leaves floating point mode %08x\n", key, fp_test_mode);
            }
        }
        fp_look(c->thread, "logic frame", key);
        if (S.frames % 60 == 0) {
            static int report_at = -1;   /* (SSBU_RB_REPORT_AT=<fight frames>, tests: the rollbacks' cost so far, once, that many frames in) */
            if (report_at < 0) { const char *ra = getenv("SSBU_RB_REPORT_AT"); report_at = ra && atoi(ra) > 0 ? atoi(ra) : 0; }
            /* (">=", once: the frame itself may be a catch-up's, which never comes here - round 5's first pairs missed it so) */
            static long long reported_at = -1, prof_from = -1;
            if (report_at && S.frames >= report_at && reported_at != report_at) { reported_at = report_at; rb_cost_report(); }
            if (report_at > 600 && S.frames >= 600 && S.frames < report_at && prof_from < 0) { prof_from = S.frames; rb_prof_reset(); }   /* (round 5: the profile from fight frame 600, past the state map's settling) */
            fprintf(stderr, "[rb] net sync, fight frame %lld (logic %u): frame advantage ours %d, the peer's %d; %lld holds (%lld refreshes left out), "
                    "%lld rollbacks, %lld waits for pads; ack round trip %.1f ms least this second, %.1f mean; pads sent in %lld messages, %.0f bytes on average, %lld at most\n",
                    S.frames, key, net_adv_ours, net_adv_peer, net_sync_waits, (long long)rb_vsync_skipped, net_rollbacks, net_waits,
                    net_rtt_min_s < 1e9 ? net_rtt_min_s : -1.0, net_rtt_n ? net_rtt_sum / net_rtt_n : -1.0,
                    net_msgs_s, net_msgs_s ? (double)net_bytes_s / net_msgs_s : 0.0, net_bytes_max_s);
            net_bytes_s = net_msgs_s = net_bytes_max_s = 0;
            /* (round 4: said each second, so a pair test stopped before the fight's end has its count too) */
            fprintf(stderr, "[rb] net compare, fight frame %lld: %u final frames compared with the other games so far (to logic frame %u), %lld of them DIFFERENT\n",
                    S.frames, net_checked >= net_key0 ? net_checked - net_key0 : 0, net_checked, (long long)net_desyncs);
            if (S.frames % 600 == 0)
                fprintf(stderr, "[rb] this game's player %d so far: %lld pad reads in this fight, %lld with input (the first at logic frame %u); "
                        "%lld hashes compared with the other games', %lld DIFFERENT\n",
                        net_local + 1, (long long)own_reads, (long long)own_live, own_live ? own_first : 0, net_checks, net_desyncs);
            fprintf(stderr, "[rb] net work, the last second: hashes %lld (%.1f ms, worst %.1f), saves %lld (%.1f ms, worst %.1f), fighter line %lld (%.1f ms, worst %.1f); "
                    "of them the game's getters %lld (%.1f ms), generator look-ups that asked Windows %lld (%.1f ms)\n",
                    net_w_n[0], net_w_ms[0], net_w_max[0], net_w_n[1], net_w_ms[1], net_w_max[1], net_w_n[2], net_w_ms[2], net_w_max[2],
                    rb_ff_get_n, rb_ff_get_ms, rb_rng_slow_n, rb_rng_slow_ms);
            if (S.frames % 600 == 0) { char m[768]; rb_ring_memory(m, sizeof m); fprintf(stderr, "[rb] ring memory, fight frame %lld: %s\n", S.frames, m); }
            if (S.frames % 600 == 0) {
                extern long long rb_we_n[4];
                fprintf(stderr, "[rb] rollbacks from the wait for the display, fight frame %lld: %lld when the buffer came, %lld inside the wait, of %lld rollbacks; %lld points looked at, %lld loads refused there\n",
                        S.frames, rb_we_n[0], rb_we_n[1], net_rollbacks, rb_we_n[2], rb_we_n[3]);
            }
            net_save_spacing(rb_save_count ? rb_save_parts[3] / (double)rb_save_count : 0, net_saves_made, net_saves_sparse, net_rollbacks, 0);
            if (rb_save_count) {
                double k = (double)rb_save_count;
                fprintf(stderr, "[rb] net saves, the last second: %lld, a save %.2f ms on average: parking the threads %.2f, GPU drain %.2f, memory %.2f, the rest %.2f; "
                        "%lld pages the GPU wrote meanwhile copied again (%lld log overruns); not waited for: %lld saves (%lld whose GPU work had run), "
                        "the GPU's bytes put in after them on %lld pages, %.2f ms waited for that later in all, %lld times the states dropped\n",
                        rb_save_count, rb_save_parts[3] / k, rb_save_parts[0] / k, rb_save_parts[1] / k, rb_save_parts[2] / k,
                        (rb_save_parts[3] - rb_save_parts[0] - rb_save_parts[1] - rb_save_parts[2]) / k, rb_save_gpu_pages, rb_save_gpu_overrun,
                        rb_gdef_saves, rb_gdef_inline, rb_gdef_pages, rb_gdef_wait_ms, rb_gdef_lost);
            }
            if (rb_load_count) {
                double k = (double)rb_load_count;
                fprintf(stderr, "[rb] net loads, the last second: %lld, a load %.2f ms on average: holding the threads %.2f, scratch stacks %.2f, GPU drain %.2f, "
                        "memory %.2f, undo and host state %.2f\n", rb_load_count, rb_load_parts[5] / k, rb_load_parts[0] / k, rb_load_parts[1] / k,
                        rb_load_parts[2] / k, rb_load_parts[3] / k, rb_load_parts[4] / k);
                memset(rb_load_parts, 0, sizeof rb_load_parts); rb_load_count = 0;
            }
            memset(rb_save_parts, 0, sizeof rb_save_parts); rb_save_count = 0; rb_save_gpu_pages = rb_save_gpu_overrun = 0; rb_gdef_saves = rb_gdef_inline = rb_gdef_pages = 0; rb_gdef_wait_ms = 0;
            memset(net_w_ms, 0, sizeof net_w_ms); memset(net_w_max, 0, sizeof net_w_max); memset(net_w_n, 0, sizeof net_w_n);
            rb_ff_get_ms = rb_rng_slow_ms = 0; rb_ff_get_n = rb_rng_slow_n = 0;
            net_rtt_min_s = 1e9;
        }
        if (pace_now.frames % 600 == 0) pace_line(key);
        pace_end_ms = now_ms();
        perf_frame_start();   /* (SSBU_RB_PERF) */
    } else {
        /* the pads that came; the next frame waits while it would run too far ahead of them */
        net_deliver(key, 0);
        if (!rbn_can_run(key + 1)) { net_waits++; net_deliver(key, 1); }
    }
    we_sp_key = key; we_sp_ok = 1;
    u32 m = rbn_take_mismatch();
    if (!m || m > key) { rb_release_held(); return; }
    int tl = 0;
    if (!net_resync_pending && test_case(0, "SSBU_RB_TEST_IGNORE", key, NULL)) {   /* (a resync's own rollback is never left out) */
        fprintf(stderr, "[rb] TEST: the wrong guess at logic frame %u left as it is (this game at %u)\n", m, key);
        rb_release_held(); return;
    }
    if (test_case(1, "SSBU_RB_TEST_REFUSE", key, &tl)) {
        fprintf(stderr, "[rb] TEST: the rollback for logic frame %u refused (this game at %u; %d more)\n", m, key, tl);
        rb_release_held(); rbn_put_mismatch(m); return;
    }
    if (test_case(2, "SSBU_RB_TEST_DROP", key, NULL)) { fprintf(stderr, "[rb] TEST: every state dropped (logic frame %u)\n", key); rb_release_held(); rb_ring_drop(); }
    net_rollback(c, frame, key, m);
}
/* The rollback for a wrong guess at logic frame m, this game at (or, from the wait for the display, about to reach) the
 * safe point of logic frame `key`: the newest state before m loaded, the frames up to `key` run again. Returns only when
 * no state was loaded. */
const char *rb_ring_never(int age);   /* (hle_rb_state.c) */
/* (SSBU_RB_GIVE_UP) why every state the rollback to m would try is refused for good; NULL: one can or may still be loaded */
static const char *no_state_ever(int age) {
    const char *first = NULL;
    if (!give_up_on()) return NULL;
    for (int k = age; k <= age + 3; k++) {
        u32 tag = rb_ring_tag(k);
        if (k > age && (!tag || tag < net_key0)) break;
        const char *why = rb_ring_never(k);
        if (!why) return NULL;
        if (!first) first = why;
    }
    return first;
}
static void net_rollback(Cpu *c, u64 frame, u32 key, u32 m) {
    u32 found = 0;
    int age = rb_ring_find(m - 1, &found);
    const char *never = age >= 0 ? no_state_ever(age) : NULL;
    if (never) {
        net_impossible++;
        int resync = net_resync_pending && m == net_resync_last;
        if (resync) { net_resync_pending = 0; if (net_resync_same > 0) net_resync_same--; net_resync_hopeless = m + 1; }   /* (as below) */
        /* the oldest state after the event, and the first wrong guess it is still in time for */
        u32 from = 0, again = 0, wrong = 0, last = 0;
        for (int k = age - 1; k >= 0 && !from; k--) if (!rb_ring_never(k)) from = rb_ring_tag(k);
        for (u32 f = m; f <= key; f++) {
            int w = 0;
            for (int p = 0; p < net_n && !w; p++) w = rbn_wrong(p, f);
            if (!w) continue;
            if (!resync && from && f > from && f < key + (frame != 0)) { again = f; break; }
            wrong++; last = f;
        }
        if (++net_too_deep <= 20)
            fprintf(stderr, "[rb] net mode: ROLLBACK IMPOSSIBLE: a wrong guess at logic frame %u (this game at %u, the newest state before it %u): refused for good, %s: given up at once; "
                    "%u frames stay as they ran on wrong pads (to %u), %s %u\n",
                    m, key, found, never, wrong, wrong ? last : m, again ? "the later ones run again from" : "the next state is", again ? again : from);
        if (again) { net_rollback(c, frame, key, again); return; }
        rb_release_held(); return;
    }
    if (age < 0) {   /* (#181: said, not left silently) */
        net_impossible++;
        if (net_resync_pending && m == net_resync_last) { net_resync_pending = 0; if (net_resync_same > 0) net_resync_same--; net_resync_hopeless = m + 1; }   /* (nothing ran again: no try; and none to that frame will run) */
        if (++net_too_deep <= 5)
            fprintf(stderr, "[rb] net mode: ROLLBACK IMPOSSIBLE: a wrong guess at logic frame %u found no state before it (this game at %u, the oldest state kept %u): "
                    "this game goes on from that guess; the hashes will show the games apart, and a resync can go back only as far as the states kept\n",
                    m, key, rb_ring_count() ? rb_ring_tag(rb_ring_count() - 1) : 0);
        rb_release_held(); return;
    }
    if (net_resync_pending && m == net_resync_last && net_resync_min && found < net_resync_min) {
        net_resync_pending = 0; net_resync_impossible++; if (net_resync_same > 0) net_resync_same--; net_resync_hopeless = m + 1;   /* (nothing ran again: no try; and none to that frame will run) */
        if (net_resync_impossible <= 5)
            fprintf(stderr, "[rb] net mode: RESYNC IMPOSSIBLE: no state kept from logic frame %u to %u, the frames both games last hashed alike (the newest before %u is %u): "
                    "the games go on apart\n", net_resync_min, m - 1, m, found);
        rb_release_held(); return;
    }
    int depth = (int)(key - found);
    net_extra += (long long)(m - 1 - found);   /* (frames run again only because no state was kept at m - 1) */
    if (net_resync_pending) { net_resync_pending = 0; net_resync_key = key; ap_resync_ran(m, found, key); }
    net_rollbacks++; net_rerun += depth; net_depth[depth < 15 ? depth : 15]++;
    /* (the hashes from the wrong guess on go; the frames before it ran on the pads they have now, and their run again
     * makes them bit for bit: their hashes stay, and the catch-up leaves them - a rollback from an older state, the
     * catch-up keeping no state of its own, cleared a third of the frames compared before) */
    /* (sound while a guess is the newest real pad before the frame, held - rbn_get: a frame before m is guessed again
     * alike. A guess made otherwise, a stick carried on, must clear from found + 1 again) */
    catch_hash_from = m;
    for (u32 f = m; f <= key; f++) if (f - net_key0 < 1u << 20) net_final[f - net_key0] = 0;
    ap_old(m, key);
    pending_fast = depth;
    ring_load_t0 = now_ms();
    bn_mark("load", m);
    {   static int profiled; const char *e = getenv("SSBU_RB_PROFILE");   /* (the sampling profiler, gated to the frames run again) */
        if (!profiled && e && atof(e) > 0) { profiled = 1; profile_start_gated(atof(e)); } }
    rb_hist_add(key, found, 0);
    rb_catchup = 1;
    if (!first_load) { first_load = 1; fprintf(stderr, "[rb] the fight's first rollback: from logic frame %u back to %u\n", key, found); fflush(stderr); }
    rb_load_age(c, frame, age);   /* (returns only if refused) */
    net_rollbacks--; net_rerun -= depth; net_depth[depth < 15 ? depth : 15]--;
    /* M7: refused (a thread on another fiber than at that save, even after waiting): an older state may have had
     * every thread where it is now. Up to 3 more, each a frame or so further back; the frames since go again. */
    for (int older = age + 1; older <= age + 3; older++) {
        u32 tag = rb_ring_tag(older);
        if (!tag || tag < net_key0) break;
        int d = (int)(key - tag);
        net_rollbacks++; net_rerun += d; net_depth[d < 15 ? d : 15]++; net_older++;
        for (u32 f = tag + 1; f <= key; f++) if (f - net_key0 < 1u << 20) net_final[f - net_key0] = 0;   /* (ap_old: from m, above. The frames before m are not hashed again: theirs stand) */
        pending_fast = d;
        rb_hist_add(key, tag, 1);
        rb_load_age(c, frame, older);   /* (returns only if refused) */
        net_rollbacks--; net_rerun -= d; net_depth[d < 15 ? d : 15]--; net_older--;
    }
    rb_catchup = 0;   /* (every load refused) */
    rb_release_held();
    rbn_put_mismatch(m);
}
/* ---- ROLLBACK FROM THE WAIT FOR THE DISPLAY (round 6; after SSBU Arena's WAITRB / GOCHECK) ------------------------------
 * A wrong guess was rolled back at the next safe point only. The main loop goes: safe point K-1, pads of K-1 read, the
 * frame's first part, the wait for a display buffer (some 12 ms of a 16.7 ms frame), the picture's commands handed to the
 * GPU (1.2 ms), safe point K. A pad that came during the wait waited for safe point K: by then the picture built on the
 * wrong guess was with the GPU, and the load had to wait for that drawing (2.8 ms on average) before it could put the
 * GPU's memory back. Now the pads that came are read when the display buffer is handed out (kernel.c calls rb_wait_point
 * after ipc_vi.c's DequeueBuffer, no lock held), and a wrong guess is rolled back from there: the GPU is idle (its queue
 * ran dry during the wait), the wrong picture is never drawn, and its 1.2 ms are not spent. The catch-up is the one a
 * safe point's rollback makes: the same state loaded, the same frames run again up to safe point K, where the game goes
 * on. The load does not ask where the main thread's stack is (rb_load_anyframe): the thread moves onto its scratch stack
 * and its whole stack is put back, wherever it was.
 * SSBU_RB_WAITEND=0: off (safe points only, as before). On by default since v0.5.0 (round 7).
 * SSBU_RB_WAITEND_MAXD=<n>: with it on, only a catch-up of at most n frames (counted as we_sp_key - m + 1; the stats' depth can read one more) is done from here (0, the default: any depth).
 * SSBU_RB_WAITRB=1 (net mode): also while the game waits for the buffer, each time it is told "would block" (at most
 * once every SSBU_RB_WAITRB_US, 250): the load and the frames run again then fall in the frame's idle time. In loop mode
 * (the bench) only with SSBU_RB_WAITRB=2: its pads "come" by frame, and a rollback in the wait would leave the bench's
 * tick (wait's end to next wait's start) with nothing of it. */
volatile LONG rb_vi_point;   /* (ipc_vi.c: 1 the buffer was handed out, 2 "would block") */
long long rb_we_n[4];    /* rollbacks from the buffer's arrival, from inside the wait; points looked at; loads refused there */
void rb_wait_point(Cpu *c) {
    static int on = -1, inwait = -1; static double gap_ms = 0.25;
    LONG kind = InterlockedExchange(&rb_vi_point, 0);
    if (perf_on > 0 && rb_fast <= 0 && GetCurrentThreadId() == S.thread) perf_frame_point();   /* (SSBU_RB_PERF: the frame's own work ends here) */
    if (on < 0) {
        const char *e = getenv("SSBU_RB_WAITEND"), *w = getenv("SSBU_RB_WAITRB"), *u = getenv("SSBU_RB_WAITRB_US");
        on = e && *e ? atoi(e) : 1; inwait = w && *w ? atoi(w) : 0;   /* (on by default since v0.5.0, round 7) */
        if (u && atof(u) > 0) gap_ms = atof(u) / 1000.0;
        if (getenv("SSBU_RB_TEST_IGNORE") || getenv("SSBU_RB_TEST_REFUSE") || getenv("SSBU_RB_TEST_DROP")) on = 0;   /* (those count safe points) */
    }
    if (!on || !rb_on || !S.in_fight || !net_mode || (net_mode == 2 && !net_armed) || rb_fast > 0 || rb_catchup || !we_sp_ok || !net_got || net_done) return;
    if (GetCurrentThreadId() != S.thread || c->thread != rb_main_kthread || net_resync_pending || ra_engaged) return;
    if (kind == 2) {
#ifdef SSBU_STORE_MARKS
        static long long looked;
        if (looked != S.points) { looked = S.points; rb_look_start(); }   /* (the wait for the display begins) */
#endif
        if (!(inwait >= 2 || (inwait == 1 && net_mode == 2))) return;
        static double last;
        double now = now_ms();
        if (now - last < gap_ms) return;
        last = now;
    }
    u32 key = we_sp_key + 1, lf = ld32(LOGIC_FRAME);
    if (lf != key && lf != we_sp_key) return;   /* (the logic frame stands still or jumped: left to the safe point) */
    rb_we_n[2]++;
    if (net_mode == 2) net_receive(we_sp_key); else net_deliver(key, 0);
    u32 m = rbn_peek_mismatch();
    if (!m || m > we_sp_key || net_resync_pending) return;   /* (only a guess a frame already ran on) */
    {   /* SSBU_RB_WAITEND_MAXD=<n>: roll back from here only when the catch-up is at most n frames; a deeper one is left to the safe point (0: no limit) */
        static int maxd = -1; if (maxd < 0) { const char *e = getenv("SSBU_RB_WAITEND_MAXD"); maxd = e && *e ? atoi(e) : 0; if (maxd < 0) maxd = 0; }
        if (maxd > 0 && (int)(we_sp_key - m + 1) > maxd) return;
    }
    m = rbn_take_mismatch();
    if (bn_on_ > 0) { bn_mark(kind == 2 ? "inwait" : "waitend-rb", key); if (kind != 2) bn_real_point(key); }
    rb_we_n[kind == 2]++;
    rb_load_anyframe = 1;
    net_rollback(c, 0, key, m);   /* (returns only if no state was loaded: the wrong guess is then the safe point's) */
    rb_load_anyframe = 0;
    rb_we_n[kind == 2]--; rb_we_n[3]++;
}

/* (rb_pad, in loop mode: both players' pads by logic frame) */
static int net_pad_for(u32 id, u32 key, u64 *buttons, i32 *lx, i32 *ly, i32 *rx, i32 *ry, i32 *lt, i32 *rt) {
    if (net_mode != 1 && net_mode != 2) return 0;
    if (net_mode == 2 && !net_armed) return 0;   /* (the controls screen's test fight: this PC's own pads) */
    if (!net_got) {   /* a fight's reads before its first safe point: they were live; now the bots' too (both from net_pad) */
        static int shown;
        if (shown < 16 && id < 2) {
            shown++;
            fprintf(stderr, "[rb] loop mode: pad read before the fight's first safe point: slot %u, logic frame %u, live %#llx %d,%d (lt %d rt %d)\n",
                    id, key, (unsigned long long)*buttons, *lx, *ly, *lt, *rt);
        }
        if ((int)id >= (net_mode == 2 ? net_n : 2)) return 0;
        RbnPad p = net_live == 1 ? (RbnPad){0} : net_pad((int)id, key);   /* (live: nothing held yet, in both games) */
        *buttons = p.buttons; *lx = p.lx; *ly = p.ly; *rx = p.rx; *ry = p.ry; *lt = p.lt; *rt = p.rt;
        return 1;
    }
    if (id < 8) { net_reads[id]++; net_last_key[id] = key; }
    if (net_mode == 2 && net_live == 1 && (int)id == net_local && rb_fast <= 0) {   /* (the controllers now: this game's next pad) */
        RbnPad l = {*buttons, (int16_t)*lx, (int16_t)*ly, (int16_t)*rx, (int16_t)*ry, (int16_t)*lt, (int16_t)*rt};
        net_live_pad = rbn_rest(l);
    }
    if (net_mode == 2 && (int)id == net_local && rb_fast <= 0) net_early_send(key);   /* (SSBU_RB_EARLY_SEND) */
    if ((int)id >= (net_mode == 2 ? net_n : 2)) return 0;
    RbnPad p = net_mode == 2 ? rbn_get((int)id, key, NULL) : id == 0 ? net_pad(0, key) : rbn_get(1, key, NULL);
    {   /* (tests, #389: SSBU_RB_TEST_SPLIT=<logic frame>[,<frames>]: on player 1's game, those frames
         * play player 1 with the stick full right, a pad the other game never gets, in every run until the first resync:
         * the games split there for real, and that resync's run again, with the pads both games have, joins them.
         * SSBU_RB_TEST_SPLIT_KEEP=1: in every run, resyncs' too - a cause no run again removes, as a name-tag list
         * read differently in one game was: the games split for good, and resyncs cannot join them) */
        static long split_at = -2, split_n = 12; static int split_keep;
        if (split_at == -2) { const char *e = getenv("SSBU_RB_TEST_SPLIT"); split_at = e && *e ? strtol(e, NULL, 0) : -1; if (e && strchr(e, ',')) split_n = strtol(strchr(e, ',') + 1, NULL, 0);
                              e = getenv("SSBU_RB_TEST_SPLIT_KEEP"); split_keep = e && *e == '1'; }
        if (split_at >= 0 && net_mode == 2 && net_local == 0 && id == 0 && (!net_resyncs || split_keep) && (long)key >= split_at && (long)key < split_at + split_n) {
            static int told; if (!told++) fprintf(stderr, "[rb] TEST: player 1 played with the stick right here alone, logic frames %ld to %ld\n", split_at, split_at + split_n - 1);
            p.lx = 32767;
        }
    }
    *buttons = p.buttons; *lx = p.lx; *ly = p.ly; *rx = p.rx; *ry = p.ry; *lt = p.lt; *rt = p.rt;
    net_last_pad[id] = p;
    return 1;
}

/* ---- M5 step 5: the handshake, in the menus (net mode) --------------------------------------------
 * Player 1's game proposes the match seed (SSBU_RB_SEED if set, for tests that must repeat; else from
 * the clock); player 2's takes the first one it hears and answers with it; once both have it, both set
 * the game's global generator from it at every safe point outside fights (savestates), so the match
 * set-up draws the same in both (step 3b). HELLO messages every 10 safe points until the fight; other
 * messages heard in the menus are dropped (the peer's pads come again in every message: nothing is
 * lost). The characters and the stage are still chosen by hand in both games; a match set up
 * differently shows as a desync on the fight's first frames, said as such (net_compare). */
/* The game's global xorshift128 (GLOBAL_GEN) set from the agreed seed. */
static void net_seed_global(const char *why) {
    const u64 g = GLOBAL_GEN;
    if (!hs_agreed || !readable(g, 16)) return;
    static int shown;
    if (shown < 4) {
        shown++;
        fprintf(stderr, "[rb] net mode: the global generator %#llx was %08x %08x %08x %08x; set from the agreed seed (%s)\n",
                (unsigned long long)g, ld32(g), ld32(g + 4), ld32(g + 8), ld32(g + 12), why);
    }
    u64 z = hs_seed ^ 0x5eed5eedull;
    for (int k = 0; k < 4; k++) {
        z += 0x9e3779b97f4a7c15ull;
        u64 y = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9ull; y = (y ^ (y >> 27)) * 0x94d049bb133111ebull; y ^= y >> 31;
        st32(g + 4ull * k, (u32)y | (k == 0));
    }
}
/* (M7: one hello to each game this one talks to - the host to each player, the others to the host - each with the
 * echo of that game's clock) */
static void net_hello_send(void) {
    if (net_watching) { rbw_ask(watch_host, watch_key); return; }   /* (a watcher asks player 1's game for the match's set-up) */
    for (int p = 0; p < net_n; p++) {
        if (p == net_local || (net_local != 0 && p != 0)) continue;
        RbnHello h = {net_local, RBN_VERSION, hs_agreed, 0, (net_local == 0 && hs_delay_ready) || hs_agreed ? hs_seed : 0};
        if (net_local == 0) { h.players = net_n; h.assign = p + 1; }   /* (Host/Join: its number, every time) */
        if (net_local < 0) {   /* (a joiner with no number yet: its join id) */
            if (!hs_join_id) { LARGE_INTEGER t; QueryPerformanceCounter(&t); hs_join_id = net_mix((u64)t.QuadPart, (u64)GetCurrentProcessId()) | 1; }
            h.seed = hs_join_id;
        }
        if (net_local == 0 && hs_delay_ready) { h.input_delay = net_delay + 1; h.delay_how = net_delay_how; }
        h.runs = rb_runs();
        if (auto_v5_on()) h.cost = 1 + auto_v5_bump();   /* (0.6.0 Auto v5: what this PC's rollback cost adds, for the host) */
        u64 now = now_us();
        h.t = now;
        if (hs_peer_t[p]) { h.echo = hs_peer_t[p]; h.hold = (u32)(now - hs_peer_t_at[p]); }
        u8 out[RBN_HELLO_BYTES];
        size_t k = rbn_hello_build(out, sizeof out, &h);
        if (k) rbl_send_to(p, out, (int)k);
    }
}
static void net_hello(int now) {
    static long long n;
    static int bad_version;
    if (net_pending) {   /* (R7, relay,auto: no hello before this game knows its number) */
        int p = rbl_relay_number();
        if (p < 0) return;
        net_pending = 0; net_local = p;
        if (p == 0) { rbl_players(net_n); fprintf(stderr, "[rb] net mode: %d players (SSBU_RB_NET_PLAYERS)\n", net_n); }
    }
    if (!hs_seed && net_local == 0) {
        const char *sd = getenv("SSBU_RB_SEED");
        if (sd && *sd) hs_seed = strtoull(sd, NULL, 0);
        else {
            LARGE_INTEGER t; QueryPerformanceCounter(&t);
            hs_seed = net_mix((u64)t.QuadPart, ((u64)GetCurrentProcessId() << 32) ^ (u64)time(NULL));
        }
        if (!hs_seed) hs_seed = 1;
        fprintf(stderr, "[rb] handshake: this game (player 1) proposes the match seed %016llx\n", (unsigned long long)hs_seed);
    }
    if (net_local == 0 && !hs_delay_ready) {   /* (the seed goes out with the delay, not before) */
        /* (M7: every other player measured, each over HS_RTT_MS at least; the delay from the longest of their trips:
         * two players' pads meet at the host, each about half its own trip away from it) */
        int ready = net_delay >= 0;
        double worst = 0;
        if (!ready) {
            ready = 1;
            for (int p = 1; p < net_n; p++) {
                /* (an Online match is set up on both games at once: its handshake measures for 1.5 s, not 5) */
                if (hs_rtt_n[p] < (net_online ? 20 : HS_RTT_SAMPLES) || now_ms() - hs_rtt_t0[p] < (net_online ? 1500.0 : HS_RTT_MS)) { ready = 0; break; }
                if (hs_rtt_min[p] > worst) worst = hs_rtt_min[p];
            }
        }
        if (ready) {
            if (net_delay < 0) {
                /* (every mode the same rule since 2026-11-24: the one-way trip less two, hle_rb_net.c - the old per-30 ms
                 * rule, rbn_delay_for_rtt, gave 8 at 130 ms one way where 6 plays without waits, NET130 sweep) */
                net_delay = rbn_online_delay_for_rtt(worst);
                {   /* (SSBU_RB_DELAY_RULE=online, tests: the Online mode's rule on the direct link or the relay too - two games
                     * on one PC under SSBU_NET_SIM choose their delay as an Online match would) */
                    const char *r = getenv("SSBU_RB_DELAY_RULE");
                    if (r && !strcmp(r, "online")) net_delay = rbn_online_delay_for_rtt(worst);
                }
                char t[200] = ""; size_t k = 0;
                for (int p = 1; p < net_n; p++) k += snprintf(t + k, sizeof t - k, "%s player %d %.1f ms", p > 1 ? "," : "", p + 1, hs_rtt_min[p]);
                fprintf(stderr, "[rb] handshake: round trips (the least of %d over 5 s or more):%s; the longest %.1f ms: input delay %d%s\n", HS_RTT_SAMPLES, t, worst, net_delay,
                        auto_v5_on() ? " by the 0.5.x rule (Auto v5 below)" : " (0.5.x rule: SSBU_RB_AUTO_DELAY_V5=0)");
                if (auto_v5_on()) {   /* (0.6.0) Auto v5, SSBU Arena's rule (above auto_v5_on) */
                    long eff_worst = 0; int bump = auto_v5_bump(), bump_own = bump; char u[240] = ""; size_t ku = 0;
                    for (int p = 1; p < net_n; p++) {
                        int kk = hs_rtt_ring_n[p] < RBAD_V3_WINDOW ? hs_rtt_ring_n[p] : RBAD_V3_WINDOW;
                        long p90 = rbad_p90_us(hs_rtt_ring[p], kk), p50 = rbad_p50_us(hs_rtt_ring[p], kk);
                        if (p90 < 0) p90 = (long)(hs_rtt_min[p] * 1000.0 + 0.5);
                        long eff = rbad_v4_eff_us(p50, p90); if (eff > eff_worst) eff_worst = eff;
                        int pc = hs_peer_cost[p] >= 1 ? hs_peer_cost[p] - 1 : -1; if (pc > bump) bump = pc;
                        ku += snprintf(u + ku, sizeof u - ku, "%s player %d p50 %.1f p90 %.1f ms (%d), cost +%s", p > 1 ? ";" : "", p + 1, p50 / 1000.0, p90 / 1000.0, kk,
                                       pc < 0 ? "? (an older game)" : pc == 0 ? "0" : pc == 1 ? "1" : "2");
                        if (ku >= sizeof u) ku = sizeof u - 1;
                    }
                    int v4 = rbad_v4_frames(eff_worst, 1000), old = net_delay;
                    net_delay = rbn_auto_v5_delay(eff_worst, bump, old);   /* (hle_rb_net.c: the larger of v5 and the 0.5.x rule, then one frame less) */
                    fprintf(stderr, "[rb] handshake: input delay Auto v5 (SSBU Arena's rule, SSBU_RB_AUTO_DELAY_V5=1):%s; covered %.1f ms -> v4 %d, + %d for the rollback cost (this PC +%d) -> %d (at most %d%s%s)\n",
                            u, eff_worst / 1000.0, v4, bump, bump_own, net_delay, RBAD_V4_MAX, old > v4 + bump && old > RBAD_V4_MAX ? ", the 0.5.x rule's higher delay kept" : "", rbn_auto_less1() ? "; then one frame less, at least 2: SSBU_RB_AUTO_DELAY_LESS1=1" : "");
                }
                net_delay_how = NET_DELAY_AUTO;
            } else { fprintf(stderr, "[rb] handshake: input delay %d (set)\n", net_delay); net_delay_how = NET_DELAY_FIXED; }
            hs_delay_ready = 1;
        }
    }
    static u8 buf[2048];
    int len;
    while ((len = rbl_recv(buf, sizeof buf)) > 0) {
        RbnHello h;
        if (net_rules_take(buf, len)) continue;
        if (net_ready_take(buf, len)) continue;
        if (net_pre_take(buf, len)) continue;
        if (net_menu_take(buf, len)) continue;
        if (net_left_take(buf, len)) continue;   /* (outside fights: only the sudden death's hold minds it) */
        if (net_choice_take(buf, len)) continue;
        if (!rbn_hello_parse(buf, (size_t)len, &h)) continue;   /* (the peer's pads from a fight it is already in: they come again) */
        if (h.version != RBN_VERSION) {
            if (!bad_version++) fprintf(stderr, "[rb] handshake: the peer speaks version %d, this game %d: no agreement (both PCs need the same build)\n", h.version, RBN_VERSION);
            continue;
        }
        if (!net_hello_heard(&h)) continue;
        if (net_local > 0 && h.player == 0 && h.seed && h.seed != hs_seed && h.input_delay) {
            int was = net_delay;
            hs_seed = h.seed; hs_agreed = 1;
            net_delay = h.input_delay - 1; hs_delay_ready = 1; net_delay_how = h.delay_how;
            if (h.players >= 2 && h.players <= RBN_PLAYERS) net_n = h.players;   /* (M7: how many play, from the host) */
            if (net_local >= net_n) fprintf(stderr, "[rb] handshake: the host plays %d players, but this PC is set up as player %d: start it as player 2-%d\n",
                                            net_n, net_local + 1, net_n);
            fprintf(stderr, "[rb] handshake: took player 1's match seed %016llx, input delay %d, %d players%s\n", (unsigned long long)hs_seed, net_delay, net_n,
                    was >= 0 && was != net_delay ? " (this PC was set to another delay: player 1's counts)" : "");
        }
        if (net_local == 0 && h.player >= 1 && h.player < net_n && h.seed && h.seed == hs_seed && !hs_agreed_by[h.player]) {
            hs_agreed_by[h.player] = 1;
            int all = 1;
            for (int p = 1; p < net_n; p++) all &= hs_agreed_by[p];
            fprintf(stderr, "[rb] handshake: player %d has the match seed%s\n", h.player + 1, all ? ": every player has it, agreed" : "");
            if (all) hs_agreed = 1;
        }
    }
    if (n++ % 10 && !now) return;
    net_hello_send();
}
/* At a match set-up (player 1's record built): wait for the seed to be agreed, up to 10 min, hellos going
 * out and coming in. The handshake ran only while both games were in the menus: a game whose fight was
 * set up before the other had started never agreed (twopc4-7: one PC set up first, the other started a
 * room away), so the two began from different seeds and on different sides. */
/* A CHOICE from the peer: kept (the newest), and ours sent back (it may be waiting for it). 1: it was one. */
static int net_choice_take(const u8 *buf, int len) {
    RbnChoice c;
    if (!rbn_choice_parse(buf, (size_t)len, &c)) return 0;
    if (c.player == net_local || c.player >= net_n) return 1;
    if (rbl_accept(c.player) < 0) return 1;
    if (net_local == 0) for (int k = 1; k < net_n; k++) if (k != c.player) rbl_send_to(k, buf, len);   /* (the host passes it on: M7) */
    RbnChoice cmp = c; cmp.ask = 0;
    if (!ch_have_peer[c.player] || memcmp(&cmp, &ch_peer[c.player], sizeof cmp))
        fprintf(stderr, "[rb] handshake: player %d's choice came: ui_chara %016llx, colour %d%s%s\n", c.player + 1, (unsigned long long)c.chara, c.colour,
                c.has_stage ? ", and the stage" : "", c.gc ? " (a GameCube controller: its slot is one here too)" : "");
    int ask = c.ask;
    c.ask = 0;
    ch_peer[c.player] = c; ch_have_peer[c.player] = 1;
    if (net_local == 0 && c.player == 1) { u8 out[RBN_CHOICE_BYTES]; size_t k = rbn_choice_build(out, sizeof out, &c); if (k) rbw_host_blob(8, out, (int)k); }
    if (ask) net_choice_send(0);   /* (only when asked: two games answering every answer ping-ponged some 30 000 messages, twopc11) */
    return 1;
}
static void net_choice_send(int ask) {
    if (!ch_have_mine) return;
    u8 out[RBN_CHOICE_BYTES];
    ch_mine.ask = ask;
    size_t k = rbn_choice_build(out, sizeof out, &ch_mine);
    if (k) rbl_send(out, (int)k);
    if (net_local == 0) { RbnChoice mine = ch_mine; mine.ask = 0; k = rbn_choice_build(out, sizeof out, &mine); if (k) rbw_host_blob(7, out, (int)k); }
}
/* ---- name tags (version 10) ------------------------------------------------------------------------------------
 * The save's name tags are a list of 0xF7D8-byte slots (the save at 0x13ac8; the game keeps two copies in memory,
 * found by searching: heap addresses). A slot's head (RBN_TAG_BYTES): used u32 (0/1), the name's hash u32 (an empty
 * slot: 0x811c9dc5, FNV-1a's basis), its length u32 (up to 10), the name in UTF-16 (10), then the tag's controls and
 * settings. A panel picks one as + 0x214 = slot + 1 (0: none; tag research, 10-31: the first slot's tag -> 1, the second's -> 2).
 * A tag's controls turn the same pads into other moves, so every game must play a player with the same tag: each game
 * sends its own player's tag head with its choice, and the others write it into a free slot of their list (both
 * copies) for the match and point that player's panel at it. The slots are put back as they were once the match is
 * over (character select again, or the next set-up): a friend's tag is never kept in this PC's list. */
#define TAG_STRIDE 0xF7D8ull
#define TAG_EMPTY_HASH 0x811c9dc5u
#define TAG_MAX_SLOTS 128
#define TAG_SLOTS 60
u32 kernel_rb_regions(u64 (*out)[2], u32 max);
static u64 tag_list[2]; static int tag_lists, tag_slots;   /* (the copies' first slots; slots in each) */
static struct { u64 at; u8 *was; } tag_kept[2 * RBN_PLAYERS]; static int tag_nkept;
static u32 tag_mine_slot;                  /* (this game's player's tag: its slot + 1 here) */
static u32 tag_given[RBN_PLAYERS];         /* (each player's panel + 0x214 this set-up, once worked out) */
static int tag_slot_looks(u64 a);
static int tag_slot_ok(u64 a) { return readable(a, RBN_TAG_BYTES) && tag_slot_looks(a); }
/* (0.6.3) tag_find's search, inside a run it has already asked about ([lo, hi), committed and readable): the slot's
 * looks alone, without one more VirtualQuery per slot (some 5 ms each over write-watched areas: a list's walk back and
 * count asked ~120 of them). The same answer: the run's own query is stricter than readable()'s. */
static int tag_slot_ok_in(u64 a, u64 lo, u64 hi) {
    return a >= lo && a + RBN_TAG_BYTES <= hi && a + RBN_TAG_BYTES > a ? tag_slot_looks(a) : tag_slot_ok(a);
}
static int tag_slot_looks(u64 a) {
    u32 used = ld32(a), hash = ld32(a + 4), len = ld32(a + 8);
    /* (every slot, used or not, holds a control layout at + 0x24 - the default one when empty: blank memory doesn't) */
    int controls = 0;
    for (u32 k = 0x24; k < 0x34; k++) controls |= ld8(a + k);
    if (!controls) return 0;
    /* (the rest lenient: a deleted tag's slot looked otherwise in one game's memory than in the save, so that game found
     * its list two slots late - gc4, gc6, desyncs; the control layout keeps blank memory out, gc5) */
    (void)hash;
    return used <= 1 && len <= 10;
}
/* A slot that holds a real tag: used, named. (Used is the slot's first byte, as the game reads it - main+0x18c2310:
 * ld8, not the word: the word's other bytes are not the flag.) */
static int tag_slot_named(u64 a) {
    if (!readable(a, RBN_TAG_BYTES) || ld8(a) != 1) return 0;
    u32 len = ld32(a + 8);
    if (len > 10) return 0;
    if (len < 1) return 0;
    for (u32 k = 0; k < len; k++) if (!ld8(a + 12 + 2 * k)) return 0;
    return 1;
}
/* The list the game itself reads (13.0.5): P = **0x7105314510, the list = ***(P + 0x58), a slot k at list + k * 0xF7D8
 * for k up to 60 - k 0 the no-name controls, k n the tag a panel names as + 0x214 = n (main+0x18c2b00, +0x19655f0;
 * P's first byte set, the game plays everyone with the fixed set at 0x7105314518 instead: logged). 0 if the chain isn't
 * there or its no-name slot holds no control layout; the other slots are only counted for the log (a save whose
 * slots look odd is what this is for). The search below guessed where the list starts from the slots'
 * looks, and a save whose slots looked otherwise put the start a few slots off (v0.4.1, a player's 56 slots): his own
 * no-name controls weren't sent and the others' tags went into slots the game doesn't read for them - the same pads
 * played with other controls on each PC, a desync at the first input they map differently. */
#define TAG_ROOT 0x7105314510ull
static int tag_from_game;   /* (tag_list[0] is the game's own list, slot 1) */
static u64 tag_game_list(int *layouts, int *flags) {
    if (!readable(TAG_ROOT, 8)) return 0;
    u64 p = ld64(TAG_ROOT);
    if (!readable(p, 8) || !readable((p = ld64(p)) + 0x58, 8)) return 0;
    *flags = ld8(p) | ld8(p + 1) << 8;
    u64 q = ld64(p + 0x58);
    if (!readable(q, 8) || !readable((q = ld64(q)), 8)) return 0;
    q = ld64(q);
    if (q < 0x40 || !readable(q - 0x40, 0x40 + TAG_STRIDE * (TAG_SLOTS + 1))) return 0;
    *layouts = 0;   /* (every slot holds a control layout, the default one when empty: blank memory doesn't) */
    int first = 0;
    for (int k = 0; k <= TAG_SLOTS; k++) {
        int controls = 0;
        for (u32 b = 0x24; b < 0x34; b++) controls |= ld8(q + TAG_STRIDE * (u64)k + b);
        *layouts += controls != 0;
        if (!k) first = controls;
    }
    return first ? q : 0;
}
/* The other copy, found by the search at s (any slot of it), lined up with the game's list g: the shift that makes
 * the 0x40 bytes before the no-name slot and all 61 slots' heads the same as g's, if exactly one does; else 0. */
static u64 tag_line_up(u64 s, u64 g) {
    u64 found = 0;
    for (int d = -TAG_SLOTS - 1; d <= TAG_SLOTS + 1; d++) {
        u64 t = s + (u64)((i64)d * (i64)TAG_STRIDE) - TAG_STRIDE;   /* (its no-name slot) */
        if (t + TAG_STRIDE * (TAG_SLOTS + 1) > g - 0x40 && t - 0x40 < g + TAG_STRIDE * (TAG_SLOTS + 1)) continue;   /* (g itself) */
        /* (the cheap look first: the whole span's readable() can be many regions between fights) */
        if (t < 0x40 || !readable(t - 0x40, 0x40 + RBN_TAG_BYTES) || memcmp(G2H(t - 0x40), G2H(g - 0x40), 0x40 + RBN_TAG_BYTES)) continue;
        if (!readable(t - 0x40, 0x40 + TAG_STRIDE * (TAG_SLOTS + 1))) continue;
        int k = 0;
        while (k <= TAG_SLOTS && !memcmp(G2H(t + TAG_STRIDE * (u64)k), G2H(g + TAG_STRIDE * (u64)k), RBN_TAG_BYTES)) k++;
        if (k <= TAG_SLOTS) continue;
        if (found) return 0;   /* (two shifts fit: unsure) */
        found = t + TAG_STRIDE;
    }
    return found;
}
/* Both copies by the game's own pointers (13.0.5; the same chains in six memories): its own list as tag_game_list has it, and the
 * other in its save data D = *(*(*0x710593b7e8 + 0xb0) + 0x5a0), the no-name slot at D + 0x42f0. Read by the kernel's table of the
 * memory (kernel_read64), some 0.1 ms: a question to Windows costs 35-70 ms over the game's heap, and the search below with
 * its lining up asked for 2-6 s of them, a black screen at the first online set-up. The other copy counts only if its 61 heads
 * and what is before them are the game's list's, as tag_line_up asks; else all is searched for as before.
 * SSBU_RB_TAG_FIXED=0: always searched for. */
#define TAG_ROOT2 0x710593b7e8ull
static u64 tag_step(u64 a) { u64 v; return a && kernel_read64(a, &v) ? v : 0; }
static int tag_same(u64 t, u64 g) {
    if (t < 0x40 || g < 0x40 || t == g) return 0;
    int controls = 0;   /* (the game's no-name slot holds some, as tag_game_list asks) */
    for (int k = 0; k <= TAG_SLOTS; k++)
        for (int o = k ? 0 : -0x40; o < RBN_TAG_BYTES; o += 8) {
            u64 x, y, at = TAG_STRIDE * (u64)k + (u64)(i64)o;
            if (!kernel_read64(t + at, &x) || !kernel_read64(g + at, &y) || x != y) return 0;
            if (!k && o == 0x28) controls = y != 0;
        }
    return controls;
}
static int tag_find_fixed(void) {
    const char *e = getenv("SSBU_RB_TAG_FIXED");
    if (e && *e == '0') return 0;
    double t0 = now_ms();
    u64 p = tag_step(tag_step(TAG_ROOT)), g = p ? tag_step(tag_step(tag_step(p + 0x58))) : 0;
    u64 q = tag_step(TAG_ROOT2);
    q = q ? tag_step(q + 0xb0) : 0;
    q = q ? tag_step(q + 0x5a0) : 0;
    if (!g || !q || !tag_same(q + 0x42f0, g)) {
        fprintf(stderr, "[rb] name tags: the game's pointers do not lead to two copies of the list alike (%#llx, %#llx): searched for\n", (unsigned long long)g, (unsigned long long)q);
        return 0;
    }
    tag_list[0] = g + TAG_STRIDE; tag_list[1] = q + 0x42f0 + TAG_STRIDE;
    tag_lists = 2; tag_slots = TAG_SLOTS; tag_from_game = 1;
    fprintf(stderr, "[rb] name tags: both copies of the list by the game's pointers (%#llx, %#llx), in %.2f ms\n", (unsigned long long)tag_list[0], (unsigned long long)tag_list[1], now_ms() - t0);
    return 1;
}
/* (both copies: the game's own (tag_game_list), and the other from any empty slot's head: back to the first slot, then
 * counted, some 200 ms; without the game's list, both from the search) */
static void tag_find(void) {
    if (tag_lists || tag_find_fixed()) return;
    int layouts = 0, flags = 0;
    u64 game = tag_game_list(&layouts, &flags);
    if (game) { tag_list[0] = game + TAG_STRIDE; tag_slots = TAG_SLOTS; tag_from_game = 1; }
    u64 seen[2] = {0, 0}; int nseen = 0, seen_slots = 0;
    static u64 reg[16384][2];
    u32 nr = kernel_rb_regions(reg, 16384); if (nr > 16384) nr = 16384;
    static const u8 head[12] = {0, 0, 0, 0, 0xc5, 0x9d, 0x1c, 0x81, 0, 0, 0, 0};
    double t0 = now_ms();
    /* (0.6.3) The search takes 0.1-20 s on players' PCs (0.6.2: in 87 of 146 freeze reports, 75 PCs, the game's thread
     * was here, the first online set-up of a session): a known wait, not a freeze - no freeze report and minidump
     * written in the middle of it. SSBU_RB_TAG_WATCHDOG=1: watched as before. */
    int wd_paused = !(getenv("SSBU_RB_TAG_WATCHDOG") && atoi(getenv("SSBU_RB_TAG_WATCHDOG")) == 1);
    if (wd_paused) watchdog_pause(1);
    for (u32 r = 0; r < nr && nseen < 2; r++)
        for (u64 a = reg[r][0], end = reg[r][0] + reg[r][1]; a < end && nseen < 2;) {
            MEMORY_BASIC_INFORMATION mi;
            if (!VirtualQuery(G2H(a), &mi, sizeof mi)) break;
            u64 run_end = H2G((u8 *)mi.BaseAddress + mi.RegionSize);
            if (run_end > end) run_end = end;
            int ok = mi.State == MEM_COMMIT && (mi.Protect & (PAGE_READWRITE | PAGE_READONLY)) && !(mi.Protect & PAGE_GUARD);   /* (read-only too: the state map's cold pages, kept so between fights; only read here) */
            const u8 *lo = (const u8 *)G2H(a), *he = (const u8 *)G2H(run_end);
            for (const u8 *q = lo + 4; ok && q + 8 <= he && nseen < 2; q++) {
                q = memchr(q, 0xc5, (size_t)(he - q));
                if (!q || q + 8 > he) break;
                if (memcmp(q - 4, head, 12)) continue;
                u64 s = H2G(q - 4), rlo = H2G(lo), rhi = run_end;
                if (((s - rlo) & 3) || !tag_slot_ok_in(s, rlo, rhi)) continue;
                while (s >= TAG_STRIDE && tag_slot_ok_in(s - TAG_STRIDE, rlo, rhi)) s -= TAG_STRIDE;
                int n = 0;
                while (n < TAG_MAX_SLOTS && tag_slot_ok_in(s + TAG_STRIDE * (u64)n, rlo, rhi)) n++;
                /* (always 60 slots, and the list's end is sure: the no-name slot just before it can pass for an empty one - its
                 * first word is whatever the save holds - which would put every tag's number one off) */
                if (n > TAG_SLOTS) { s += TAG_STRIDE * (u64)(n - TAG_SLOTS); n = TAG_SLOTS; }
                if (n < 40 || (nseen && s == seen[0])) { q = (const u8 *)G2H(s + TAG_STRIDE * (u64)n) - 1; if (q < lo + 4 || q >= he) break; continue; }
                seen[nseen++] = s;
                if (!seen_slots || n < seen_slots) seen_slots = n;
                q = (const u8 *)G2H(s + TAG_STRIDE * (u64)n) - 1;
                if (q < lo + 4 || q >= he) break;
            }
            a = run_end;
        }
    if (game) {
        tag_lists = 1;
        for (int i = 0; i < nseen && tag_lists < 2; i++) {
            u64 other = tag_line_up(seen[i], game);
            if (other) tag_list[tag_lists++] = other;
        }
        if (wd_paused) { watchdog_pause(0); wd_paused = 0; }
        fprintf(stderr, "[rb] name tags: the game's list at %#llx (%d slots after its no-name controls, %d of the 61 with a control layout; "
                "its flags %04x); the search found %d (%#llx, %#llx, %d slots): %d copies used (%#llx, %#llx), in %.0f ms\n",
                (unsigned long long)game, TAG_SLOTS, layouts, flags, nseen, (unsigned long long)seen[0],
                (unsigned long long)seen[1], seen_slots, tag_lists, (unsigned long long)tag_list[0], (unsigned long long)tag_list[1], now_ms() - t0);
    } else {
        if (wd_paused) { watchdog_pause(0); wd_paused = 0; }
        for (int i = 0; i < nseen; i++) tag_list[i] = seen[i];
        tag_lists = nseen; tag_slots = seen_slots;
        fprintf(stderr, "[rb] name tags: %d copies of the list found (%#llx, %#llx), %d slots, in %.0f ms (the game's own list not readable)\n", tag_lists,
                (unsigned long long)tag_list[0], (unsigned long long)tag_list[1], tag_slots, now_ms() - t0);
    }
    for (int k = 0; k < 3 && tag_lists > 0; k++) {   /* (the first slots' heads: if a slot ever looks odd again) */
        u64 s = tag_list[0] + TAG_STRIDE * (u64)k;
        fprintf(stderr, "[rb] name tags: slot %d: used %u, hash %08x, length %u, controls %02x %02x %02x %02x\n", k, ld32(s), ld32(s + 4), ld32(s + 8),
                ld8(s + 0x24), ld8(s + 0x25), ld8(s + 0x26), ld8(s + 0x27));
    }
    if (!tag_lists) tag_lists = -1;   /* (not again this run) */
}
static void tag_name(const u8 *head, char *out, int cap) {   /* (for the log: the name in ASCII, ? for the rest) */
    u32 len = head[8] | head[9] << 8; int k = 0;
    for (u32 i = 0; i < len && i < 10 && k < cap - 1; i++) { u8 lo = head[12 + 2 * i], hi = head[13 + 2 * i]; out[k++] = !hi && lo >= 32 && lo < 127 ? (char)lo : '?'; }
    out[k] = 0;
}
/* This game's player's tag (its panel's + 0x214) into its choice. */
/* (v0.9.7) A player without a tag plays with its PC's "no name" controls, which a player can change too: the others
 * played it with theirs - the same C-stick push a tilt on its own PC and a smash on another (a match over the internet, 11-01). The no-name set
 * is a slot like a tag's, just before the list (the save: 0x42f0, the list 0x13ac8, one TAG_STRIDE apart; its controls
 * at + 0x24 as a tag's). It goes as a tag named after the player ("P2"), which the others put in a free slot for the
 * match as any tag; this game keeps playing it without one. SSBU_RB_TEST_NONAME_DEFAULT=1 (tests, two games on one PC,
 * one save): this game's no-name controls set to the defaults for the match, as on a PC whose player never changed them. */
static int tag_noname(u8 *head) {
    tag_find();
    if (tag_lists <= 0) return 0;
    u64 nn = tag_list[0] - TAG_STRIDE;
    /* (told by the empty name and its controls: the slot's first word is no flag here - 0xaa000301 in one save - so not tag_slot_ok) */
    int controls = 0;
    if (readable(nn, RBN_TAG_BYTES)) for (u32 k = 0x24; k < 0x34; k++) controls |= ld8(nn + k);
    /* (the game's own list: its slot 0 is the no-name set whatever its name fields hold) */
    if (!controls || (!tag_from_game && (ld32(nn + 4) != TAG_EMPTY_HASH || ld32(nn + 8) != 0))) { fprintf(stderr, "[rb] name tags: the no-name controls aren't before the list here: not sent\n"); return 0; }
    static int test = -1;
    if (test < 0) { const char *e = getenv("SSBU_RB_TEST_NONAME_DEFAULT"); test = e && *e == '1'; }
    if (test) {   /* (from an empty slot's controls, the defaults; the no-name slots kept to be put back after the match) */
        for (int k = 0; k < tag_slots; k++) {
            u64 e = tag_list[0] + TAG_STRIDE * (u64)k;
            if (!tag_slot_ok(e) || ld32(e) != 0 || ld32(e + 4) != TAG_EMPTY_HASH) continue;
            for (int l = 0; l < tag_lists && tag_nkept < 2 * RBN_PLAYERS; l++) {
                u64 s = tag_list[l] - TAG_STRIDE;
                u8 *was = malloc(TAG_STRIDE);
                if (!was) break;
                memcpy(was, G2H(s), TAG_STRIDE);
                tag_kept[tag_nkept].at = s; tag_kept[tag_nkept].was = was; tag_nkept++;
                memcpy(G2W(s + 0x24, RBN_TAG_BYTES - 0x24), G2H(e + 0x24), RBN_TAG_BYTES - 0x24);
            }
            fprintf(stderr, "[rb] name tags: (test) this game's no-name controls set to the defaults for the match\n");
            break;
        }
    }
    for (int k = 0; k < RBN_TAG_BYTES; k++) head[k] = ld8(nn + (u64)k);
    fprintf(stderr, "[rb] name tags: the no-name controls here: +0x33 %02x, +0x3c %02x, +0x50 %02x%02x\n", head[0x33], head[0x3c], head[0x51], head[0x50]);
    memset(head, 0, 0x24);
    head[0] = 1;                                                       /* used */
    u32 id = 0x52420000u | (u32)(net_local + 1); memcpy(head + 4, &id, 4);   /* (an id of its own, as a tag's) */
    head[8] = 2;                                                       /* the name: "P<n>", what the game shows anyway */
    head[12] = 'P'; head[14] = (u8)('1' + (net_local < 0 ? 0 : net_local));
    return 1;
}
static void tag_mine(u64 st) {
    u32 n = ld32(st + 0x214);
    ch_mine.has_tag = 0; tag_mine_slot = 0;
    if (!n || n == 0xffffffffu || (tag_find(), tag_lists <= 0 || n > (u32)tag_slots || !tag_slot_named(tag_list[0] + TAG_STRIDE * (n - 1)))) {
        /* (a deleted tag's slot, say: no tag on this PC; v0.9.7: on the others, this PC's no-name controls) */
        if (n && n != 0xffffffffu) {
            fprintf(stderr, "[rb] name tags: this game's player has tag %u, but it isn't a named tag in the list here: played without one, here too\n", n);
            st32(st + 0x214, 0);
        }
        if (tag_noname(ch_mine.tag)) {
            ch_mine.has_tag = 1;   /* (tag_mine_slot stays 0: here, the player plays without a tag, on these very controls) */
            fprintf(stderr, "[rb] name tags: this game's player has no tag: its no-name controls sent with its choice, as tag \"P%d\"\n", net_local + 1);
        }
        return;
    }
    u64 s = tag_list[0] + TAG_STRIDE * (n - 1);
    for (int k = 0; k < RBN_TAG_BYTES; k++) ch_mine.tag[k] = ld8(s + (u64)k);
    ch_mine.has_tag = 1; tag_mine_slot = n;
    char nm[16]; tag_name(ch_mine.tag, nm, sizeof nm);
    fprintf(stderr, "[rb] name tags: this game's player plays with tag \"%s\" (slot %u): sent with its choice\n", nm, n - 1);
}
/* Every slot written for the match back as it was. */
static void tag_restore(const char *why) {
    if (!tag_nkept) return;
    for (int i = 0; i < tag_nkept; i++) {
        if (readable(tag_kept[i].at, TAG_STRIDE)) memcpy(G2W(tag_kept[i].at, TAG_STRIDE), tag_kept[i].was, TAG_STRIDE);
        free(tag_kept[i].was);
    }
    fprintf(stderr, "[rb] name tags: the %d slot copies written for the match put back (%s)\n", tag_nkept, why);
    tag_nkept = 0;
}
/* Another player's tag: into a free slot (the last free in both copies), for the match. The slot + 1 for the panel;
 * 0 if it couldn't be placed (that player then plays with default controls here: the match will differ). */
static u32 tag_place(const u8 *head, int player) {
    char nm[16]; tag_name(head, nm, sizeof nm);
    tag_find();
    for (int slot = tag_slots - 1; tag_lists > 0 && slot >= 0; slot--) {
        int free_all = 1;
        for (int l = 0; l < tag_lists; l++) {
            u64 s = tag_list[l] + TAG_STRIDE * (u64)slot;
            if (!tag_slot_ok(s) || ld32(s) != 0) free_all = 0;
            for (int i = 0; i < tag_nkept; i++) if (tag_kept[i].at == s) free_all = 0;   /* (another player's this match) */
        }
        if (!free_all) continue;
        for (int l = 0; l < tag_lists && tag_nkept < 2 * RBN_PLAYERS; l++) {
            u64 s = tag_list[l] + TAG_STRIDE * (u64)slot;
            u8 *was = malloc(TAG_STRIDE);
            if (!was) break;
            memcpy(was, G2H(s), TAG_STRIDE);
            tag_kept[tag_nkept].at = s; tag_kept[tag_nkept].was = was; tag_nkept++;
            memcpy(G2W(s, RBN_TAG_BYTES), head, RBN_TAG_BYTES);
        }
        fprintf(stderr, "[rb] name tags: player %d's tag \"%s\" put in this PC's free slot %d for the match\n", player + 1, nm, slot);
        return (u32)slot + 1;
    }
    fprintf(stderr, "[rb] name tags: player %d's tag \"%s\" has no free slot here (%d lists, %d slots): DEFAULT controls here (the match will differ if the tag changes them)\n",
            player + 1, nm, tag_lists, tag_slots);
    return 0;
}
/* ---- streamlining, item 2: the host's rules (RULES messages) ----------------------------------------------------
 * As the match is set up (player 1's record), the host reads the game's rule header (the match block + 0, 0x588 bytes:
 * stocks, time, items and the rest; 13.0.4 0x71052c41b0, ssbu-recomp PR #116's MELEE_INFO, one page on as all of
 * main's data), the stage set-up's inputs (its seed and the history it picks stage variations from: the PR's hs12, a
 * desync without them) and its first panel's rule kind and stocks, and sends them; every joining game waits for them
 * there and writes them over its own, so a friend's save needs no matching ruleset. The header holds no pointers: the PR
 * found two runs' headers alike but for bytes 0 and 1 (the mode), which each game keeps. */
#define MELEE_INFO 0x71052c51b0ull
#define RULE_BYTES 0x588
#define STAGE_SEED 0x710530e380ull          /* (13.0.4 0x710530d380) */
#define STAGE_HIST 0x71050c6ad0ull          /* (13.0.4 0x71050c5ad0) */
#define STAGE_HIST_BYTES 0x60
#define RULES_TOTAL (RULE_BYTES + STAGE_HIST_BYTES + 4 + 2)   /* header | history | seed u32 | rule kind | stocks */
static u8 rules_blob[RULES_TOTAL];
static u32 rules_id;
static int rules_have;                       /* (the host: read at this set-up; a joiner: every chunk of rules_id come) */
static unsigned rules_chunks;                /* (a joiner: which chunks of rules_id came, a bit each) */
static char rules_note[120];                 /* (a joiner: why this match is not on the host's rules, for a desync's report; "": it is) */
static void net_rules_send(int ask) {
    static u8 out[RBN_RULES_HEAD + RBN_RULES_CHUNK];
    static RbnRules r;
    memset(&r, 0, sizeof r);
    r.player = net_local < 0 ? 0 : net_local;
    if (ask) { r.ask = 1; size_t k = rbn_rules_build(out, sizeof out, &r); if (k) rbl_send(out, (int)k); return; }
    if (net_local != 0 || !rules_have) return;
    r.id = rules_id; r.total = RULES_TOTAL;
    for (int off = 0; off < RULES_TOTAL; off += RBN_RULES_CHUNK) {
        r.off = off; r.len = RULES_TOTAL - off < RBN_RULES_CHUNK ? RULES_TOTAL - off : RBN_RULES_CHUNK;
        memcpy(r.data, rules_blob + off, (size_t)r.len);
        size_t k = rbn_rules_build(out, sizeof out, &r);
        if (k) { rbl_send(out, (int)k); rbw_host_blob(1 + off / RBN_RULES_CHUNK, out, (int)k); }
    }
}
/* a RULES message: the host answers an ask with every chunk; a joiner keeps the host's chunks. 1: it was one. */
static int net_rules_take(const u8 *buf, int len) {
    static RbnRules r;
    if (!rbn_rules_parse(buf, (size_t)len, &r)) return 0;
    if (net_local == 0) {
        if (r.ask && r.player > 0 && r.player < net_n && rbl_accept(r.player) >= 0) net_rules_send(0);
        return 1;
    }
    if (r.player != 0 || r.ask || r.total != RULES_TOTAL || rbl_accept(0) < 0) return 1;
    if (r.id != rules_id) { rules_id = r.id; rules_chunks = 0; rules_have = 0; }
    memcpy(rules_blob + r.off, r.data, (size_t)r.len);
    rules_chunks |= 1u << (r.off / RBN_RULES_CHUNK);
    unsigned all = (1u << ((RULES_TOTAL + RBN_RULES_CHUNK - 1) / RBN_RULES_CHUNK)) - 1;
    if (rules_chunks == all && !rules_have) {
        rules_have = 1;
        fprintf(stderr, "[rb] handshake: the host's rules came (rule kind %d, stocks %d)\n", rules_blob[RULES_TOTAL - 2], rules_blob[RULES_TOTAL - 1]);
    }
    return 1;
}
/* at player 1's record: the host reads and sends its rules; a joiner waits for them and writes them over its own */
static void net_rules_setup(u64 st) {
    rules_note[0] = 0;
    if (net_local == 0) {
        rules_have = 0;
        if (!readable(MELEE_INFO, RULE_BYTES) || !readable(STAGE_HIST, STAGE_HIST_BYTES) || !readable(STAGE_SEED, 4)) {
            fprintf(stderr, "[rb] handshake: the rules aren't readable here: each game keeps its own\n");
            return;
        }
        {   /* (SSBU_RB_TEST_TIME=<seconds>, tests: the host's time limit set to that, before its rules go out - a short
             * Quickplay match that times out, e.g. a tie that goes to sudden death. The time limit is the rule's + 0x48,
             * in frames: hle_fight_test.c's time=) */
            const char *e = getenv("SSBU_RB_TEST_TIME");
            if (e && atoi(e) > 0) {
                fprintf(stderr, "[rb] handshake: SSBU_RB_TEST_TIME: the time limit %u -> %d frames\n", ld32(MELEE_INFO + 0x48), atoi(e) * 60);
                st32(MELEE_INFO + 0x48, (u32)atoi(e) * 60);
            }
        }
        for (u32 k = 0; k < RULE_BYTES; k++) rules_blob[k] = ld8(MELEE_INFO + k);
        for (u32 k = 0; k < STAGE_HIST_BYTES; k++) rules_blob[RULE_BYTES + k] = ld8(STAGE_HIST + k);
        u32 seed = ld32(STAGE_SEED);
        memcpy(rules_blob + RULE_BYTES + STAGE_HIST_BYTES, &seed, 4);
        rules_blob[RULES_TOTAL - 2] = ld8(st + 5); rules_blob[RULES_TOTAL - 1] = ld8(st + 0xa);
        rules_id = (u32)hfnv(0xcbf29ce484222325ull, rules_blob, RULES_TOTAL) | 1;
        rules_have = 1;
        fprintf(stderr, "[rb] handshake: this game's rules go to the others (rule kind %d, stocks %d, items %#x)\n",
                rules_blob[RULES_TOTAL - 2], rules_blob[RULES_TOTAL - 1], ld32(MELEE_INFO + 0x54));
        for (int k = 0; k < 3; k++) { net_rules_send(0); Sleep(5); }
        return;
    }
    if (!rules_have) {
        fprintf(stderr, "[rb] handshake: waiting for the host's rules\n");
        double t0 = now_ms();
        while (!rules_have && now_ms() - t0 < 600000) { net_hello(1); net_rules_send(1); net_wait_say("Waiting for the host's rules..."); Sleep(16); }   /* (ours asks for them) */
        net_wait_say(NULL);
    }
    if (!rules_have) {
        snprintf(rules_note, sizeof rules_note, "no rules came from the host");
        fprintf(stderr, "[rb] handshake: no rules from the host after 10 min: this game's own (the match may differ)\n");
        return;
    }
    if (!readable(MELEE_INFO, RULE_BYTES) || !readable(STAGE_HIST, STAGE_HIST_BYTES) || !readable(STAGE_SEED, 4)) {
        snprintf(rules_note, sizeof rules_note, "the rules aren't writable here");
        fprintf(stderr, "[rb] handshake: the rules aren't writable here: this game's own (the match may differ)\n");
        return;
    }
    u32 differ = 0, first = 0, last = 0;
    for (u32 k = 2; k < RULE_BYTES; k++)   /* (bytes 0 and 1, the mode, stay this game's) */
        if (ld8(MELEE_INFO + k) != rules_blob[k]) { if (!differ++) first = k; last = k; }
    /* (two rulesets differ in their settings - stocks, time, item switches - not in most of the header: a header far from
     * this game's is no rule header, and stays unwritten) */
    if (differ > 256) {
        snprintf(rules_note, sizeof rules_note, "%u of the rule block's %u bytes differ (from +%#x to +%#x), more than rules do: left alone", differ, RULE_BYTES, first, last);
        fprintf(stderr, "[rb] handshake: WARNING: THE HOST'S RULES ARE NOT TAKEN: %u of the rule block's %u bytes differ from this game's (from +%#x to +%#x), "
                "not rules as known: each game keeps its own, and the match goes apart if they differ in anything that counts\n", differ, RULE_BYTES, first, last);
        return;
    }
    for (u32 k = 2; k < RULE_BYTES; k++) if (ld8(MELEE_INFO + k) != rules_blob[k]) st8(MELEE_INFO + k, rules_blob[k]);
    u32 hist_differ = 0;
    for (u32 k = 0; k < STAGE_HIST_BYTES; k++)
        if (ld8(STAGE_HIST + k) != rules_blob[RULE_BYTES + k]) { hist_differ++; st8(STAGE_HIST + k, rules_blob[RULE_BYTES + k]); }
    u32 seed; memcpy(&seed, rules_blob + RULE_BYTES + STAGE_HIST_BYTES, 4);
    u32 seed_was = ld32(STAGE_SEED);
    st32(STAGE_SEED, seed);
    if (differ) fprintf(stderr, "[rb] handshake: the host's rules written over this game's: %u bytes of the rule header differed (from +%#x to +%#x)\n", differ, first, last);
    else fprintf(stderr, "[rb] handshake: the host's rules are this game's already\n");
    if (hist_differ || seed_was != seed)
        fprintf(stderr, "[rb] handshake: the stage set-up's inputs taken from the host (%u history bytes differed, seed %s)\n", hist_differ, seed_was != seed ? "differed" : "the same");
}

/* ---- the GO! freeze -----------------------------------------------------------------------------------------------
 * Two causes, both moved to the end of loading:
 * (1) A fight's first save copied all of memory (PC 2: 2 GB, 565 ms; later fights 935-1385 ms here, undo pages for all of
 *     it on top) on fight frame 1, as GO! appears. Now: at the end of loading the copy is taken (rb_save, every state let
 *     go after: rb_ring_drop), and through the entrances and the countdown kept current every PRE_EVERY frames, so the
 *     save at GO! copies a few frames' changes. (Outside fights the game keeps to real time by itself, catching up for
 *     frames that ran long: the entrance doesn't run late on a slower PC for it.)
 * (2) The games began the entrances apart (one loads faster), so the first came to GO! first and waited for the others'
 *     pads, then the frame advantage held it back: a stutter after GO!. Now a barrier at the end of loading: each game,
 *     once its fighters exist and its other threads have been at a wait for PRE_QUIET frames running (loading done),
 *     says READY to the host; the host waits for every player's and then tells them all to go on. The entrances run on
 *     logic frames after it, the same number on every game: they reach GO! together. (Not all at the barrier after
 *     PRE_WAIT_MS: each goes on, as before.)
 * Until that point, a line every 30 frames says what the frames before the fight hold (fighters, busy threads). */
/* (the GO! hitch) With the whole copy taken in the loading, the fight's first save still turned the state map on
 * (hle_rb_state.c sm_begin: every alias page read-only but the hot ones), 31-71 ms in the logs, so GO! came that much
 * late (a frame gap up to 84 ms in a fight's first 600 frames, two games on one PC). Now it is turned on at a refresh
 * of the copy in the entrances, once the logic frame has run SSBU_RB_SM_PRE frames since the set-up (default 60: it
 * stands still through the loading and runs from the entrances on; GO! comes some 216 after); 0: at the fight's first
 * save, as before. Left on with no fight after (a set-up given up), it is turned off at the next set-up. */
void rb_state_map_fight(int on);   /* (hle_rb_state.c) */
#ifdef __linux__   /* (2: the entrances' first frame. Until the map is on, each refresh of the copy made a frame of some 33 ms; two games
                    * on one PC, frame time lost in the entrances: 563 ms a game at 60 (4 games), 382 at 2 (6); 1, in the loading: 548 (2)) */
#define SM_PRE_RUNS 2
#else
#define SM_PRE_RUNS 60
#endif
static int sm_pre = -1, sm_pre_armed;
static u32 sm_pre_logic, sm_pre_runs;
/* (the frames the logic frame has run since the set-up, the value it stood at counted as one) */
static void sm_pre_count(u32 lf) {
#ifdef __linux__   /* (a rematch's set-up begins with the last match's value: its going back to the start is no run) */
    if (sm_pre_runs && (int)(lf - sm_pre_logic) < 0) sm_pre_runs = 0;
#endif
    if (lf != sm_pre_logic) { sm_pre_logic = lf; sm_pre_runs++; }
}
static void sm_pre_reset(void) {
    if (sm_pre_armed && !S.in_fight) rb_state_map_fight(0);
    sm_pre_armed = 0; sm_pre_runs = 0; sm_pre_logic = 0;
}
static void sm_pre_step(long long pre_frame) {
    if (sm_pre < 0) { const char *e = getenv("SSBU_RB_SM_PRE"); sm_pre = e && *e ? atoi(e) : SM_PRE_RUNS; }
    u32 lf = ld32(LOGIC_FRAME);
    sm_pre_count(lf);
    u32 want = sm_pre < 60 && sd_holding ? 60 : (u32)sm_pre;   /* (after a tie it runs on through TIME!: no entrances yet) */
    if (sm_pre <= 0 || sm_pre_armed || sm_pre_runs < want) return;
    sm_pre_armed = 1;
    rb_state_map_fight(1);   /* (the next refresh that holds the threads turns it on) */
    fprintf(stderr, "[rb] before the fight: frame %lld since the set-up, the logic frame has run %u times (the entrances): the state map goes on at the next refresh\n",
            pre_frame, sm_pre_runs);
}

#define PRE_EVERY 4
#define PRE_STALE 40   /* (a multiple of PRE_EVERY) */
#define PRE_QUIET 3
#define PRE_WAIT_MS 30000.0
static int pre_done, pre_quiet;
static long long pre_frames;
static int ready_from[RBN_PLAYERS], all_ready;
/* (v0.9.4, "the sync hangs too long on GO!") Every game comes to GO! the same number of frames after the set-up (hj2),
 * but one whose frames ran late in the loading (a slower PC, its first whole copy: 897 ms against 328 on the host, in a match over the internet) got
 * there later, and the others waited for its pads at GO!: up to a second frozen on it. Now every game says its frame
 * count since the set-up every frame (PRE), and one more than PRE_SLACK frames (plus the input delay, for the trip)
 * ahead of a player waits for it at its next frame: the waiting happens in the loading screen, a little at a time, and
 * all come to GO! together. PRE_SYNC_MAX_MS of waiting in all at most, then each goes on as before. */
#define PRE_SLACK 1
#define PRE_SYNC_MAX_MS 20000.0
/* (round 4, 17/11: two games through the relay, one of them 120 s in its match's shader wait (gpu_vk.c vk_match_wait: the
 * game's thread asleep, nothing sent). The other stopped waiting for it after PRE_STALL_MS, began its fight alone, gave
 * up on the silent player after NET_SILENT_MS - and the late game then began ITS fight not knowing: "DESYNC at logic
 * frame 8, the games did not start the same match" on every frame from there. A player whose PC makes its shaders, or
 * loads from a slow disk, is that late game. Now (SSBU_RB_PRE_HOLD=0: as before):
 *  - a game in a long wait of its own before the fight keeps saying it is there (gfx_wait_hook -> net_load_keepalive),
 *    so it is waited for;
 *  - a game heard from is waited for up to PRE_HOLD_MAX_MS (SSBU_RB_PRE_MAX_MS), "Waiting for the other player" beside
 *    the loading animation meanwhile, instead of 20 s;
 *  - a game that gives up on another before that one's fight began tells it (LEFT with frame 1, kept until the fight
 *    begins there): the late game starts with that player gone ("Lost player N"), not with a desync.) */
#define PRE_HOLD_MAX_MS 150000.0
static int pre_hold = -1;
static double pre_hold_max_ms = PRE_SYNC_MAX_MS;
static int pre_left[RBN_PLAYERS];   /* (LEFT with frame <= 1 heard before this game's fight: that player gave up on this game) */
static int pre_hold_on(void) {
    if (pre_hold < 0) {
        const char *e = getenv("SSBU_RB_PRE_HOLD"), *m = getenv("SSBU_RB_PRE_MAX_MS");
        pre_hold = !(e && *e == '0');
        pre_hold_max_ms = pre_hold ? PRE_HOLD_MAX_MS : PRE_SYNC_MAX_MS;
        if (m && atof(m) > 0) pre_hold_max_ms = atof(m);
    }
    return pre_hold;
}
/* (pre1, one PC: GO! came at frame 449 on the host and 467 on the joiner - not the same count after all. The host went
 * into its fight and said no more, so the joiner waited on it the whole PRE_SYNC_MAX_MS, while the host waited at GO! for
 * its pads. Now a game at GO! says so (PRE_AT_GO) and nobody waits for it after; a player whose count stands still
 * PRE_STALL_MS is no longer waited for either; and the GO! line gives the logic frames since the set-up too, to see
 * whether those agree between the games better than the frames do.)
 * (pre3: they do. The logic frame stands still at 1 through the loading and runs from the entrances on, and GO! came at
 * logic frame 216 on both games - at frame 431 on one and 464 on the other. So PRE now carries the logic frames since the
 * set-up, and the game whose loading ended first waits at the start of its entrances until the others' loading ends:
 * the entrances then run together. "Stands still" is not quiet: a player is waited for while its PRE keep coming.) */
#define PRE_AT_GO 0xFFFFFFFFu
#define PRE_STALL_MS 2000.0
static long long pre_peer[RBN_PLAYERS];   /* (each player's newest frame count since the set-up, -1: none heard) */
static double pre_peer_ms[RBN_PLAYERS];   /* (when it last moved) */
static double pre_waited_ms;
static long long pre_waits;
static u32 pre_logic0, pre_logic_last;   /* (the logic frame at the set-up, and on the last frame before the fight) */
/* ---- (0.5.5) SSBU_RB_DCDEFER_PRE (on unless 0; with SSBU_RB_DCDEFER on): from the copy at the set-up ----
 * kernel.c's SSBU_RB_DCDEFER (#632) keeps what the game gives back (UnmapPhysicalMemory) committed during an online
 * rollback fight, so a thread a load does not put back never reads a page gone from under it. It was turned on at
 * the fight's start only, and the copies before the fight (net_pre_fight: the whole copy at the set-up, then one
 * every PRE_EVERY frames through the loading, the entrances and the countdown) are taken by the rollback's copy
 * threads while the guest's threads run: a report of 0.5.4 (no mods) had a copy thread read a page a guest thread
 * had given back 14 ms before, at "before the fight: frame 30". Now it is on from that set-up copy: the fight that
 * follows takes it over and turns it off at its end as before (its line counts the pages of both); a set-up no
 * fight follows (another set-up, a sudden death's hold ended, a fight without rollback) lets them go then. 0: from
 * the fight's start only, as 0.5.4. */
static int dcd_pre_on;   /* (turned on by the set-up's copy, no fight has taken it over yet) */
static int dcd_pre_mode(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_DCDEFER_PRE"); v = !(e && *e == '0'); }
    return v;
}
static void dcd_pre_start(void) {
    if (!dcd_pre_mode() || dcd_pre_on || S.in_fight) return;
    void kernel_rb_defer_fight(int on);
    kernel_rb_defer_fight(1);
    dcd_pre_on = 1;
    fprintf(stderr, "[rb] before the fight: what the game gives back is kept committed from the set-up's copy on (SSBU_RB_DCDEFER_PRE)\n");
}
/* (the fight's start) deferred: the fight keeps it on and ends it; else (a fight with no rollback) let go now */
static void dcd_pre_fight(int deferred) {
    if (!dcd_pre_on) return;
    dcd_pre_on = 0;
    if (!deferred) { void kernel_rb_defer_fight(int on); kernel_rb_defer_fight(0); }
}
static void dcd_pre_drop(const char *why) {
    if (!dcd_pre_on || S.in_fight) return;
    dcd_pre_on = 0;
    fprintf(stderr, "[rb] before the fight: %s with no fight: what was kept committed since the set-up is let go\n", why);
    void kernel_rb_defer_fight(int on);
    kernel_rb_defer_fight(0);
}
static void net_pre_reset(void) {
    dcd_pre_drop("a new set-up");
    pre_done = 0; pre_quiet = 0; pre_frames = 0; memset(ready_from, 0, sizeof ready_from); all_ready = 0;
    for (int p = 0; p < RBN_PLAYERS; p++) { pre_peer[p] = -1; pre_peer_ms[p] = 0; }
    pre_waited_ms = 0; pre_waits = 0;
    memset(pre_left, 0, sizeof pre_left);
    sm_pre_reset();
}
static void net_pre_send_n(u32 frames) {
    u8 out[RBN_PRE_BYTES];
    RbnPre r = {net_local, frames};
    size_t k = net_local >= 0 ? rbn_pre_build(out, sizeof out, &r) : 0;
    if (k) rbl_send(out, (int)k);
}
static void net_pre_send(void) { net_pre_send_n(pre_logic_last - pre_logic0); }   /* (pre3: the logic frames, not the frames) */
static void net_hello(int force);
/* (gfx_wait_hook: this game's thread is in a long wait before the fight - every few ms of it) */
static void net_load_keepalive(void) {
    static double last;
    if (net_mode != 2 || S.in_fight || !net_countdown || net_local < 0 || !pre_hold_on()) return;
    double now = now_ms();
    if (now - last < 16) return;
    last = now;
    net_hello(0);
    net_pre_send_n(pre_frames ? pre_logic_last - pre_logic0 : 0);   /* (before the first frame since the set-up: the count of a game that loads) */
}
static int net_pre_take(const u8 *buf, int len) {
    RbnPre r;
    if (!rbn_pre_parse(buf, (size_t)len, &r)) return 0;
    if (r.player == net_local || r.player >= net_n || rbl_accept(r.player) < 0) return 1;
    if (net_local == 0) for (int k = 1; k < net_n; k++) if (k != r.player) rbl_send_to(k, buf, len);   /* (the host passes it on) */
    if (S.in_fight || !net_countdown) return 1;
    long long f = r.frames == PRE_AT_GO ? 0x7FFFFFFFFFFFll : (long long)r.frames;   /* (at GO!: never waited for again) */
    if (f > pre_peer[r.player]) pre_peer[r.player] = f;
    pre_peer_ms[r.player] = now_ms();   /* (heard: its logic frame stands still all through its loading) */
    return 1;
}
/* (each frame before the fight) this game's count to the others; then, while it is ahead of a player heard from, wait */
static long long pre_refreshed, pre_skipped, pre_last_ok;   /* (pre_last_ok: the frame since the set-up of the last copy taken, 0 none yet) */
static void net_pre_step(Cpu *c, u64 frame) {
    if (pre_frames == 1) pre_logic0 = ld32(LOGIC_FRAME);
    pre_logic_last = ld32(LOGIC_FRAME);
    if (pre_frames % 30 == 0) {   /* (the timeline: does the logic frame stand still through the loading, and the same on every game?) */
        long long other = -1;
        for (int p = 0; p < net_n && p < RBN_PLAYERS; p++) if (p != net_local && pre_peer[p] >= 0) { other = pre_peer[p]; break; }
        fprintf(stderr, "[rb] before the fight: frame %lld, logic frames %u since the set-up; the other game's last heard %lld; waited %.0f ms so far\n",
                pre_frames, pre_logic_last - pre_logic0, other, pre_waited_ms);
    }
    net_pre_send();
    {   /* TEST ONLY, SSBU_RB_TEST_PRE_STALL=<s>[,quiet]: this game's thread held that long at the 5th frame since the set-up,
         * as the match's shader wait holds it; quiet: with nothing sent meanwhile (as that wait was before round 4) */
        static int stall = -1, quiet;
        if (stall < 0) { const char *e = getenv("SSBU_RB_TEST_PRE_STALL"); stall = e ? atoi(e) : 0; quiet = e && strstr(e, "quiet"); }
        if (stall > 0 && pre_frames == 5) {
            fprintf(stderr, "[rb] TEST: this game's thread held %d s before the fight (%s)\n", stall, quiet ? "nothing sent" : "saying it is there");
            for (double s0 = now_ms(); now_ms() - s0 < stall * 1000.0;) { if (!quiet) net_load_keepalive(); Sleep(10); watchdog_present(); }
        }
    }
    int hold_on = pre_hold_on(), noted = 0, popped = 0, sm_took = 0, sm_tried = 0;
    double t0 = now_ms(), last = t0, sm_try_at = 0;
    for (;;) {
        long long low = -1;
        double now = now_ms();
        for (int p = 0; p < net_n && p < RBN_PLAYERS; p++)
            if (p != net_local && pre_peer[p] >= 0 && now - pre_peer_ms[p] < PRE_STALL_MS && (low < 0 || pre_peer[p] < low)) low = pre_peer[p];
        if (low < 0 || (long long)(pre_logic_last - pre_logic0) <= low + PRE_SLACK + net_delay || pre_waited_ms + (now_ms() - t0) > pre_hold_max_ms) break;
        Sleep(1);
        net_hello(0);
        if (now_ms() - last > 16) { net_pre_send(); last = now_ms(); watchdog_present(); }
        {   /* (the wait popup, gpu_display.c: after SSBU_WAIT_POPUP_MS of this wait, default 100; 0: at once) */
            static int popup_ms = -1;
            void display_wait_popup(const char *note);
            if (popup_ms < 0) { const char *e = getenv("SSBU_WAIT_POPUP_MS"); popup_ms = e && *e ? atoi(e) : 100; }
            if (hold_on && !popped && now_ms() - t0 >= popup_ms) { popped = 1; display_wait_popup("Waiting for the other player's game"); }
            /* (PC-24: the state map on, and a first refresh of the copy with it, inside this wait where the popup hides the
             * ~160 ms stall, not in the entrances' frame 60. This game's own loading is done: it is ahead of the others.
             * SSBU_RB_SM_WAIT=1 turns it on (off by default: it did not make the entrances measurably smoother). Not on the set-up's first frame, which takes the whole copy itself.) */
            static int sm_wait = -1;
            if (sm_wait < 0) { const char *e = getenv("SSBU_RB_SM_WAIT"); sm_wait = e && *e == '1'; }   /* (off unless SSBU_RB_SM_WAIT=1: measured no smoother entrances, #528) */
            if (popped && sm_wait && !sm_pre_armed && pre_frames > 1 && sm_pre > 0 && now_ms() >= sm_try_at) {
                extern double rb_park_quick_ms;
                void rb_ring_drop(void);
                double ts = now_ms();
                rb_state_map_fight(1); sm_tried = 1;
                rb_park_quick_ms = 50; rb_save_tag = 0xFFFFFFFFu;
                int saved = rb_save(c, frame);
                rb_park_quick_ms = 0;
                if (saved == 1) { rb_ring_drop(); sm_pre_armed = 1; sm_took = 1; pre_last_ok = pre_frames; pre_refreshed++; }   /* (not taken: tried again in 100 ms, the frame-60 fallback stays) */
                sm_try_at = now_ms() + 100;
                fprintf(stderr, "[rb] before the fight: the state map on in the wait (frame %lld, %.0f ms into it): copy %s in %.0f ms\n", pre_frames, ts - t0, saved == 1 ? "taken" : "NOT taken, again soon", now_ms() - ts);
                net_pre_send(); last = now_ms();   /* (said at once after the silence of the save) */
            }
        }
        if (hold_on && !noted && now_ms() - t0 > 1000) {   /* (a second in: said, the player sees why the game stands still) */
            void display_loading_note(const char *note);
            noted = 1; display_loading_note("Waiting for the other player's game");
            fprintf(stderr, "[rb] before the fight: waiting for the other game's loading (logic frames %u here, %lld there)\n", pre_logic_last - pre_logic0, low);
        }
    }
    if (noted) { void display_loading_note(const char *note); display_loading_note(NULL); }
    if (popped) { void display_wait_popup(const char *note); display_wait_popup(NULL); }
    double w = now_ms() - t0;
    if (sm_tried && !sm_took) rb_state_map_fight(0);   /* (asked in the wait, no copy taken: not left wanted for a refresh with no popup; the frame-60 step asks again) */
    if (sm_took) fprintf(stderr, "[rb] before the fight: that wait lasted %.0f ms in all (state map on inside it)\n", w);
    if (w > 0.5) { pre_waited_ms += w; pre_waits++; }
}
static void net_ready_send(int all) {
    u8 out[RBN_READY_BYTES];
    RbnReady r = {net_local < 0 ? 0 : net_local, all};
    size_t k = rbn_ready_build(out, sizeof out, &r);
    if (k) rbl_send(out, (int)k);
}
static int net_ready_take(const u8 *buf, int len) {
    RbnReady r;
    if (!rbn_ready_parse(buf, (size_t)len, &r)) return 0;
    if (net_local == 0) { if (!r.all && r.player > 0 && r.player < net_n && rbl_accept(r.player) >= 0) ready_from[r.player] = 1; }
    else if (r.all && r.player == 0 && rbl_accept(0) >= 0) all_ready = 1;
    return 1;
}
/* the fighters are made (the fighter manager there, player 1's entry a battle object) */
static int fighters_made(Cpu *c) {
    static u64 inst = 1;
    if (inst == 1) inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
    if (!inst) return 0;
    u64 mgr = ld64(inst), impl = mgr ? ld64(mgr) : 0;
    if (!impl) return 0;
    static Cpu keep;
    keep = *c;
    u32 id = (u32)rt_callsym(c, "_ZN3app7fighter20get_id_from_entry_idEi", 1, (u64)0);
    *c = keep;
    return id != 0x50000000u && id != 0;
}
extern double rb_park_quick_ms;   /* (hle_rb_state.c) */
/* (pre_refreshed, pre_skipped, pre_last_ok: declared above net_pre_step) pre_last_ok: the frame since the set-up of the last copy taken, 0 none yet) */
static void net_pre_fight(Cpu *c, u64 frame) {
    pre_frames++;
    net_pre_step(c, frame);   /* (v0.9.4: in step with the others through the loading) */
    sm_pre_step(pre_frames);   /* (the GO! hitch: the state map on in the entrances) */
    /* (hj2: "fighters not yet" on every frame to GO! - the game gives the players their fighters at GO!, though the
     * fighters do their entrances before - so the barrier never came, and the whole copy stayed at GO!: 358 ms here,
     * 526 ms on PC 2, whose GO! then came that much later: the stutter. The two games had come to GO! the same number
     * of frames after the set-up. So now the whole copy is taken at the set-up, as the loading screen starts, and kept
     * current every PRE_EVERY frames through loading, the entrances and the countdown, each refresh waiting a few ms
     * at most for the threads (a thread busy loading: that refresh left out). The barrier waits on a better sign of
     * loading done: SSBU_RB_PRE_BARRIER=1 tries it as it is.) */
    static int barrier = -1;
    if (barrier < 0) { const char *e = getenv("SSBU_RB_PRE_BARRIER"); barrier = e && *e == '1'; }
    if (!barrier) {
        void rb_ring_drop(void);
        if (pre_frames == 1) {
            dcd_pre_start();   /* (before the copy: its threads read while the guest's run, SSBU_RB_DCDEFER_PRE) */
            double t0 = now_ms();
            rb_save_tag = 0xFFFFFFFFu;
            int saved = rb_save(c, frame);
            rb_ring_drop();
            pre_refreshed = pre_skipped = 0;
            pre_last_ok = saved == 1 ? pre_frames : 0;
            fprintf(stderr, "[rb] before the fight: the whole copy at the set-up %s in %.0f ms\n", saved == 1 ? "taken" : "NOT taken (the threads didn't stop)", now_ms() - t0);
            return;
        }
        if (pre_frames % PRE_EVERY) return;
        /* (r16_3: the copy at the set-up not taken, then 7 refreshes in 480 frames, 113 left out: the copy was old at
         * GO! and the state map never went on, so the fight's first saves were whole ones, 435 ms each. A copy
         * PRE_STALE frames old gets a longer wait for the threads once every PRE_STALE frames, and longer still after
         * three times that.) */
        long long stale = pre_frames - pre_last_ok;
        rb_park_quick_ms = stale >= PRE_STALE && pre_frames % PRE_STALE == 0 ? (stale >= 3 * PRE_STALE ? 200 : 50) : 4;
        rb_save_tag = 0xFFFFFFFFu;
        double t0 = now_ms();
        int saved = rb_save(c, frame);
        rb_park_quick_ms = 0;
        if (saved == 1) { rb_ring_drop(); pre_refreshed++; pre_last_ok = pre_frames; } else pre_skipped++;
        if (pre_frames % 120 == 0)
            fprintf(stderr, "[rb] before the fight: frame %lld since the set-up: the copy refreshed %lld times, %lld left out (threads busy); this one %.1f ms\n",
                    pre_frames, pre_refreshed, pre_skipped, now_ms() - t0);
        return;
    }
    if (pre_done) {   /* the entrances and the countdown: the copy kept current */
        if (pre_frames % PRE_EVERY == 0) { rb_save_tag = 0xFFFFFFFFu; if (rb_save(c, frame) == 1) { void rb_ring_drop(void); rb_ring_drop(); } }
        return;
    }
    u32 alive, waiting, sleeping, nbusy; u64 busy[1];
    kernel_rb_census(c->thread, &alive, &waiting, &sleeping, busy, 0, &nbusy);
    int made = fighters_made(c);
    pre_quiet = made && !nbusy ? pre_quiet + 1 : 0;
    if (pre_frames % 30 == 1 || pre_quiet == PRE_QUIET)
        fprintf(stderr, "[rb] before the fight: frame %lld since the set-up, fighters %s, %u threads busy%s\n", pre_frames, made ? "made" : "not yet", nbusy,
                pre_quiet == PRE_QUIET ? ": loading done" : "");
    if (pre_quiet < PRE_QUIET) return;
    pre_done = 1;
    dcd_pre_start();   /* (SSBU_RB_DCDEFER_PRE: before the copy) */
    /* (1) the whole copy, here at the end of loading */
    double t0 = now_ms();
    rb_save_tag = 0xFFFFFFFFu;   /* (no fight frame's: let go at once anyway) */
    int saved = rb_save(c, frame);
    { void rb_ring_drop(void); rb_ring_drop(); }
    double copy_ms = now_ms() - t0;
    /* (2) every game here before the entrances */
    double t1 = now_ms();
    if (net_local == 0) {
        for (;;) {
            int all = 1;
            for (int p = 1; p < net_n; p++) all &= ready_from[p];
            if (all || now_ms() - t1 > PRE_WAIT_MS) break;
            net_hello(0); Sleep(2);   /* (hellos at their own pace: one call in 10) */
        }
        for (int k = 0; k < 5; k++) { net_ready_send(1); Sleep(2); }
    } else {
        double last = 0;
        while (!all_ready && now_ms() - t1 < PRE_WAIT_MS) {
            if (now_ms() - last > 16) { net_ready_send(0); last = now_ms(); }
            net_hello(0); Sleep(2);
        }
    }
    int ok = net_local == 0 ? 1 : all_ready;
    if (net_local == 0) for (int p = 1; p < net_n; p++) ok &= ready_from[p];
    fprintf(stderr, "[rb] before the fight: loading done at frame %lld; the whole copy %s in %.0f ms; %s after %.0f ms\n", pre_frames,
            saved == 1 ? "taken" : "NOT taken (the threads didn't stop)", copy_ms, ok ? "every game ready, the entrances start" : "NOT every game came: going on", now_ms() - t1);
}

/* (the results screen, research: each game runs its menus alone after a fight, so the other players' cards never show
 * ready on it. To pass ready presses on there and stop before character select, a sign of the change is needed: after a
 * fight, until the next set-up, these candidates go to the log every 30 frames and whenever one changes) */
/* ---- the results screen -------------------------------------------------------------------------------------------
 * Each game runs its menus alone after a fight, so on a PC the other players' cards never showed ready and its results
 * screen never ended (hj3: stuck on it). hj4: passing each player's presses to the others got the host through, but the
 * host's presses never showed on PC 2 (sent before PC 2's own results began, it seems). So now (the user's idea) each
 * game also presses its own player's A and B on every other player's card: one press readies them all, each PC going on
 * when its own player does; the presses from the others still count too. Now from the fight's end each game sends its own player's A and B every frame
 * (MENU, through the host), and presses each other player's for it (rb_pad): a friend readies on its PC and its card is
 * ready on all of them; the screen goes on once every player has, as at one console. It stops (to keep character select
 * alone: a passed A there could add a player) when the fighter manager the fight left changes (the fight's scene gone:
 * hj3 saw it stay the same through the results), at the next match set-up, or MENU_MAX_MS after the fight; a player
 * not heard from for half a second has its buttons let go. Every change of the fighter manager is logged, to see
 * when the scene goes. */
#define MENU_MAX_MS 180000.0
static double menu_heard_ms[RBN_PLAYERS];
static int net_menu_take(const u8 *buf, int len) {
    RbnMenu m;
    if (!rbn_menu_parse(buf, (size_t)len, &m)) return 0;
    if (m.player == net_local || m.player >= net_n || rbl_accept(m.player) < 0) return 1;
    if (net_local == 0) for (int k = 1; k < net_n; k++) if (k != m.player) rbl_send_to(k, buf, len);   /* (the host passes it on) */
    if (net_results) {
        LONG was = net_menu_remote[m.player];
        InterlockedExchange(&net_menu_remote[m.player], m.buttons);
        menu_heard_ms[m.player] = now_ms();
        if (m.buttons & ~was & 1) {
            fprintf(stderr, "[rb] results: player %d pressed A\n", m.player + 1);
            if (now_ms() - net_results_t0 >= RESULTS_A_AFTER_MS) InterlockedOr(&net_results_a, 1L << m.player);
        }
        if (m.done) InterlockedOr(&net_results_a, 1L << m.player);   /* (its own game counted that A: sent every frame since, as
                                                                      * one game's results can begin past another's half second) */
    }
    return 1;
}
/* (v0.9) LEFT: this game's fight is over - a few times, it is UDP; the others stop waiting for pads past its last frame */
static void net_left_send(void) {
    if (net_local < 0) return;
    RbnLeft l = {net_local, ld32(LOGIC_FRAME)};
    u8 out[RBN_LEFT_BYTES];
    size_t k = rbn_left_build(out, sizeof out, &l);
    for (int i = 0; k && i < 3; i++) rbl_send(out, (int)k);
}
static double net_gone_last_check;   /* (net_gone_check's last check; net_gone_reset starts it again with each fight) */
static double net_fight_t0;   /* (v0.9.3: when this fight began here: a player never heard from in it is gone after NET_SILENT_MS) */
static int net_pre_left_pending;
static void net_gone_reset(void) {
    net_fight_t0 = now_ms();
    /* (0.5.5, SSBU_RB_WAIT_NOTE, at net_wait_say) the last check was the previous fight's (or an earlier wait's): the time
     * since then is no stall of this fight. Kept, the first check of the fight took the whole time between the two (49 s
     * to 36 min in the freeze reports of 25-30/11) as this game's own stall and moved net_fight_t0 and every player's last
     * heard on by it: a player whose game never began the fight was waited for that much longer than NET_SILENT_MS, at
     * fight frame 7, with no picture and nothing on the screen. Now the stall clock starts at the fight's start (a stall
     * of this game after it is still not counted against the others). */
    if (net_wait_note_on()) net_gone_last_check = net_fight_t0;
    rb_hist_n = 0;
    {   /* (v0.9.6, diagnostics: the main thread's floating-point mode and the processor, to set beside the other PC's) */
        fprintf(stderr, "[rb] fight start: this thread's MXCSR %08x; processor %s; the game's code: %s\n", _mm_getcsr(), cpu_brand(), game_code_made());
    }
    if (pre_frames) {
        for (int k = 0; k < 3; k++) net_pre_send_n(PRE_AT_GO);   /* (nobody waits for this game before the fight now) */
        fprintf(stderr, "[rb] before the fight: GO! at frame %lld since the set-up (logic frames %u); waited %.0f ms in all for the others, over %lld frames\n",
                pre_frames, pre_logic_last - pre_logic0, pre_waited_ms, pre_waits);
    }
    memset(net_gone_after, 0, sizeof net_gone_after);
    net_self_cut = 0;
    memset(net_pads_heard_ms, 0, sizeof net_pads_heard_ms);
    memset(net_gone_shown, 0, sizeof net_gone_shown);
    memset(net_gone_dump_late, 0, sizeof net_gone_dump_late);
    memset(net_gone_why, 0, sizeof net_gone_why);
    net_pre_left_pending = 1;   /* (applied by the fight's first check of who is gone: net_gone_check) */
}
static DWORD WINAPI net_gone_box(LPVOID text) {   /* (its own thread: the game goes on behind it) */
    /* (as hle_env.c's error_dialog: never in test runs - SSBU_HEADLESS=1, SSBU_SEQ - or with SSBU_ERROR_DIALOG=0: the log
     * and the report only. Two headless games on one PC put two of these on the owner's desktop, 11-04) */
    const char *off = getenv("SSBU_ERROR_DIALOG"), *headless = getenv("SSBU_HEADLESS");
    if ((off && off[0] == '0') || getenv("SSBU_SEQ") || (headless && headless[0] == '1')) return 0;
    MessageBoxA(NULL, (const char *)text, "Smash Bros multiplayer", MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SETFOREGROUND);
    return 0;
}
static void net_gone_mark(int p, u32 after, const char *why) {
    if (p < 0 || p >= net_n || p == net_local) return;
    if (net_gone_after[p] && net_gone_after[p] <= after) return;   /* (the earliest cutoff heard holds, as in rb_net) */
    rbn_gone(p, after, ld32(LOGIC_FRAME));   /* (0: before its first pad) */
    net_gone_after[p] = rbn_gone_after(p); if (!net_gone_why[p]) net_gone_why[p] = why;
    fprintf(stderr, "[rb] net mode: player %d is gone from this fight (%s) after logic frame %u; this game is at %u\n",
            p + 1, why, net_gone_after[p], ld32(LOGIC_FRAME));
    {   /* (what the link knew then: for the report) */
        long long s, r, e; rbl_stats(&s, &r, &e);
        int net_unreachable(void);
        fprintf(stderr, "[rb] net mode: the link then: %lld messages sent, %lld received, %lld send errors, %lld dropped (not the player's, or "
                "the queue full) in all; netplay %s; the last message from player %d %.1f s ago\n",
                s, r, e, rbl_dropped(), net_unreachable() ? "NOT reaching the lobby" : "reaching the lobby", p + 1,
                net_pads_heard_ms[p] > 0 ? (now_ms() - net_pads_heard_ms[p]) / 1000 : -1.0);
        { void rbl_relay_report(void); rbl_relay_report(); }
    }
    /* (a LEFT is what every game sends as its fight ends: with rollback one game ends a frame or a few before the
     * other, so at a normal end the other game hears it just before its own last frame, and each such match wrote a
     * "player N lost: they left the fight" report - most of those in the players' reports, 26-30/11. Its report is
     * written once this fight goes on past their end (net_gone_show), as the box. SSBU_RB_LEFT_REPORT_NOW=1: at once) */
    static int now_dump = -1;
    if (now_dump < 0) { const char *e = getenv("SSBU_RB_LEFT_REPORT_NOW"); now_dump = e && *e == '1'; }
    if (why == NET_LEFT_WHY && !now_dump) { net_gone_dump_late[p] = 1; return; }
    char why_all[160]; snprintf(why_all, sizeof why_all, "player %d lost: %s", p + 1, why);
    rb_keep_dump(why_all);
}
static void net_left_for(int p, u32 after) {   /* (the host: a joiner it gave up on, the same cutoff to every game) */
    RbnLeft l = {p, after};
    u8 out[RBN_LEFT_BYTES];
    size_t k = rbn_left_build(out, sizeof out, &l);
    for (int i = 0; k && i < 3; i++) rbl_send(out, (int)k);
}
static void net_gone_show(int p) {   /* (once this game's fight runs on past the gone player's: not at a normal end) */
    if (net_gone_shown[p]) return;
    net_gone_shown[p] = 1;
    if (net_gone_dump_late[p]) {   /* (its report, held back at the LEFT: net_gone_mark) */
        net_gone_dump_late[p] = 0;
        char why_all[160]; snprintf(why_all, sizeof why_all, "player %d lost: %s", p + 1, net_gone_why[p] ? net_gone_why[p] : NET_LEFT_WHY);
        rb_keep_dump(why_all);
    }
    fprintf(stderr, "[rb] net mode: this fight went on past player %d's end: the box shown\n", p + 1);
    static char text[768];
    snprintf(text, sizeof text,
             "Lost player %d: %s.\n\nThis fight goes on without them (their character stands still). Finish it, or pause and quit.\n\n"
             "If both games were still connected, the two games had gone out of sync: after the match, both players send their log (play.log) and the report below.%s%s",
             p + 1, net_gone_why[p], rb_kept_path[0] ? "\n\nThis game's rollback report: " : "", rb_kept_path);
    HANDLE h = CreateThread(NULL, 0, net_gone_box, text, 0, NULL);
    if (h) CloseHandle(h);
}
/* (this game cut off from the others in the fight - the host gone, or the host gave up on it: the game's own penalty
 * record for a disconnection is left as it is at the match's end, hle_online_delay.c penalty_settle - with
 * SSBU_NET_PENALTY=game only: by default the online ban is off and no record is kept) */
int rb_online_self_cut(void) { return net_self_cut; }
static void net_all_gone(const char *why) {   /* (a joiner without the host: every other player's pads came through it) */
    net_self_cut = 1;
    for (int p = 0; p < net_n && p < RBN_PLAYERS; p++) if (p != net_local) net_gone_mark(p, rbn_remote_newest(p), why);
}
/* (0.6.3, SSBU_RB_QP_END_DROP) when and at which logic frame each other game's own LEFT (its fight over) last came, in or
 * after this game's fight: a Quickplay match both games ended at the same frame (quit_notice_qp_end) */
static volatile double net_left_heard_ms[RBN_PLAYERS];
static volatile u32 net_left_heard_frame[RBN_PLAYERS];
static int net_left_take(const u8 *buf, int len) {
    RbnLeft l;
    if (!rbn_left_parse(buf, (size_t)len, &l)) return 0;
    if (l.player >= net_n || (l.player != net_local && rbl_accept(l.player) < 0)) return 1;
    if (net_local == 0) for (int k = 1; k < net_n; k++) if (k != l.player) rbl_send_to(k, buf, len);   /* (the host passes it on) */
    if (l.player != net_local && l.player < RBN_PLAYERS) { net_left_heard_frame[l.player] = l.frame; net_left_heard_ms[l.player] = now_ms(); }
    if (!S.in_fight) {
        if (sd_holding && l.player != net_local) sd_left = 1;   /* (another game ended the match: sd_hold_frame) */
        else if (net_countdown && l.frame <= 1 && pre_hold_on()) {   /* (round 4: given up on before this game's fight began - kept for its start) */
            if (!pre_left[l.player]) fprintf(stderr, "[rb] before the fight: player %d's game stopped waiting (it began the fight without this game)\n", l.player + 1);
            pre_left[l.player] = 1;
        }
        return 1;
    }
    if (l.player == net_local) net_all_gone("the host stopped waiting for this game");   /* (it gave up on us: we are out) */
    else net_gone_mark(l.player, l.frame, NET_LEFT_WHY);
    return 1;
}
/* (each frame of a fight) a player silent NET_GONE_MS is gone: the host decides for the joiners and tells every game the
 * cutoff, so the players left all play the same frames; a joiner only gives up on the host, and with it on everyone. And
 * a cutoff whose last real pads never came here (lost on the way) is moved to what came, after 3 s of waiting for them. */
static void net_gone_check(u32 key, double waited_ms) {
    if (net_watching) return;   /* (watch_lost) */
    double now = now_ms();
    /* (a stall of this game's own - a long frame, a loading hitch, this game's logic held - is not the others' silence:
     * the time since the last check, past 1 s, is not counted against them; brawlonline.net's GekkoNet fix of the same,
     * where a stall on one PC dropped a healthy peer. Their messages wait in the link's queue meanwhile) */
    double last_check = net_gone_last_check;
    if (last_check > 0 && now - last_check > 1000) {
        double gap = now - last_check;
        for (int p = 0; p < net_n && p < RBN_PLAYERS; p++) if (net_pads_heard_ms[p] > 0) net_pads_heard_ms[p] += gap;
        if (net_fight_t0 > 0) net_fight_t0 += gap;
        fprintf(stderr, "[rb] net mode: this game stalled %.1f s between two checks: not counted as the others' silence\n", gap / 1000);
    }
    net_gone_last_check = now;
    if (net_pre_left_pending) {   /* (round 4: who gave up on this game while it loaded) */
        net_pre_left_pending = 0;
        if (net_local >= 0 && pre_left[net_local]) net_all_gone("the host began the fight without this game (it loaded too long)");
        else for (int p = 0; p < net_n && p < RBN_PLAYERS; p++)
            if (p != net_local && pre_left[p]) {
                if (p == 0) net_all_gone("the host began the fight without this game (it loaded too long)");
                else net_gone_mark(p, 1, "their game began the fight without this one (it loaded too long)");
            }
        memset(pre_left, 0, sizeof pre_left);
    }
    for (int p = 0; p < net_n && p < RBN_PLAYERS; p++) {
        if (p == net_local) continue;
        int quiet = !net_gone_after[p] && (net_pads_heard_ms[p] > 0 ? now - net_pads_heard_ms[p] > NET_GONE_MS
                                                                   : net_fight_t0 > 0 && now - net_fight_t0 > NET_SILENT_MS);
        if (quiet && net_local == 0) {
            net_gone_mark(p, rbn_remote_newest(p), net_pads_heard_ms[p] > 0 ? "nothing came from their game for 8 seconds" : "their game never started this fight");
            net_left_for(p, net_gone_after[p]);
        } else if (quiet && p == 0) {
            net_all_gone(net_pads_heard_ms[0] > 0 ? "nothing came from the host for 8 seconds" : "the host's game never started this fight");
            if (net_pads_heard_ms[0] <= 0 && pre_hold_on()) {   /* (round 4: the host, still loading, is told: its fight starts without this player) */
                RbnLeft l = {net_local, 1};
                u8 out[RBN_LEFT_BYTES];
                size_t k = rbn_left_build(out, sizeof out, &l);
                for (int i = 0; k && i < 3; i++) rbl_send(out, (int)k);
            }
        }
        if (net_gone_after[p] && waited_ms > 3000 && !rbn_gone_known(p) && rbn_remote_newest(p) < net_gone_after[p]) {
            fprintf(stderr, "[rb] net mode: player %d's last pads before its cutoff (%u) never came: cut at %u instead\n",
                    p + 1, net_gone_after[p], rbn_remote_newest(p));
            net_gone_mark(p, rbn_remote_newest(p), net_gone_why[p]);
        }
        if (net_gone_after[p] && key > net_gone_after[p] + 30) net_gone_show(p);   /* (half a second on) */
    }
}
/* (hj5: the logic frame stood a second in the middle of the results animation - the mirroring ended before anyone
 * readied, and neither PC got through. The game says itself whether it shows the results:
 * app::lua_bind::FighterManager__is_result_mode_impl (the fighters do their victory poses there, so the fighter manager
 * lives on through it). Mirroring is on while it says so, and ends when it stops; the next set-up and 3 minutes end it too.
 * Its changes are logged.) */
static u64 fm_ask(Cpu *c, u64 mgr, const char *sym) {   /* (a FighterManager query, the main thread's registers kept) */
    if (!mgr) return 0;
    static Cpu keep;
    keep = *c;
    u64 v = rt_callsym(c, sym, 1, mgr);
    *c = keep;
    return v;
}
static int net_result_mode(Cpu *c, u64 mgr) { return (int)(fm_ask(c, mgr, "_ZN3app8lua_bind35FighterManager__is_result_mode_implEPNS_14FighterManagerE") & 0xff); }
/* ---- a sudden death (#404 follow-up) ---------------------------------------------------------------------------
 * A match that ends in a tie (time out with the players level, or their last stocks lost on one frame) goes on with a
 * sudden death: the fighter manager's fight flag (+0xd2) goes off at TIME!/GAME!, and ~200 logic frames later on again
 * for the sudden death, in the same scene, with no new set-up (a Quickplay match, 60 ms + 1 %, both players shielding:
 * the flag off at logic frame 1800 of a 30 s match, on again ~200 frames on). Before, the flag going off ended the
 * match for rollback: the game's own set-up came back for the results, the Online step was asked "over", the other
 * player let go - and the flag coming on again was then taken for a rematch with no set-up of its own and left to the
 * game's own netcode, unarmed: the two games apart (one game's sudden death began ~200 frames after TIME!, the other's
 * ~1980), the Online step at its end state (6) while they fought, and no results on either.
 * So when the flag goes off with more than one player at the top of the ranking (the game's own
 * FighterManager::get_top_rank_player_num, the same on both games: the fight's state), the match is held as it is -
 * rollback's set-up, the players kept, their pads held to nothing - and the frames to the next fight are stepped
 * together as a match's loading is (net_countdown: the GO! freeze, net_pre_step). The Online step does what it does at
 * a tie without rollback (13.0.5, two games with the step run as the game runs it, SSBU_RB_STEP_RUN=1): some 30 logic
 * frames after TIME! the Online melee scene (main+0x15693d0) asks the step to end its session, kind 2 with code 0; the
 * step (its state 5, the other game told) ends it in a few frames (state 6, main+0x16cced0), and the scene starts a new
 * session for the sudden death (main+0x1569010 -> main+0x16d9090: states 1-3, every game's station in it, then 4). With
 * the step left out while rollback plays the match (hle_online_delay.c), that end was taken back as any other: the
 * scene stood at TIME! for good, its logic frame still; telling the scene the match was over instead (its +0x53, as the
 * step's "over" callback does: #410) did not move it on, and running the left-out step let its stale pad frames end the
 * session as "over" (+0x53 again, one game alone restarting). So through the hold (rb_sd_hold_now) that end is done as
 * the step's tail does it - its +0x66 counted down, then main+0x16cced0 (step, kind): the scene's cut-short callback,
 * state 6 - on each game at the same logic frame, and the step's new session (states 1-3) runs as the game runs it; it is
 * left out again from there. The sudden death is then the match's next fight, rollback's as the first was (net_step
 * starts every fight afresh), and its end is the match's: the results follow as after any fight. If no fight comes
 * within SD_WAIT_LF logic frames (a rule without sudden death), the match ends there, as before.
 * SSBU_RB_SUDDEN_DEATH=0: off (the flag going off ends the match, as before #410). */
#define SD_WAIT_LF 600        /* (logic frames from the flag going off: the sudden death's came ~200 on) */
#define SD_WAIT_POINTS 3600   /* (safe points: in case the logic frame stands still) */
#define RANK_TEAMS 0x71052cc5ddull      /* (13.0.5: 1 when the ranking is by teams) */
#define RANK_TOP_TEAMS 0x71052cc5f7ull  /* (the teams at the top; the players at the top at +0x5f6, get_top_rank_player_num's) */
static u32 sd_lf0;
static long long sd_points;
static int sd_hold_begin(Cpu *c) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_SUDDEN_DEATH"); on = !(e && *e == '0'); }
    if (net_mode != 2 || !net_armed || !on) return 0;
    static u64 inst = 1;
    if (inst == 1) inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
    u64 mgr = inst ? ld64(inst) : 0;
    if (!mgr || !ld64(mgr)) return 0;
    int top = (int)(fm_ask(c, mgr, "_ZN3app8lua_bind44FighterManager__get_top_rank_player_num_implEPNS_14FighterManagerE") & 0xff);
    /* (that is the players at the top in a rule without teams, left as it was in a team rule: the ranking's maker,
     * main+0x15164f0, counts the teams at the top there instead, next to it) */
    if (ld8(RANK_TEAMS) == 1) top = ld8(RANK_TOP_TEAMS);
    sd_lf0 = ld32(LOGIC_FRAME);
    fprintf(stderr, "[rb] the fight is over at logic frame %u: %d player%s at the top of the ranking%s\n", sd_lf0, top, top == 1 ? "" : "s",
            top >= 2 ? ": a tie - the match is held for a sudden death (rollback's set-up kept, the pads held to nothing)" : "");
    return top >= 2;
}
/* (hle_online_delay.c: a sudden death's hold is on - the Online step's own end of its session is done then) */
int rb_sd_hold_now(void) { return sd_holding; }
static void sd_hold_arm(Cpu *c) {
    sd_holding = 1; sd_points = 0; sd_left = 0;
    if (net_watching) rbw_watch_begin(watch_host, watch_match_id(watch_fight + 1), net_n);
    net_countdown = 1;
    net_pre_reset();   /* (the frames to the next fight stepped with the other games, as a loading) */
    (void)c;
}
static void sd_hold_end(const char *why) {
    sd_holding = 0;
    net_countdown = 0;
    dcd_pre_drop("a sudden death's hold ended");
    fprintf(stderr, "[rb] sudden death: %s: the match is over\n", why);
    online_restore();
    if (net_mode == 2) net_left_send();
    tag_restore("the fight is over");
    int rb_shadow_drop(void);
    if (rb_shadow_drop_on()) { sm_pre_reset(); rb_shadow_drop(); }   /* (the state map the hold turned on goes first) */
}
static void sd_hold_frame(Cpu *c) {
    u32 lf = ld32(LOGIC_FRAME);
    sd_points++;
    if (sd_left) { sd_hold_end("another game ended the match (it left)"); return; }
    if (lf >= sd_lf0 && lf - sd_lf0 >= SD_WAIT_LF) { sd_hold_end("no fight came within the wait"); return; }
    if (sd_points >= SD_WAIT_POINTS) { sd_hold_end("no fight came (the logic frame stood still)"); return; }
    if (sd_points % 10 == 0) {   /* (the results came instead: no sudden death in these rules) */
        static u64 inst = 1;
        if (inst == 1) inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
        u64 mgr = inst ? ld64(inst) : 0;
        if (mgr && ld64(mgr) && net_result_mode(c, mgr)) sd_hold_end("the results came instead");
    }
}
static void sd_hold_fight(void) {
    sd_holding = 0;
    fprintf(stderr, "[rb] sudden death: a fight again at logic frame %u (%d after the last one's end, %lld frames): rollback plays it, the same match\n",
            ld32(LOGIC_FRAME), (int)(ld32(LOGIC_FRAME) - sd_lf0), sd_points);
}
/* (hj6: is_result_mode came on 113 frames after the fight - mirroring began right as the results showed - but stayed on
 * in character select, so the mirroring went on there. The fighters are let go after the results, the manager staying:
 * the end is now its entry count or its fighter count changing from their values as the results began. Those, the
 * result mode, is_ready_go, the stage choice and the last set-up's first panel (a hash, every 30 frames) are logged
 * whenever one changes, to see character select come.) */
u64 net_panel0;   /* (the first panel state at the last set-up: the record builder's x0) */
/* #389: A on an Online match's results did nothing; the screen ran its countdown out (some 22 s) on both games, every
 * "pressed A" in the log all the same. The game ends those results on its own countdown alone: a layout part (its
 * state functions 0x7101d66860 / 66980 / 66aa0 / 66bc0 / 66d40, counting frames down at +0xf0, "count_%d" shown from
 * 5 s) whose last state, entered with a second left, sets its "done" byte at +0xf4; the scene goes on some 30 frames
 * after that. With the game's own lockstep closed at the fight's end (the step at its state 6), nothing else ends it.
 * So once every player has pressed A (this game's own, and the others' from MENU: each counted from
 * RESULTS_A_AFTER_MS into its own game's results, MENU's done byte saying so from then on), the countdown is put where
 * the game puts it with a second left: count 60, its last state asked - as if the time had run out, on each game as
 * soon as it has seen every A and the countdown is running (it starts some seconds into the results, after the
 * winner's scene). The part is found once by its state functions in guest memory (some 60 ms; looked for again 60
 * frames on if not there yet, up to 5 times), then only read. Nothing in a fight is touched: the results come after
 * rollback's fight is over. SSBU_RB_RESULTS_SKIP=0: off. */
#define CD_S1 0x7101d66860ull   /* (its states: counting, "count_5" at 5 s, "count_%d", the last second) */
#define CD_S2 0x7101d66980ull
#define CD_S3 0x7101d66aa0ull
#define CD_S4 0x7101d66bc0ull
#define CD_S5 0x7101d66d40ull
static int cd_part_is(u64 o) {   /* (each frame of the results, once every A is in: peek) */
    u64 w[0xf8 / 8];
    return peek(o, w, sizeof w) && w[0x40 / 8] == CD_S1 && w[0x50 / 8] == CD_S2 && w[0x60 / 8] == CD_S3 && w[0x70 / 8] == CD_S4 &&
           w[0x80 / 8] == CD_S5 && (u32)(w[0xd8 / 8] >> 32) <= 0x12;   /* (+0xdc) */
}
static u64 results_countdown_find(void) {
    static const u64 rg[][2] = {{ALIAS_BASE, ALIAS_SIZE}, {HEAP_BASE, HEAP_LIMIT}};
    for (int r = 0; r < 2; r++) {
        u64 g = rg[r][0], end = rg[r][0] + rg[r][1];
        while (g < end) {
            MEMORY_BASIC_INFORMATION mi;
            if (!VirtualQuery(G2H(g), &mi, sizeof mi)) break;
            u64 rs = (u64)(uintptr_t)mi.BaseAddress - (u64)(uintptr_t)G2H(0), re = rs + mi.RegionSize;
            if (re > end) re = end;
            if (mi.State == MEM_COMMIT && !(mi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) && (mi.Protect & (PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE))) {
                u64 b0 = rs < g ? g : rs;
                const u64 *w = (const u64 *)G2H(b0);
                size_t nw = (size_t)((re - b0) / 8);
                for (size_t i = 16; i + 16 < nw; i++)   /* (the part, 0xf8 bytes: its state functions at +0x40 .. +0x80, 16 bytes apart) */
                    if (w[i] == CD_S5 && w[i - 2] == CD_S4 && w[i - 4] == CD_S3 && w[i - 6] == CD_S2 && w[i - 8] == CD_S1) {
                        u64 o = b0 + 8 * (u64)(i - 16);
                        if (!ld8(o + 0xf4) && cd_part_is(o)) return o;   /* (not one done already: a past match's, left in memory) */
                    }
            }
            g = re > g ? re : g + 0x1000;
        }
    }
    return 0;
}
static void results_skip(long long frames) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_RESULTS_SKIP"); on = !(e && *e == '0'); }
    static long long fight = -1, next; static int done, tries; static u64 part;
    if (fight != S.fights) { fight = S.fights; done = 0; tries = 0; next = 0; part = 0; }
    if (!on || done || net_n <= 0 || net_n > 8) return;
    LONG all = (LONG)((1u << net_n) - 1);
    if ((net_results_a & all) != all) return;
    if (part && !cd_part_is(part)) part = 0;
    if (!part) {
        if (frames < next) return;
        double t0 = now_ms();
        part = results_countdown_find();
        if (!part) {
            fprintf(stderr, "[rb] results: every player pressed A, but no countdown found (looked for in %.0f ms)%s\n", now_ms() - t0,
                    ++tries >= 5 ? ": left to run out" : "");
            if (tries >= 5) done = 1; else next = frames + 60;
            return;
        }
        fprintf(stderr, "[rb] results: every player pressed A: the results' countdown found at %#llx (in %.0f ms)\n", (unsigned long long)part, now_ms() - t0);
    }
    u64 cur = ld64(part + 0x10);
    u32 count = ld32(part + 0xf0), ix = ld32(part + 0xdc);
    if (ld8(part + 0xf4) || cur == CD_S5) { done = 1; return; }   /* (its last second already) */
    if (cur != CD_S1 && cur != CD_S2 && cur != CD_S3 && cur != CD_S4) return;   /* (not counting yet: the winner's scene) */
    if (count <= 60 || count > 60 * 600) return;
    st32(part + 0xf0, 60);
    st32(part + 0x90 + 4ull * ix, 5);   /* (its last state, as 0x7101d66bc0 asks it at count 60) */
    fprintf(stderr, "[rb] results: every player pressed A: the countdown ended (%u frames left -> 60, its last state asked)\n", count);
    done = 1;
}
static void net_results_frame(Cpu *c) {
    static long long fight_seen = -1, frames;
    static u64 mgr0;
    static double t0;
    static int ended, rm_last;
    static double t_end;
    static u64 cnt0, num0, seen[6];
    static u64 inst = 1;
    if (inst == 1) inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
    u64 mgr = inst ? ld64(inst) : 0, impl = mgr ? ld64(mgr) : 0;
    if (fight_seen != S.fights) {   /* a fight just ended */
        fight_seen = S.fights; mgr0 = mgr; t0 = now_ms(); frames = 0; ended = 0; rm_last = -1; memset(seen, 0xff, sizeof seen);
        memset((void *)net_menu_remote, 0, sizeof net_menu_remote); InterlockedExchange(&net_menu_mine, 0);
        InterlockedExchange(&net_results, 0); InterlockedExchange(&net_results_a, 0);
    }
    frames++;
    if (net_online && (mgr != mgr0 || now_ms() - t0 > 120000)) {   /* (an Online match's results: the scene gone, or 2 minutes on) */
        online_forget(mgr != mgr0 ? "the fight's scene is gone" : "2 minutes after the fight"); net_armed = 0;
        InterlockedExchange(&net_results, 0);
        return;
    }
    if (ended && now_ms() - t_end > 15000) return;   /* (then character select alone: the fighter manager no longer asked) */
    int rm = impl ? net_result_mode(c, mgr) : 0;
    u64 cnt = impl ? fm_ask(c, mgr, "_ZN3app8lua_bind32FighterManager__entry_count_implEPNS_14FighterManagerE") & 0xffffffff : 0, num = impl ? fm_ask(c, mgr, "_ZN3app8lua_bind38FighterManager__total_fighter_num_implEPNS_14FighterManagerE") & 0xffffffff : 0;
    u64 rg = impl ? fm_ask(c, mgr, "_ZN3app8lua_bind32FighterManager__is_ready_go_implEPNS_14FighterManagerE") & 0xff : 0;
    static u64 ph;
    if (frames % 30 == 1) { u8 panel[0x460]; ph = net_panel0 && peek(net_panel0, panel, sizeof panel) ? hfnv(0xcbf29ce484222325ull, panel, sizeof panel) : 0; }
    u64 v[6] = {(u64)rm, cnt, num, rg, ld32(0x710530a968ull), ph};
    if (memcmp(v, seen, sizeof v) && frames < 20000)
        fprintf(stderr, "[rb] results: frame %lld after the fight: result mode %llu, entry count %llu, fighters %llu, ready-go %llu, stage choice %llu, panel 1 %016llx\n",
                frames, v[0], v[1], v[2], v[3], v[4], v[5]);
    memcpy(seen, v, sizeof v);
    rm_last = rm;
    if (!net_results) {
        if (!ended && rm) {
            net_results_t0 = now_ms(); InterlockedExchange(&net_results_a, 0);
            InterlockedExchange(&net_results, 1); cnt0 = cnt; num0 = num;
            fprintf(stderr, "[rb] results: this game's A and B pressed on every player's card too (entry count %llu, fighters %llu)\n", cnt, num);
        }
        return;
    }
    const char *end = !rm ? "the results are over" : cnt != cnt0 || num != num0 ? "the fighters are let go (character select)" : mgr != mgr0 ? "the fight's scene is gone"
                    : now_ms() - t0 > MENU_MAX_MS ? "3 minutes on" : NULL;
    if (end) {
        InterlockedExchange(&net_results, 0); ended = 1; t_end = now_ms();
        fprintf(stderr, "[rb] results: %s: A and B no longer mirrored\n", end);
        tag_restore("the results are over");
        if (net_online) { online_forget("the results are over"); net_armed = 0; }   /* (the next Online match: other players, maybe) */
        return;
    }
    for (int p = 0; p < net_n; p++)
        if (p != net_local && net_menu_remote[p] && now_ms() - menu_heard_ms[p] > 500) InterlockedExchange(&net_menu_remote[p], 0);
    RbnMenu m = {net_local < 0 ? 0 : net_local, (int)net_menu_mine, net_local >= 0 && (net_results_a & (1L << net_local)) ? 1 : 0};
    u8 out[RBN_MENU_BYTES];
    size_t k = rbn_menu_build(out, sizeof out, &m);
    if (k && net_local >= 0) rbl_send(out, (int)k);
    static LONG mine_was;
    if (m.buttons & ~mine_was & 1) {
        fprintf(stderr, "[rb] results: this game's player pressed A\n");
        if (net_local >= 0 && now_ms() - net_results_t0 >= RESULTS_A_AFTER_MS) InterlockedOr(&net_results_a, 1L << net_local);
    }
    mine_was = m.buttons;
    results_skip(frames);
}

static void net_hello_wait(void) {
    if (hs_agreed) return;
    fprintf(stderr, "[rb] handshake: the match is being set up but the seed is not agreed: waiting for the other games (up to 10 min)\n");
    double t0 = now_ms();
    while (!hs_agreed && now_ms() - t0 < 600000) {
        net_hello(1);
        net_wait_say(net_pending ? "Waiting for the room's players..." : net_local == 0 ? "Waiting for players to join..." : "Waiting for the host...");
        Sleep(16);
    }
    net_wait_say(NULL);
    if (hs_agreed) {
        fprintf(stderr, "[rb] handshake: agreed after %.1f s of waiting\n", (now_ms() - t0) / 1000);
        for (int k = 0; k < 5; k++) { net_hello_send(); Sleep(20); }   /* (player 2's answer, again: one lost would leave player 1 waiting) */
    } else fprintf(stderr, "[rb] handshake: no agreement after 10 min: going on (the start may differ)\n");
}

static void savestates(Cpu *c, u64 frame) {
    static int ready, prev_save, prev_load;
    if (!ready) {
        ready = 1;
        const char *e = getenv("SSBU_RB_AUTO");
        if (e && sscanf(e, "%lld,%lld,%lld", &auto_at, &auto_every, &auto_left) >= 2)
            fprintf(stderr, "[rb] auto test: save at fight frame %lld, then load every %lld frames, %lld times\n", auto_at, auto_every, auto_left);
        else auto_at = -1;
        e = getenv("SSBU_RB_VERIFY");
        if (e && sscanf(e, "%lld,%lld,%lld", &ver_at, &ver_k, &ver_rounds) >= 2)
            fprintf(stderr, "[rb] replay check: save at fight frame %lld, reference %lld frames later, %lld replays\n", ver_at, ver_k, ver_rounds);
        else ver_at = -1;
        e = getenv("SSBU_RB_BENCH");
        if (e && sscanf(e, "%lld,%lld", &bench_from, &bench_n) == 2)
            fprintf(stderr, "[rb] save benchmark: a save at every fight frame from %lld, %lld times\n", bench_from, bench_n);
        else bench_from = -1;
        e = getenv("SSBU_RB_RING");
        int size = 0;
        if (e && sscanf(e, "%lld,%lld,%lld,%lld,%d", &ring_from, &ring_every, &ring_depth, &ring_left, &size) >= 4 && ring_depth >= 1) {
            if (size <= ring_depth) size = (int)ring_depth + 2;
            rb_ring_size(size);
            rb_quiet(1);
            fprintf(stderr, "[rb] ring test: from fight frame %lld a save every frame (%d kept); every %lld frames back %lld, %lld times; "
                    "each frame's fight hash checked against its first pass\n", ring_from, size, ring_every, ring_depth, ring_left);
            {   /* (SSBU_RB_RING_HIDE=1: the catch-ups' frames but the last not drawn, as a net catch-up's: SSBU_PRESENT_HASH's test) */
                const char *h = getenv("SSBU_RB_RING_HIDE");
                if (h && *h == '1') { extern volatile int gpu_hide_fast; gpu_hide_fast = 2; }
            }
        } else ring_from = -1;
        e = getenv("SSBU_RB_NET");
        /* (started online, net_rollback_default: SSBU_RB_NET=online's mode unless another is set - the game's own matches,
         * Quickplay and Local Wireless rooms, with rollback when both games have it; SSBU_RB_NET=off for none) */
        {   const char *rb = getenv("SSBU_RB");
            if (!(e && *e) && !(rb && *rb == '0') && net_rollback_default()) {
                e = "online";
                fprintf(stderr, "[rb] net mode: started online: Quickplay and Local Wireless room matches with rollback (SSBU_RB_NET=online's)\n");
            }
        }
        /* (R7: relay[,<player>[,<delay>[,<frames>]]], the link through the netplay relay: hle_rb_relay.c) */
        int via_relay = e && !strncmp(e, "relay", 5) && (e[5] == 0 || e[5] == ',');
        net_online = e && !strncmp(e, "online", 6) && (e[6] == 0 || e[6] == ',');
        net_mode = e && !strncmp(e, "loop", 4) ? 1 : e && (!strncmp(e, "net,", 4) || via_relay || net_online) ? 2 : 0;
        if (net_mode == 2) {
            net_lag_hi = -2;
            /* (M7: SSBU_RB_NET_PLAYERS=<n>, the host's: how many play, 2-4; the others take it from the host's hello.
             * R7, relay,auto: every game's, the room's order waiting for that many) */
            const char *np = getenv("SSBU_RB_NET_PLAYERS");
            if (np && atoi(np) >= 2 && atoi(np) <= 4) net_n = atoi(np);
            int ok;
            net_delay = -1;   /* (no delay given: chosen at the handshake from the measured round trip, in every mode; a fixed 2
                               * waited for the peer's pads almost every frame at 130 ms one way - NET130, 2026-11-24) */
            if (net_online) {
                /* (the game's Online mode: online[,<delay>[,<frames>]]; each match's players come from its set-up, online_setup) */
                net_delay = -1;
                if (e[6] == ',') sscanf(e + 7, "%d,%d", &net_delay, &net_frames);
                online_delay_set = net_delay;
                net_pending = 1; net_local = -1; net_n = 2;
                ok = rbl_open_relay(RBL_ONLINE, net_n);
            } else
            if (via_relay) {
                /* <player>: auto (the default: by virtual address in the room, hle_rb_relay.c), 0-3, or -1 (the host gives one) */
                char who[16] = "auto", *end = NULL;
                if (e[5] == ',') sscanf(e + 6, "%15[^,],%d,%d", who, &net_delay, &net_frames);
                long v = strtol(who, &end, 10);
                net_pending = !strcmp(who, "auto");
                ok = net_pending || (end != who && !*end && v >= -1 && v <= 3);
                net_local = net_pending ? -1 : (int)v;
                ok = ok && rbl_open_relay(net_pending ? RBL_AUTO : net_local, net_n);
            } else
            /* (Host/Join: player -1, a joining game: its number comes from the host; it needs the host's address) */
            ok = sscanf(e + 4, "%d,%d,%d,%d,%d,%63s", &net_local, &net_port, &net_peer_port, &net_delay, &net_frames, net_host) >= 3 && net_local >= -1 &&
                 net_local <= 3 && !(net_local < 0 && !strcmp(net_host, "*")) && rbl_open(net_local, net_port, net_host, net_peer_port);
            if (!ok) {
                if (via_relay) fprintf(stderr, "[rb] net mode: SSBU_RB_NET=relay[,<player auto|0-3|-1>[,<delay>,<frames>]] not usable (%s): off\n", e);
                else fprintf(stderr, "[rb] net mode: SSBU_RB_NET=net,<player 0-3, -1 to join>,<my port>,<peer port>[,<delay>,<frames>,<host>] not usable (%s): off\n", e);
                net_mode = 0; net_pending = 0;
            } else {
                if (rerun_save < 0) { const char *r = getenv("SSBU_RB_RERUN_SAVE"); rerun_save = r && *r ? atoi(r) : 3; }
                rb_ring_size(rbn_max_back() + 3);
                rb_quiet(1);
                if (net_frames < (1 << 19)) net_frames = 1 << 19;   /* (the whole fight: some 2.4 hours of frames) */
                /* (#145: players play with their own controllers; the bot only when a test asks for it, SSBU_RB_NET_LIVE=0
                 * or SSBU_RB_NET_BOT=<kind>. Before, the bot was the default and a real player's controls did nothing) */
                {   const char *l = getenv("SSBU_RB_NET_LIVE"), *b = getenv("SSBU_RB_NET_BOT");
                    net_live = l && *l ? *l != '0' : !(b && *b); }
                fprintf(stderr, "[rb] net mode: this game's player plays with %s\n", net_live ? "its controllers (live)" : "its bot");
                char dl[48];
                if (net_delay < 0) snprintf(dl, sizeof dl, "%s", net_local == 0 ? "from the round trip" : "the host's");
                else snprintf(dl, sizeof dl, "%d%s", net_delay, net_local != 0 ? " (the host's counts)" : "");
                if (net_local == 0) rbl_players(net_n);
                if (net_online) fprintf(stderr, "[rb] net mode: the game's Online mode: each match's players and numbers from its set-up; input delay %s\n", dl);
                else if (net_pending) fprintf(stderr, "[rb] net mode: this game's player number comes from the room (%d players); input delay %s\n", net_n, dl);
                else if (net_local < 0) fprintf(stderr, "[rb] net mode: this game joins: its player number comes from the host; input delay %s\n", dl);
                else fprintf(stderr, "[rb] net mode: this game plays player %d%s; input delay %s; fight hashes of the first %d frames compared\n",
                             net_local + 1, net_local == 0 ? " (the host)" : "", dl, net_frames);
                if (net_local == 0) fprintf(stderr, "[rb] net mode: %d players (SSBU_RB_NET_PLAYERS)\n", net_n);
            }
        }
        if (net_mode == 1) {
            if (e[4] == ',') sscanf(e + 5, "%d,%d,%d,%d,%d", &net_delay, &net_lag_lo, &net_lag_hi, &net_loss, &net_frames);
            if (rerun_save < 0) { const char *r = getenv("SSBU_RB_RERUN_SAVE"); rerun_save = r && *r ? atoi(r) : 3; }
            rb_ring_size(rbn_max_back() + 3);
            rb_quiet(1);
            fprintf(stderr, "[rb] loop mode (M5): player 2's pads through rb_net, delay %d, lag %d..%d frames, %d%% lost; fight hashes of the first %d frames\n",
                    net_delay, net_lag_lo, net_lag_hi, net_loss, net_frames);
        }
    }
    if (net_mode == 2 && net_online && (S.in_fight || online_match)) online_here_busy();
    if (net_mode && S.in_fight && (net_mode != 2 || net_armed)) { net_step(c, frame); return; }
    io_live = 0;   /* (SSBU_RB_IO_BARRIER: no fight safe points now) */
    if (kernel_rb_late()) kernel_rb_start_late();   /* (SSBU_RB_LATE_START: the fight is over, nothing rolls back any more) */
    rb_ring_let_go();   /* (SSBU_RB_LATE_END: the fight's states are dropped, so every one of them goes) */
    {   static long long said;   /* (S.fights of the last line) */
        u32 n = kernel_rb_leaving();
        if (n && !S.in_fight && !rb_ring_count() && said != S.fights) { said = S.fights; fprintf(stderr, "[rb] late end: %u ended guest thread(s) still parked with no state kept\n", n); } }
    if (net_mode && !S.in_fight && rg_last) rg_end();
    /* (net mode: a fight that ended before <frames> still gets its report, and the whole fight is checked:
     * the launcher's 7200 is a floor, not a window - twopc8's report never came, its fight ending sooner) */
    if (net_mode == 2 && !S.in_fight && net_got && pace_pending) { pace_pending = 0; pace_verdict(); rb_io_summary(); perf_summary((pace_end_ms - net_t0) / 1000, pace_now.key - net_key0); }   /* (the whole fight's, not the first <frames> of it that net_report covers) */
    if (net_mode == 2 && !S.in_fight && net_got && !net_done) {
        net_done = 1; net_report(); ch_have_mine = 0; memset(ch_have_peer, 0, sizeof ch_have_peer);
        rules_have = 0; rules_id = 0; rules_chunks = 0;   /* (the next set-up's rules again: the host's may change) */
        /* (an Online match: its players are forgotten once its results are over, net_results_frame: until then the other
         * player's controller slot stays one here, or the game would stop at its "connect a controller" screen) */
    }
    /* M5 step 3b: the same start on both games. The match set-up (13.0.4 0x71014d8620) stores the next
     * value of the game's global xorshift128 (4 words, 13.0.5 0x71052391c0: 13.0.4's 0x71052381c0 one page
     * on, as all of main's data) in the match block, and the fight's random set-up, the starting sides
     * among it, comes from that; the menus advance the generator, so two games had different starts
     * about half the time (ssbu-recomp PR #116's handshake found the store: debug_mode.c). Outside fights,
     * with SSBU_RB_SEED, it is set from the seed at every safe point, so the set-up draws the same in both
     * games. (Until a handshake agrees on the seed between two PCs: the same SSBU_RB_SEED on both.) */
    if (net_mode == 2 && !S.in_fight) net_hello(0);
    if (net_mode == 2 && !S.in_fight && net_online && !online_match) { online_here(); online_arena_note(); }
    if (net_mode == 2 && net_online) online_left_over(S.in_fight || fight_flag());
    if (net_mode == 2 && !S.in_fight) net_seed_global("menus");
    if (net_mode == 2 && !S.in_fight && frame % 30 == 0) { void online_penalty_watch(const char *where); online_penalty_watch("menus"); }   /* (hle_online_delay.c) */
    if (net_mode == 2 && !S.in_fight) { void online_penalty_test(Cpu *c); online_penalty_test(c); }   /* (hle_online_delay.c: SSBU_NET_PENALTY_TEST) */
    /* (net mode, from a match set-up until the fight: each frame waits for the game's other threads to be at a
     * wait - loading done - up to SSBU_RB_NET_SETTLE_MS (default 500). The fighters' entrances begin once their
     * files are loaded, checked each frame, so the frame they began on followed each PC's disk: the slower PC
     * had Steve's entrance 90 frames later and Kazuya's a frame apart, the same in three runs (twopc2-4).) */
    static double settle_limit = -1;
    if (settle_limit < 0) { const char *e = getenv("SSBU_RB_NET_SETTLE_MS"); settle_limit = e && *e ? atof(e) : 0; }   /* (off by default from twopc13: it made the countdown stutter and didn't help) */
    if (net_mode == 2 && !S.in_fight && net_countdown && settle_limit > 0) {
        double limit = settle_limit;
        static long long settled, timed_out;
        static double settle_ms;
        u32 alive, waiting, sleeping, nbusy; u64 busy[16];
        double t0 = now_ms();
        for (;;) {
            kernel_rb_census(c->thread, &alive, &waiting, &sleeping, busy, 16, &nbusy);
            if (!nbusy || now_ms() - t0 >= limit) break;
            Sleep(0);
        }
        settle_ms += now_ms() - t0;
        if (nbusy) timed_out++; else settled++;
        if ((settled + timed_out) % 60 == 1 || nbusy)
            if (timed_out <= 20)
                fprintf(stderr, "[rb] net mode, before the fight: frame %lld settled, %lld timed out (%.0f ms waited in all)%s\n",
                        settled, timed_out, settle_ms, nbusy ? ": a thread stayed busy" : "");
    }
    if (net_mode == 2 && !S.in_fight && net_countdown) net_pre_fight(c, frame);   /* (the GO! freeze) */
    {   int ra_pre_point(Cpu *c, u64 frame);
        if (!S.in_fight && ra_pre_point(c, frame)) return; }
    if (net_mode == 2 && net_armed && !S.in_fight && !net_countdown && net_got) net_results_frame(c);   /* (the results screen; not after the controls screen's test fight: no match was set up) */
    {   int runahead_point(Cpu *c, u64 frame);
        if (S.in_fight && (!S.idle || ra_engaged) && runahead_point(c, frame)) return; }   /* (turned on mid-fight: from the next fight) */
    if (ring_from >= 0 && S.in_fight && S.frames >= ring_from) { ring_test(c, frame); return; }
    /* SSBU_RB_BENCH=<frame>,<count> (M3): a save at every fight frame from <frame>, <count> of them,
     * as rollback's per-frame capture would do; before a replay check's save, that save is a
     * page-by-page one too, which the check then tests. */
    if (bench_from >= 0 && S.in_fight && S.frames >= bench_from && S.frames < bench_from + bench_n) {
        rb_save(c, frame);
        return;
    }
    if (ver_at >= 0 && S.in_fight && ver_phase < 3) {
        if (ver_phase) ver_since++;
        /* A game counter, 0x71052c5184, that moves once per logic frame: which safe points ran more
         * than one (the game catching up), as a list of "frame:+n" after each save or load. */
        static u32 prev_count; static char steps[512]; static size_t ns;
        u32 count = ld32(0x71052c5184ull);
        if (ver_phase && ver_since > 0 && count - prev_count != 1 && ns < sizeof steps - 16)
            ns += snprintf(steps + ns, sizeof steps - ns, " %lld:+%d", ver_since, (int)(count - prev_count));
        prev_count = count;
        if (ver_phase && ver_since == ver_k) {
            fprintf(stderr, "[rb] verify phase %d: counter %u after %lld frames; safe points that were not one logic frame:%s\n",
                    ver_phase, count, ver_since, ns ? steps : " none");
            ns = 0; steps[0] = 0;
        }
        fight_hash(c, ver_phase ? ver_since : 0);
        if (ver_phase == 2 && ver_since == ver_k) {
            if (!hash_first_bad) fprintf(stderr, "[rb] fight hash: replay %lld matches the reference on all %lld frames\n", ver_round + 1, ver_k);
            fprintf(stderr, "[rb] input tape: %lld pad reads recorded, %lld played back so far\n", tape_recorded, tape_replayed);
            hash_first_bad = 0;
        }
        if (ver_phase == 0 && S.frames == ver_at) { ver_phase = 1; ver_since = 0; rb_save(c, frame); return; }
        if (ver_phase == 1 && ver_since == ver_k) { rb_ref_capture(c); ver_phase = 2; ver_since = 0; rb_load(c, frame); return; }
        if (ver_phase == 2 && ver_since == ver_k) {
            rb_ref_compare(c, ++ver_round);
            if (ver_round >= ver_rounds) { ver_phase = 3; return; }
            ver_since = 0;
            rb_load(c, frame);
            return;
        }
        return;   /* (no hotkeys while it runs) */
    }
    if (S.in_fight) fight_hash(c, 0);
    if (auto_at >= 0 && S.in_fight) {
        if (S.frames == auto_at) { auto_next = S.frames + auto_every; rb_save(c, frame); return; }
        if (S.frames > auto_at && S.frames >= auto_next && auto_left > 0) { auto_left--; auto_next = S.frames + auto_every; rb_load(c, frame); return; }
    }
    int focused = gfx_window_focused();
    int save = focused && (GetAsyncKeyState(VK_F7) & 0x8000), load = focused && (GetAsyncKeyState(VK_F8) & 0x8000);
    int new_save = save && !prev_save, new_load = load && !prev_load;
    prev_save = save; prev_load = load;
    if (new_save) rb_save(c, frame);
    else if (new_load) rb_load(c, frame);
}

/* FUN 0x71038701e0: the graphics module's frame end (13.0.4 0x710386fc30, as ssbu-recomp's
 * fighter_host.c fh_frame_end, SSBU_DETERMINISTIC), through its frame hook (FRAME_HOOK_END). It compares the refresh count of the game's
 * vsync count thread with the count at the last frame and reports the difference less one,
 * "dropped" refreshes, through its third argument (result code 0xF0044007 / 0xF0044005): the game
 * then runs that many EXTRA logic frames. That count follows wall time, so a replay ran 0-3 more
 * logic frames than the run it repeats. In a fight the report is cleared: one logic frame per
 * main loop iteration, always. SSBU_RB_DROPS=1 leaves it (the game's own catching up). */
static int keep_drops = -1;
static long long drops_cleared, drop_reports;
static void frame_end_before(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    seg_fe_in = now_ms();
}
static void frame_end_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    u64 p1 = args[0], p3 = args[2];   /* (as the game called it) */
    seg_fe_out = now_ms();
    mods_error_tick(c);   /* (a match stopped for its mods, below) */
    quit_held_tick(c);   /* (SSBU_QUIT_NOERR: an error held for the opponent-quit notice, below) */
    /* (net mode: outside fights too: the entrance and the countdown before "GO" run on logic frames as well,
     * and a slower PC caught up there with extra ones: two PCs began the fight a frame apart, animations and
     * an idle variant's random draw out of step (twopc3: Kazuya's wait motion at frame 63 on one PC, 64 on the
     * other, Steve on another motion and one draw more). In the menus a lagging PC then runs slower instead.) */
    /* (v0.9.4b: and from the match set-up to GO!, always. v0.9.4's waits there for the others (net_pre_step) left
     * refreshes undone, which the game then ran as extra logic frames: one more just before GO! on the game that had
     * waited, so its fight began at logic frame 2 and the other's at 1, and they went apart 4.5 s in, a match over the internet, 11-01) */
    if (!rb_on || !p3 || !(S.in_fight || (net_mode == 2 && (net_early_on() || net_countdown)))) return;
    if (keep_drops < 0) { const char *e = getenv("SSBU_RB_DROPS"); keep_drops = e && *e == '1'; }
    u64 n = ld64(p3);
    if (!n || keep_drops) return;
    drop_reports++; drops_cleared += (long long)n;
    if (rb_log || drop_reports <= 5) fprintf(stderr, "[rb] frame end reported %llu dropped refreshes (fight frame %lld): cleared (%lld reports, %lld frames so far)\n",
                                             (unsigned long long)n, S.frames, drop_reports, drops_cleared);
    st64(p3, 0);
    if (p1 && (ld32(p1) == 0xF0044007u || ld32(p1) == 0xF0044005u)) st32(p1, 0);
}

/* ---- M4: re-run frames without their drawing --------------------------------------------
 * While rb_fast > 1 (the frames a load runs again, all but the last, whose picture is shown next),
 * the main loop's presentation work is left out, as ssbu-recomp's rollback re-run passes do
 * (runahead.c ra_kick2 and ring_simulation.c's "lite" list, 13.0.4 addresses mapped by that
 * project's verified table, hostrt.c g_code_13_0_5):
 *  - SSBU_RB_SKIP=<mask> (default 0; was 49, the PR's, which crashed long fights): the job-group kicks (FUN 0x7103549720) called
 *    from: 1 the render preparation (0x710374a0d4 - the safe point's own call - 0x710374baa8,
 *    0x710374bad8, 0x710374bb08); 16 preparation list A (0x7103749aac); 32 list B (0x7103749b48);
 *  - SSBU_RB_LITE=<mask> (default 49: all but 2, 4, 8 and 64, see skip_flags): the presentation callees of the main loop (FUN
 *    0x7103747820, 0x6000 bytes), by group: 1 camera, 2 UI, 4 lighting, 8 render layers,
 *    16 recorder, 32 dynamic resolution, 64 effect emitter tick; each returns a fixed value.
 * The fight hash then says whether the frames after are still the same. */
#define MAIN_LOOP_LO 0x7103747820ull
#define MAIN_LOOP_HI 0x710374d820ull
static void skip_flags(void) {
    const char *e = getenv("SSBU_RB_SKIP"), *l = getenv("SSBU_RB_LITE");
    skip_mask = e && *e ? atoi(e) : 0;   /* (was 49, the PR's: leaving the job-group kicks out of re-run frames crashed long
                                          * fights - a null read in the job system or the game after some 4 000 - 14 000 logic
                                          * frames of rollbacks, often as the fight ended; the very same fight (stress3 / stress4,
                                          * bots, 6359 frames) crashed at the winner screen with 49 and finished with 0) */
    lite_mask = l && *l ? atoi(l) : 49;    /* (not 64 either, the effect emitter tick: effects made in re-run frames and never ticked crashed the
                                            * fight's end after many rollbacks - main+0x35c4580 - the same fight crashing with it skipped (stress5)
                                            * and finishing twice without (stress7) and with no lite skips at all (stress6)) */   /* (not 4, lighting: fighters and items drew flat green from then on, and it saved nothing measurable;
                                            * not 2, UI: the HUD's animations ("GO!", the stock counter after a KO) jittered and stuck in the game
                                            * that rolled back most, every load putting them back and the re-run frames not moving them on: ui1;
                                            * not 8, the render layers, while the UI runs: was 57, and after some rollbacks of 2 frames or more
                                            * the next picture's HUD looked drawn twice over - for one picture the see-through name bars went solid
                                            * black and the stock icons brighter, a flicker under lag (why is not traced). Ring test 300,10,7, 400
                                            * pictures compared: 17 to 25 such pictures a run with 57, none with 49 or 0, none without rollbacks; the
                                            * same with the catch-ups hidden as a net one's (SSBU_RB_RING_HIDE=1): 15 with 57, none with 49; the
                                            * catch-ups not measurably slower) */
}
static int kick_skipped(u64 lr) {
    if (rb_fast <= 1) return 0;
    if (skip_mask < 0) skip_flags();
    int prep = lr == SAFE_POINT || lr == 0x710374baa8ull || lr == 0x710374bad8ull || lr == 0x710374bb08ull;
    int la = lr == 0x7103749aacull, lb = lr == 0x7103749b48ull;
    if (((skip_mask & 1) && prep) || ((skip_mask & 16) && la) || ((skip_mask & 32) && lb)) { kicks_skipped++; return 1; }
    /* 2: the render list's kick (0x710374c688). Its culling job sets a byte the main loop spins on
     * (13.0.4 0x7103749f48), [0x71053375a8] + 0x140 (13.0.4 0x71053365a8, data one page on): set
     * here instead, as the PR's runahead.c ra_kick2 does. The PR measured 0.3% of the picture changed.
     * HERE IT CRASHES (rend_crash: a task worker calls a stale pointer from the job runner in the
     * first rollbacks): not in the default mask. */
    if ((skip_mask & 2) && lr == 0x710374c688ull) {
        u64 p = ld64(0x71053375a8ull);
        if (p) st8(p + 0x140, 1);
        kicks_skipped++;
        return 1;
    }
    return 0;
}
/* (round 6) SSBU_RB_LITE_POST1=1 (off: its pictures not looked at yet): the catch-up's last frame leaves its presentation
 * work out too until it reads its pads - from its safe point to the poll the main loop finishes the frame BEFORE the one
 * shown (1.4 ms against 0.55 lite); from the poll on it is the frame shown, and runs whole as before. */
static int lite_post1 = -1; static volatile int lite_in_post;
static int lite_skipped_now(Cpu *c, int grp) {
    if (lite_post1 < 0) { const char *e = getenv("SSBU_RB_LITE_POST1"); lite_post1 = e && *e == '1'; }
    if (rb_fast <= 0 || (rb_fast == 1 && !(lite_post1 && lite_in_post))) return 0;
    /* The game records a picture's passes a frame before it hands them to the GPU, and group 1 is where: the picture shown
     * after a catch-up (submitted with 1 frame left) is recorded with 2 left. Left out there too, all its draws went to no
     * target, or to one left set (an effect on the finished picture), and what was shown was that buffer's old picture:
     * 3 frames back, for one frame, at every rollback of 2 frames or more. */
    if (grp == 1 && rb_fast == 2) return 0;
    if (lite_mask < 0) skip_flags();
    u64 lr = c->x[30];
    if (!(lite_mask & grp) || lr < MAIN_LOOP_LO || lr >= MAIN_LOOP_HI) return 0;
    lite_skipped++;
    return 1;
}
/* (hle_rb_wraps.c: the presentation callees' wraps ask this) */
int rb_lite_skip(Cpu *c, int group) { return lite_skipped_now(c, group); }

/* ---- SKIPF and the Lua collector (SSBU Arena's 4774203 / f9b673b and 0bde20e, ported as switches; ON by default since
 * v0.5.0, round 7: SSBU_RB_SKIPF=37 (was 63, then 53; bits 1, 3 and 4 run, see rb_skipf), SSBU_RB_GC_RERUN=0, SSBU_RB_GC_CATCH=0 - pairs of games stayed identical with them;
 * SSBU_RB_SKIPF=0, SSBU_RB_GC_RERUN=1, SSBU_RB_GC_CATCH=1: as before) ---------------------------------------------------------------------
 * SSBU_RB_SKIPF=<bits>: hle_rb_wraps.c's six functions return at once in a frame run again (a catch-up's, the main
 * thread's, in a fight). Bit n: the n-th of the list. The summary counts the calls left out.
 * The collector: the main loop runs steps of the Lua garbage collector while its frame has time left (by the clock: how
 * much it does is no part of the simulation). SSBU_RB_GC_RERUN=0: a frame run again runs none - the step returns at once
 * with x20 = 0, the loop's limit (the function is an exact-callee in tools/hooks.txt, so the caller reads x20 back), and
 * the loop ends at its next check. Either way the summary says how many steps ran and how long, in real frames and in
 * frames run again: what the collector costs here. */
static int skipf_bits = -1, gc_rerun = -1;
static long long skipf_n[6];
/* (round 6) The collector in a real frame fills the time the frame has left, by the clock: a tick with a rollback that got
 * shorter was given back to it (the frame's last part went from 0.7 to 2.2 ms as the load and the frames run again shrank).
 * SSBU_RB_GC_CATCH=0: none in the real frame that ends a catch-up either (the frame the player waits for; the frames after
 * it run it as always). SSBU_RB_GC_MS=<ms>: at most that much of it in any real frame of a fight (SSBU Arena's GC_MS). */
static int gc_catch = -1; static double gc_cap_ms = -1;
int rb_skipf(Cpu *c, int which) {
    if (skipf_bits < 0) { const char *e = getenv("SSBU_RB_SKIPF"); skipf_bits = e && *e ? (int)strtol(e, NULL, 0) : 37; }   /* (37: bits 0, 2 and 5. Was all six, 63, since v0.5.0 round 7, then 53; 0: none. Bit 4 (7101358ef0) calls FighterAIManager::process_begin (710030c710), the computer players' step of the frame, part of the fight, and the Ice Climbers' partner is a computer player: without it the re-run frames of a fight with Ice Climbers drew none of the 6 numbers a frame that generator 4 gives there, and the two games went apart at the first rollbacks (0.5.0 to 0.6.3; SSBU Arena the same until its 0.2.85). Skipping bit 3 (7101357e20) in re-run frames made the name tag above the fighter bounce in rollback room matches; bit 1 (71022dec30) also stays running, as skipping it was the v0.5.0 stutter, see #508) */
    if (!(skipf_bits >> which & 1) || rb_fast <= 0 || !S.in_fight || c->thread != rb_main_kthread) return 0;
    skipf_n[which]++;
    return 1;
}
void rb_gc_step(Cpu *c, GuestFn *orig) {
    if (!rb_on || !S.in_fight || c->thread != rb_main_kthread || c->x[30] != 0x71037480c0ull) { orig(c); return; }
    if (gc_rerun < 0) { const char *e = getenv("SSBU_RB_GC_RERUN"); gc_rerun = e && *e && *e != '0'; }   /* (none by default since v0.5.0, round 7; 1: as before) */
    int again = rb_fast > 0;
    if (again && !gc_rerun) { gc_skipped++; c->x[20] = 0; return; }
    if (gc_catch < 0) { const char *e = getenv("SSBU_RB_GC_CATCH"), *m = getenv("SSBU_RB_GC_MS"); gc_catch = e && *e && *e != '0'; gc_cap_ms = m && atof(m) > 0 ? atof(m) : 0; }
    if (!again && ((!gc_catch && gc_catch_tick) || (gc_cap_ms > 0 && gc_frame_ms >= gc_cap_ms))) { gc_skipped++; c->x[20] = 0; return; }
    double t0 = now_ms();
    orig(c);
    double d = now_ms() - t0;
    gc_ms[again] += d; gc_n[again]++;
    if (!again) gc_frame_ms += d;
}
static void gc_skipf_summary(void) {
    fprintf(stderr, "[rb] Lua collector in the main loop: %lld steps in real frames (%.1f ms), %lld in frames run again (%.1f ms), %lld left out; "
            "functions left out of frames run again (SSBU_RB_SKIPF %d): %lld %lld %lld %lld %lld %lld\n",
            gc_n[0], gc_ms[0], gc_n[1], gc_ms[1], gc_skipped, skipf_bits < 0 ? 0 : skipf_bits, skipf_n[0], skipf_n[1], skipf_n[2], skipf_n[3], skipf_n[4], skipf_n[5]);
    memset(gc_n, 0, sizeof gc_n); memset(gc_ms, 0, sizeof gc_ms); memset(skipf_n, 0, sizeof skipf_n); gc_skipped = 0;
}

/* ---- a catch-up's frames get the buffers their first pass got ----------------------------------
 * The game keeps data per display buffer (the camera's among it) and picks it by the slot DequeueBuffer
 * gives. The buffer queue is the host's (ipc_vi.c): a load puts its slot states back (vi_rb_load), but a
 * catch-up's frames are freed at once and not paced, so they were given the slots in another order than
 * their first pass. The per-buffer data was then a buffer out of step, and every rollback moved the
 * camera back and forth (the "earthquake screen"; measured with ring tests 300,10,4 and 300,8,2: the
 * camera's block differed from the first pass on 20-70% of the frames shown, none with this). ipc_vi.c
 * asks these. SSBU_RB_SLOT_ORDER=0: as before. */
static int slot_order_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_SLOT_ORDER"); on = !(e && *e == '0'); }
    return on;
}
/* (a rollback's load or catch-up is under way, and the slot order is kept) */
int rb_vi_catchup(void) { return rb_catchup && slot_order_on(); }
/* DequeueBuffer, under the queue's lock: `dflt` the slot it would give, `freemask` the free ones. A
 * normal fight frame's slot is kept by logic frame; a catch-up's frame is given that slot again when free. */
int rb_dequeue_pick(u64 freemask, int dflt) {
    static u32 key_at[4096]; static u8 slot_at[4096], kept[4096];
    if (!S.in_fight || !slot_order_on()) return dflt;
    u32 key = ld32(LOGIC_FRAME), i = key % 4096;
    if (rb_fast <= 0) { key_at[i] = key; slot_at[i] = (u8)dflt; kept[i] = 1; return dflt; }
    if (rb_catchup && kept[i] && key_at[i] == key && slot_at[i] < 64 && (freemask >> slot_at[i] & 1)) return slot_at[i];
    return dflt;
}

/* ---- M4 profile: the game's task tree (SSBU_RB_TREE=1) --------------------------------------
 * FUN 0x7103725030 (13.0.4 0x7103724a80, ssbu-recomp's ring_simulation.c profile 2) walks the
 * game's task tree once per logic step: node->vt[0x28], its children (re-entering here), node->vt[0x30].
 * Timed per node class (its vtable), exclusive of its children, on the guest main thread, apart for
 * normal frames and re-run ones; the busiest classes are listed at the end of the ring test. */
typedef struct TreeE { u64 vt; double incl[2], excl[2]; long long n[2]; int dmin; } TreeE;
#define TREE_N 2048
static TreeE tree_e[TREE_N];
static int tree_on = -1, tree_depth;
static double tree_child[256];
static TreeE *tree_slot(u64 vt) {
    u32 h = (u32)((vt * 0x9e3779b97f4a7c15ull) >> 52) % TREE_N;
    for (int i = 0; i < TREE_N; i++) { TreeE *e = &tree_e[(h + (u32)i) % TREE_N]; if (e->vt == vt) return e; if (!e->vt) { e->vt = vt; e->dmin = 999; return e; } }
    return NULL;
}
static int tree_cmp(const void *a, const void *b) { double x = ((const TreeE *)a)->excl[1], y = ((const TreeE *)b)->excl[1]; return x < y ? 1 : x > y ? -1 : 0; }
static void tree_report(void) {
    if (tree_on != 1) return;
    TreeE *v = malloc(sizeof tree_e);
    int n = 0;
    for (int i = 0; i < TREE_N; i++) if (tree_e[i].vt) v[n++] = tree_e[i];
    qsort(v, n, sizeof *v, tree_cmp);
    double tot[2] = {0, 0};
    for (int i = 0; i < n; i++) { tot[0] += v[i].excl[0]; tot[1] += v[i].excl[1]; }
    fprintf(stderr, "[rb] task tree: %d node classes; exclusive time in all: normal frames %.1f ms, re-run frames %.1f ms (sums)\n", n, tot[0], tot[1]);
    for (int i = 0; i < n && i < 30; i++)
        fprintf(stderr, "[rb]   vt %#llx depth %d: re-run %6.1f ms excl (%5.1f%%) %6.1f incl, %lld calls | normal %6.1f ms excl, %lld calls\n",
                (unsigned long long)v[i].vt, v[i].dmin, v[i].excl[1], tot[1] ? 100 * v[i].excl[1] / tot[1] : 0, v[i].incl[1], v[i].n[1], v[i].excl[0], v[i].n[0]);
    free(v);
}
void rb_tree_node(Cpu *c, GuestFn *orig) {   /* (hle_rb_wraps.c, the wrap of FUN 0x7103725030) */
    if (!rb_on) { orig(c); return; }
    if (tree_on < 0) { const char *e = getenv("SSBU_RB_TREE"); tree_on = e && *e == '1'; }
    if (tree_on != 1 || !S.in_fight || c->thread != rb_main_kthread || tree_depth >= 255) { orig(c); return; }
    u64 node = c->x[0], vt = node ? ld64(node) : 0;
    int kd = rb_fast > 0, d = tree_depth;
    tree_child[d + 1] = 0; tree_depth++;
    double t0 = now_ms();
    orig(c);
    double dt = now_ms() - t0;
    tree_depth--;
    TreeE *e = tree_slot(vt ? vt : 1);
    if (e) { e->n[kd]++; e->incl[kd] += dt; e->excl[kd] += dt - tree_child[d + 1]; if (d < e->dmin) e->dmin = d; }
    tree_child[d] += dt;
}

/* ---- M5: who draws from the script random generators at a fight's start ----------------------
 * app::sv_math::rand(Hash40, int) and randf(Hash40, float): the Hash40 picks one of the 9 generators.
 * Two runs differed in when generator 1 was drawn (every other frame, on even frames in one run and
 * odd in another: dbg1). In loop mode, each draw of the first 12 fight frames is logged with its
 * caller, its Hash40 and which generator moved. */
static void rand_log(Cpu *c, const char *fn, u64 hash, u64 lr, const u32 *before) {
    u64 rb = rng_base();
    int moved = -1;
    for (int q = 0; q < 9 && rb; q++) if (ld32(rb + 20ull * q + 16) != before[q]) moved = q;
    fprintf(stderr, "[rb] draw: %s(%#llx) from %#llx, generator %d, logic frame %u, fight frame %lld%s\n", fn, (unsigned long long)hash,
            (unsigned long long)lr, moved, ld32(LOGIC_FRAME), S.frames, rb_fast > 0 ? " (re-run)" : "");
    (void)c;
}
void rb_rand_draw(Cpu *c, GuestFn *orig, int which) {   /* (hle_rb_wraps.c: 0 rand, 1 randf) */
    static int logged[2];
    if (!rb_on) { orig(c); return; }
    int log = net_mode >= 1 && S.in_fight && S.frames <= 300 && logged[which & 1] < 60;
    if (log) logged[which & 1]++;
    u64 hash = c->x[0] & 0xFFFFFFFFFFull, lr = c->x[30];
    u32 before[9] = {0};
    u64 rb = log ? rng_base() : 0;
    for (int q = 0; q < 9 && rb; q++) before[q] = ld32(rb + 20ull * q + 16);
    orig(c);
    if (log) rand_log(c, which & 1 ? "randf" : "rand", hash, lr, before);
}

/* M5: the player record builder (13.0.5 0x71017880c0, 13.0.4 0x7101788260: ssbu-recomp PR #116's
 * FN_PLAYER_RECORD; x0 the player's panel state, x1 its index). The match set-up draws from the global
 * generator right after the records are built; setting it only at the menus' safe points left a gap: two
 * PCs agreed on the seed and still started on different sides (twopc2, desync at the first check) - a
 * slower PC's menus run extra logic frames between safe points (dropped refreshes), and those can draw.
 * So in net mode it is set here too, as player 1's record is built, as the PR's handshake does.
 * Through its frame hook (FRAME_HOOK_RECORD: the fight test's debug match uses the function too). */
/* The stage choice (13.0.4 0x71053097c0: three entries of 0x20 bytes, the current one's index at
 * 0x7105309968; the hazards byte 0x7105309985: the PR's debug_mode.c), one page on in 13.0.5. */
#define SEL_BASE 0x710530a7c0ull
#define SEL_CUR  0x710530a968ull
#define SEL_HAZ  0x710530a985ull
/* (v0.9.7 research: desyncs where the same C-stick push made a different attack for one player on the two PCs, every
 * pad and the frame before alike. On its own PC a player's panel is a human's, set up as its controller joined; on the
 * others it is a CPU's panel turned human here. The whole panel state, as the select screen left it and as it goes to
 * the record builder, to set the two PCs' panels for one player side by side.) */
/* (0.6.4) The set-up of the two games side by side. In the game's Online mode, a Battle Arena and a room the game sets the stage,
 * its form, the hazards and the colours up itself, and rollback writes none of them: were they not alike, the games would go
 * apart at the first thing that differs and no resync would heal it (as two test games with other hazards did). So each game
 * there says its stage in its CHOICE too (the fields player 1's always had; an older version sends none and reads none of
 * them there), what differs is logged, and a desync's report says both. Nothing is written over.
 * SSBU_RB_TEST_HAZARDS=<0|1>, tests: a match that isn't the game's own Online one keeps this game's stage settings the same
 * way, with the hazards set so: two games given 0 and 1 go apart as those would. */
typedef struct SetUp { int said; u64 stage; u32 form; int hazards; } SetUp;
static SetUp su_own, su_peer;
static u8 su_entry[0x20];                  /* (su_own's whole stage entry, for this game's CHOICE) */
static char su_colours[80];
static int su_test_hazards(void) {
    static int v = -2;
    if (v == -2) { const char *e = getenv("SSBU_RB_TEST_HAZARDS"); v = e && (*e == '0' || *e == '1') ? *e - '0' : -1; }
    return v;
}
static void setup_text(char *s, size_t n, const SetUp *u) {
    if (!u->said) snprintf(s, n, "not said");
    else snprintf(s, n, "stage %016llx form %u hazards %d", (unsigned long long)u->stage, u->form, u->hazards);
}
static SetUp setup_here(u64 sel) { SetUp u = {1, ld64(sel), ld32(sel + 8), ld8(SEL_HAZ)}; return u; }
/* player idx's choice, come from its game, beside this game's own set-up (compare: neither is written over the other; both
 * are as player 1's record was built, whichever player's record a game is at when it sends or hears) */
static void setup_heard(int idx, const RbnChoice *pc, u64 st, int compare) {
    if (pc->has_stage) {
        memset(&su_peer, 0, sizeof su_peer);
        su_peer.said = 1; su_peer.hazards = pc->hazards;
        memcpy(&su_peer.stage, pc->stage, 8); memcpy(&su_peer.form, pc->stage + 8, 4);
    }
    if (!compare) return;
    const SetUp own = su_own;
    if (pc->has_stage && (own.stage != su_peer.stage || own.form != su_peer.form || own.hazards != su_peer.hazards)) {
        char a[80], b[80];
        setup_text(a, sizeof a, &own); setup_text(b, sizeof b, &su_peer);
        fprintf(stderr, "[rb] handshake: WARNING: THE TWO GAMES' SET-UPS DIFFER: %s here, %s in player %d's game (nothing is changed)\n", a, b, idx + 1);
    }
    if (ld8(st + 0x90) != (u8)pc->colour) {
        snprintf(su_colours, sizeof su_colours, "; player %d's colour %d here, %d there", idx + 1, ld8(st + 0x90), pc->colour);
        /* (seen in Online matches of two alike, fighter and colour: each game keeps its own player's colour and gives the other
         * another. No warning there, a desync's report says it) */
        if (!net_online) fprintf(stderr, "[rb] handshake: WARNING: player %d's colour differs between the games: %d here, %d in its own (nothing is changed)\n", idx + 1, ld8(st + 0x90), pc->colour);
    }
}
static void setup_report(void) {
    char a[80], b[80];
    setup_text(a, sizeof a, &su_own); setup_text(b, sizeof b, &su_peer);
    fprintf(stderr, "[rb]   the match's set-up: here %s (hazards now %d); the other game's %s%s\n", a, readable(SEL_HAZ, 1) ? ld8(SEL_HAZ) : -1, b, su_colours);
    fprintf(stderr, "[rb]   the host's rules: %s\n", net_local == 0 ? "this game's" : *rules_note ? rules_note : "taken");
}
static void panel_dump(const char *when, int idx, u64 st) {
    for (u32 o = 0; o < 0x460; o += 0x40) {
        char t[200]; size_t n = 0;
        for (u32 k = 0; k < 0x40; k += 4) n += snprintf(t + n, sizeof t - n, " %08x", ld32(st + o + k));
        fprintf(stderr, "[rb] panel %d %s +%03x:%s\n", idx + 1, when, o, t);
    }
}
/* ---- the game's Online mode (SSBU_RB_NET=online) ---------------------------------------------------------------
 * A Quickplay match is set up by both games at once from the match the game server made (tools/nex): the same players
 * in the same order on both (player 1 the gathering's owner), the same rules, stage and seed, melee mode 14 in the match
 * block, and the other game's player a network player (its panel's + 0x451 = 1, controller slot -1), whose pads the
 * game's own online netcode (Pia, delay-based) would bring. Here the match is played as rollback's: every player a
 * local one on both games (the controller slot of its number; the melee mode stays 14, so the scene stays the Online
 * one, with its results, GSP and next search), the other's pads through rollback's link to the address the game's
 * Pia already talks to (net_recent_peers). The game's own records come back as the fight ends (online_restore). The
 * Pia session and the NEX connection live through the rollbacks: a load gives the game's sockets again what they
 * took since its save (hle_net.c net_rb_load, hle_online.c online_rb_load). Both games must agree within ONLINE_WAIT_MS
 * (the handshake: the seed and the delay); a game whose opponent has rollback off (or an older build) never hears it,
 * and the match is left to the game's own netcode on both. Online matches of more than 2 players are left to it too. */
int net_recent_peers(u32 *out, int max, u32 within_ms);   /* (net.h) */
#define ONLINE_MELEE 14
#define LOCAL_MELEE 0      /* (a local melee: what a Local Wireless room's rollback fight is set up as, #181) */
#define PAD_FRAME_CTRL 0x71052C50F0ull   /* (13.0.5: the pad frame controller's pointer; +0x8 its mode: hle_online_delay.c PAD_CTRL) */
#define ARENA_MELEE 20     /* (a Battle Arena's match: set up by the ring's players' games as a Quickplay one is, its other
                            * players' games the Pia peers of the arena's gathering; its results go back to the arena) */
#define ONLINE_WAIT_MS 15000.0
#define ONLINE_WAIT_MAX_MS 45000.0   /* (the wait while the other game's rollback is heard: online_setup) */
#define ONLINE_HEARD_MS 3000.0
static int online_match;   /* (the match set up now is an Online one played with rollback) */
static u32 online_peer_ip;   /* (the other game's address, a 1-on-1 match's: the opponent-quit notice, quit_watch) */
static volatile double quit_room_end_ms;   /* (0.6.2: a Battle Arena rollback 1-on-1's normal fight end, no watch armed: quit_notice_room_end_drop) */
static volatile LONG quit_gen;   /* (its watch: a new one, or this game's results over, ends the one under way) */
static int online_lw;      /* (... and a Local Wireless room's, not a Quickplay one: online_restore) */
static double online_agreed_ms;   /* (when its handshake agreed: the match's length for the lobby's count) */
static int online_reported;       /* (reported to the lobby: the Online step's "over" that follows is not reported again) */
/* (what the game set up, put back as the fight ends: its own results and what follows them - the GSP, the next
 * search - run on the Online match, melee mode 14 and the other player a network player, as without rollback) */
#define ONLINE_HDR 0x580   /* (the match block's rule header: the records follow, 0x260 bytes each) */
#define ONLINE_REC 0x260
static u8 online_hdr[ONLINE_HDR];
/* (... and the header as rollback's set-up left it (its rules from the host, SSBU_RB_TEST_TIME), taken once that set-up is
 * done: online_restore keeps the sudden death's own bytes (+ 9 and + 0xa) where the game changed them in the match. A tie's
 * sudden death is set up with the header's + 0xa at 1 (0 at the first fight's GO!, 1 at the sudden death's, every tie run
 * 2026-11-17; main+0x14ffeb8 stores it). Put back to 0 for the results, it broke the stage f1 crashed on (Wuhu Island, the
 * only Wuhu tie of those runs): the stage object's per-frame update (vtable main+0x51607f0, slot 24, main+0x300da20)
 * takes main+0x300df70 when + 0xa is 0 (or + 9 is set), which reads the list at its + 0xd88 + 0x30 without checking it,
 * and its slot 21 (main+0x300cae8) fills that list only on the same condition: set up with + 0xa 1, updated with + 0xa 0,
 * both games read address 0x48 there at the results' first frame) */
static u8 online_hdr_rb[ONLINE_HDR];
static int online_hdr_rb_have;
static u8 online_panel[RBN_PLAYERS][0x460];
static u8 online_rec[RBM_PLACES][ONLINE_REC];
static int online_rec_have[RBM_PLACES];
/* (a Battle Arena) The match's places are the arena's members, not its fighters: with the first member looking on, the fighters are at
 * places 2 and 3, and any two can be. Rollback's player p is panel, record, controller slot and fighter p all through, so while it plays,
 * record k is built from place ring_at[k]: the fighters first, by their sides of the ring, then the empty places. The game's own record of
 * every place goes back once the results are over (ring_places_back). ring_on 0: the fighters are the first places already, nothing is moved. */
static int ring_on, ring_at[RBM_PLACES];
static u64 fm_impl(void) {
    static u64 inst = 1;
    if (inst == 1) inst = rt_symbol("_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E");
    u64 mgr = inst ? ld64(inst) : 0;
    return mgr ? ld64(mgr) : 0;
}
/* (hle_online_delay.c) an Online match set up as rollback's now, every player local on both games (a Local Wireless
 * room's too): its number of players, else 0 */
/* (a watched match being left, watch_cut: over once the fight is really under way. Ended at its first frame, the session ended and the
 * fight went on for good) */
#define WATCH_CUT_FROM 300u
int rb_online_watch_cut(void) { return net_watching && watch_cut; }   /* (hle_online_delay.c) */
int rb_online_match_now(void) {
    if (watch_cut && ld32(LOGIC_FRAME) >= net_key0 + WATCH_CUT_FROM) return 0;
    return net_mode == 2 && net_online && online_match ? net_n : 0;
}
/* (hle_env.c, FIXCLOCK) Online, and no match set up, under way or watched: an arena's lobby. net_match_on stays 1 there after
 * the first match (the match block's mode, and the others still talking), so the fixed clock did too. */
int rb_net_between_matches(void) {
    return net_mode == 2 && net_online && !online_match && !net_armed && !net_watching && !S.in_fight;
}
/* (ipc_vi.c, low_latency's hold) a fight of net mode under way - Online, a relay's or a direct link's - with no run-ahead:
 * the frames before its first safe point and after its end are left out (rb_on is fixed at boot, the hold follows this) */
int rb_net_fight_now(void) { return net_mode == 2 && net_armed && S.in_fight && !ra_engaged; }
/* (gpu_vk.c, a lost device's report) The fight under way: its frame, and its rollbacks so far (-1: not a fight with rollback
 * netcode, whose count would be the last such fight's). 0: no fight, or none counted (rollback and run-ahead off). */
int rb_fight_counts(long long *frame, long long *rollbacks) {
    *frame = S.frames;
    *rollbacks = rb_net_fight_now() || net_mode == 1 ? net_rollbacks : -1;   /* (1: loop mode, a test's) */
    return S.in_fight;
}
/* In the match block's record of each player, + 0xc: the number the game shows it by on this screen, from 0. Set at the match's
 * set-up, after the records are built (13.0.5: main+0x1789390 a mode's players in turn, main+0x17897f4 an arena's by the ring's sides).
 * Two games in one Quickplay fight, held still: 0 1 on player 1's, 1 0 on player 2's. The same all through a fight, so a load changes nothing. */
#define REC_ORDER (MELEE_INFO + ONLINE_HDR + 0xcull)
/* (gpu_overlay.c, the render thread, twice a second) the ping overlay's numbers: players 0 outside an online rollback fight */
int rb_net_ping_view(NetPingView *v) {
    memset(v, 0, sizeof *v);
    int local = net_local, n = net_n;
    if (!(net_mode == 2 && net_armed && S.in_fight) || local < 0 || n < 2) return 0;
    if (n > NET_PING_PLAYERS) n = NET_PING_PLAYERS;
    if (local >= n) return 0;
    double t = now_ms();
    v->players = n; v->local = local; v->delay = net_delay; v->delay_how = net_delay_how;
    int server = net_rb_straight_now() ? -1 : net_server_ping();   /* (the server's only while the match goes through it) */
    int longest = -1;
    for (int p = 0; p < NET_PING_PLAYERS; p++) {
        v->ms[p] = p >= n || p == local ? -2 : net_ping_shown(&ping_hist[p], t);
        v->part[p] = v->ms[p] == -2 ? -2 : net_ping_theirs(v->ms[p], server);
        if (v->ms[p] > longest) longest = v->ms[p];
    }
    v->part[local] = net_ping_own(longest, server);   /* (straight to several players: half the longest way) */
    unsigned order[2] = {ld32(REC_ORDER), ld32(REC_ORDER + ONLINE_REC)};   /* (main's data, always mapped; only read) */
    net_ping_places(order, v->place);
    return n;
}
/* (the ping overlay) an online rollback match, from its set-up - the loading and the entrance included - to its last fight's end */
int rb_net_match_on(void) { return net_mode == 2 && net_armed && (S.in_fight || sd_holding || net_armed_at == (long long)S.fights); }
static void online_fight_start(void) {
    if (!online_match) return;
    u64 impl = fm_impl();
    fprintf(stderr, "[rb] online: GO!: melee mode %u in the match block (+9 %u, +0xa %u, stage id %#x), the fighter manager's +0xc0 %08x\n", ld8(MELEE_INFO),
            ld8(MELEE_INFO + 9), ld8(MELEE_INFO + 0xa), ld32(MELEE_INFO + 0x420), impl ? ld32(impl + 0xc0) : 0);
    {   /* (#181: where the fight's pads come from. The pad frame controller (+0x8) in its local mode (0) reads each player's
         * pad from its controller, as rollback feeds it; in its online mode (1) from the game's own lockstep queues,
         * which two games hold differently: a desync with the same pads. hle_online_delay.c puts it in the local mode
         * between the Online step's runs from the step's match state on (online_pads_local); a local melee's is local
         * already. Said once here, read only, so a desync report shows which one the fight started with) */
        int online_pads_local_now(void);
        u64 fc = ld64(PAD_FRAME_CTRL);   /* (main's data: always mapped) */
        if (!fc || !readable(fc + 8, 4)) fprintf(stderr, "[rb] online: GO!: the pad frame controller not readable (%#llx)\n", (unsigned long long)fc);
        else if (ld32(fc + 8) == 0)
            fprintf(stderr, "[rb] online: GO!: the pad frame controller in its local mode (rollback's pads%s)\n",
                    online_pads_local_now() ? "; the game's lockstep switched off for rollback's match" : "");
        else fprintf(stderr, "[rb] online: GO!: the pad frame controller in mode %u (%s): if it stays so, the fight reads the game's own "
                             "lockstep pads, not rollback's (#181)\n", ld32(fc + 8),
                     online_pads_local_now() ? "switched off between the Online step's runs" : "not switched off yet");
    }
    {   /* (this player's picture, in the desync report too: a desync traced to ultrawide or ruled out, docs/adr/0002) */
        float display_aspect(void); int display_view(void), display_uw_online(void);
        fprintf(stderr, "[rb] online: GO!: this player's picture shape %.4g, view %d%s\n", display_aspect(), display_view(),
                display_uw_online() ? " (experimental: ultrawide online)" : "");
    }
}
/* ---- OpenSmash mastery points: what this game saw of the match (net_results.h MatchMastery) ---------------------------
 * Read only, nothing of the fight is written. A match is armed by its set-up (player 1's record built from the match
 * set-up's call); its first fight reads the players' fighters (the match block's records, + 0 the ui_chara id: the fight
 * test's record line), the stocks they start with (the match block's + 0x4c, 0 in a time match) and the time limit (+ 0x48,
 * frames); each fight frame then reads each player's stocks (FighterInformation record + 0xd8, as bn_last_stock above and
 * SSBU Arena's online_elo.c: the fighter manager's entry + 0xf8, its + 0xd8), and the logic frame a player's last stock
 * went. At the fight's end: how it ended - a player gone (this game's fight went on past their end: net_gone_show) "left",
 * one player with stocks left "normal", the time limit reached "time", else "left" with nobody named - and the places:
 * the players with stocks left by their stocks, then the others by when they went (the later the better); a tie at the
 * top, a time match's fight, or a fight not decided: no places (0). A fight after the first with no set-up between is
 * the match's sudden death: it gives the places alone. Both games read the same fight (rollback's), so they say the same.
 * The match's report takes it (online_report_match; hle_online_delay.c's for a match of the game's own netcode). */
#define MS_PLAYERS 8
#define MS_REC(i) (MELEE_INFO + ONLINE_HDR + (u64)(i) * ONLINE_REC)
static struct {
    int armed;                    /* a match set up: its next fight is its first */
    int in_match, fight_sd;       /* a match's fight began; this fight is a sudden death of it */
    int ready;                    /* a result to report */
    int n, stock_start;
    u32 limit;                    /* the time limit, frames (0 none) */
    u64 chara[MS_PLAYERS];
    int local_next[MS_PLAYERS], local[MS_PLAYERS];   /* (the panel as the game built it: this game's own human player) */
    int st[MS_PLAYERS];           /* this fight's stocks, last read; -1 not read */
    u32 out_lf[MS_PLAYERS];       /* the logic frame the last stock went, 0 still in */
    int end, left, stocks_end[MS_PLAYERS], place[MS_PLAYERS];
} MS;
static int ms_gn_ending;   /* (ms_fight_end of a fight of the game's own netcode: ms_gn_end, below) */
static void ms_record(int idx, u64 st, u64 caller) {   /* (record_before: the panel as the game left it) */
    if (idx == 0 && caller == MATCH_SETUP_CALLER) MS.armed = 1;
    else if (idx == 0) MS.armed = MS.in_match = 0;   /* (another screen's records - the controls screen's test fight: no match's) */
    if (idx >= 0 && idx < MS_PLAYERS)
        MS.local_next[idx] = readable(st, 0x460) && ld32(st + 0x78) == 0 && !ld8(st + 0x451);
}
static u64 ms_info(int i) {   /* (FighterInformation's record of player i, 0 none) */
    u64 impl = fm_impl(), entry = impl ? ld64(impl + 0x20 + 8ull * (u64)i) : 0;
    return entry ? ld64(entry + 0xf0 + 8) : 0;
}
static void ms_sample(void) {
    if (!MS.in_match) return;
    u32 lf = ld32(LOGIC_FRAME);
    for (int i = 0; i < MS.n; i++) {
        u64 rec = ms_info(i);
        u32 v = rec ? ld32(rec + 0xd8) : 100;
        if (v >= 100) continue;
        MS.st[i] = (int)v;
        if (v) MS.out_lf[i] = 0;
        else if (!MS.out_lf[i]) MS.out_lf[i] = lf ? lf : 1;
    }
}
static void ms_fight_start(void) {
    if (MS.armed) {
        int next[MS_PLAYERS];
        memcpy(next, MS.local_next, sizeof next);
        memset(&MS, 0, sizeof MS);   /* (a result not reported - the last match's - goes) */
        memcpy(MS.local_next, next, sizeof next);
        memcpy(MS.local, next, sizeof next);
        MS.in_match = 1;
        int n = 0;
        for (int i = 0; i < MS_PLAYERS; i++) {
            MS.chara[i] = ld64(MS_REC(i));
            if ((i8)ld8(MS_REC(i) + 8) >= 0) n = i + 1;   /* (+ 8 the fighter kind: -1 no player there) */
        }
        MS.n = online_match ? net_n : n;
        if (MS.n > MS_PLAYERS) MS.n = MS_PLAYERS;
        MS.stock_start = ld8(MELEE_INFO + 0x4c);
        MS.limit = ld32(MELEE_INFO + 0x48);
        MS.end = MASTERY_END_LEFT; MS.left = -1;
        char fs[160]; size_t k = 0; fs[0] = 0;
        for (int i = 0; i < MS.n && k < sizeof fs - 30; i++) {
            char key[24];
            k += (size_t)snprintf(fs + k, sizeof fs - k, "%s%s", i ? ", " : "", results_fighter_key(MS.chara[i], key, sizeof key) ? key : "?");
        }
        fprintf(stderr, "[rb] mastery: a match's first fight: %d players (%s), %d stocks each, time limit %u frames\n", MS.n, fs, MS.stock_start, MS.limit);
        if (online_match) mastery_tag_match_start();   /* (the results' tag: the player's points before this match, hle_mastery_tag.c) */
    } else if (MS.in_match) MS.fight_sd = 1;
    for (int i = 0; i < MS_PLAYERS; i++) { MS.st[i] = -1; MS.out_lf[i] = 0; }
}
/* the places of this fight's end, 1 the best: stocks left first, then the later a player went the better; 0 for all when
 * a stock was not read or the top is shared (no winner) */
static void ms_places(int *place) {
    int n = MS.n, top = 0;
    memset(place, 0, sizeof(int) * MS_PLAYERS);
    for (int i = 0; i < n; i++) if (MS.st[i] < 0) return;
    for (int i = 0; i < n; i++) {
        int better = 0;
        for (int j = 0; j < n; j++) {
            if (j == i) continue;
            int bj = MS.st[j] > 0 ? (MS.st[i] > 0 ? MS.st[j] > MS.st[i] : 1) : (MS.st[i] > 0 ? 0 : MS.out_lf[j] > MS.out_lf[i]);
            better += bj;
        }
        place[i] = better + 1;
        top += place[i] == 1;
    }
    if (top != 1) memset(place, 0, sizeof(int) * MS_PLAYERS);
}
static void ms_fight_end(void) {
    if (!MS.in_match || MS.n <= 0) return;
    ms_sample();   /* (the very end) */
    u32 lf = ld32(LOGIC_FRAME);
    int alive = 0, read = 1, place[MS_PLAYERS];
    for (int i = 0; i < MS.n; i++) { if (MS.st[i] < 0) read = 0; else if (MS.st[i] > 0) alive++; }
    ms_places(place);
    if (!MS.fight_sd) {
        int gone = -1;
        if (net_mode == 2 && !ms_gn_ending) for (int p = 0; p < MS.n && p < RBN_PLAYERS; p++) if (net_gone_after[p] && net_gone_shown[p]) { gone = p; break; }
        int timeout = MS.limit > 0 && lf + 2 >= MS.limit;
        /* (the time limit as the end: the logic frame at the fight's end was 4 to 99 frames short of the limit in the players'
         * logs - 8925..8996 of 9000, 10701..10796 of 10800 - so time-outs, and the sudden deaths after them, were said
         * "left" with nobody named, a report the lobby refused (30/11: 9% of Quickplay reports, the whole match lost for
         * mastery). With nobody gone and the fight's end near the limit (a 16th of it, 10 s at least: the shortfall grows
         * with the match), a time match's fight (no stocks) or a stock fight ending with 2+ players' stocks read and left
         * ends by the clock: a player who quits early is still "left" with nobody named, as before.
         * SSBU_MASTERY_TIME_END=0: as 0.5.4) */
        static int time_end = -1;
        if (time_end < 0) { const char *e = getenv("SSBU_MASTERY_TIME_END"); time_end = !(e && *e == '0'); }
        if (time_end && !timeout && gone < 0 && MS.limit > 0) {
            u32 slack = MS.limit / 16 > 600 ? MS.limit / 16 : 600;
            if (lf + slack >= MS.limit && (MS.stock_start == 0 || (read && alive >= 2))) timeout = 1;
        }
        MS.left = -1;
        if (gone >= 0) { MS.end = MASTERY_END_LEFT; MS.left = gone; }
        else if (MS.stock_start > 0 && read && alive <= 1) MS.end = MASTERY_END_NORMAL;
        else if (timeout) MS.end = MASTERY_END_TIME;
        else MS.end = MASTERY_END_LEFT;
        for (int i = 0; i < MS.n; i++) MS.stocks_end[i] = MS.stock_start > 0 && MS.st[i] > 0 ? MS.st[i] : 0;
        /* (places: a stock match's fight decided - one left, or the time limit with the stocks apart; a time match's fight
         * says none here: its score is not read) */
        int decided = MS.stock_start > 0 && read && (alive <= 1 || MS.end == MASTERY_END_TIME);
        for (int i = 0; i < MS_PLAYERS; i++) MS.place[i] = decided ? place[i] : 0;
    } else if (read && alive <= 1) memcpy(MS.place, place, sizeof MS.place);   /* (a sudden death decided: its places) */
    MS.ready = 1;
    static const char *const END[3] = {"normal", "time", "left"};
    char t[200]; size_t k = 0; t[0] = 0;
    for (int i = 0; i < MS.n && k < sizeof t - 40; i++)
        k += (size_t)snprintf(t + k, sizeof t - k, "%sP%d %d stocks (last at %u) place %d", i ? ", " : "", i + 1, MS.st[i], MS.out_lf[i], MS.place[i]);
    fprintf(stderr, "[rb] mastery: %s over at logic frame %u: %s; the match: end %s, left P%d (0 none)\n", MS.fight_sd ? "the sudden death" : "the fight",
            lf, t, END[MS.end], MS.left + 1);
}
/* a rollback fight is over: what it was like, for a pre-release's launcher. match: the agreed seed, mixed, so that both sides'
 * reports of one fight can be put side by side (the other side's version is in its own report: no message carries it). */
static void in_fields(PerfFightNet *n) {   /* (the split log's, for the testers' report) */
    long long used = -1, unmarked = -1; rb_upper_get(&used, &unmarked, NULL, 0);
    n->own_same = in_own.same; n->own_diff = in_own.diff; n->own_diff_resync = in_own.rs_diff; n->own_frame = in_own.diff ? (long long)in_own.frame - (long long)net_key0 : 0; n->own_what = in_own.what;
    n->upper = used < 0 ? -1 : used - in_upper0[0]; n->upper_unmarked = unmarked < 0 ? -1 : unmarked - in_upper0[1];
}
static void perf_net_over(void) {
    static const char *const END[3] = {"normal", "time", "left"};
    PerfFightNet n = {net_delay, net_waits, rb_vsync_skipped, net_desyncs, net_resyncs, net_first_desync - (long long)net_key0,
                      hs_agreed && hs_seed ? net_mix(hs_seed, 0x6265746164617461ull) : 0, MS.ready && MS.end >= 0 && MS.end < 3 ? END[MS.end] : NULL};
    char m[768];
    n.mem_mb = rb_ring_memory(m, sizeof m);
    n.impossible = net_impossible; n.unguarded = (long long)io_row;
    in_fields(&n);
    perf_fight_net(&n);
}
/* (0.6.6) A desync's own short record: the lines "[desync]", at the first difference of a fight, for the first few fights of a
 * session that have one. A report's log is cut to its start and its end, and a desync's lines were in the part left out: the
 * launcher looks for these in the whole log and puts them before everything else (OpenSmash.Core/CrashReport.cs DesyncPart).
 * So they hold by themselves what a desync's cause is looked for in: when, the two games' versions and systems, whether their
 * mods agree, the last rollbacks, whether this game's own frames came out alike when run again. No name and no address. */
#define DESYNC_RECORDS 4
static ModPlay online_mods[2];                 /* (the match's: this game's, the other's) */
static int online_mods_word, online_mods_have;   /* (mod_play_word; bit 0 this game's read, bit 1 the other's said) */
static const char *const MODS_WORD[MOD_PLAY_WORDS] = {"not known", "the same", "the same where they change the game, not where they may", "DIFFERENT"};
static void desync_first(int p, u32 f, u32 ours, u32 theirs, u32 key) {
    static int records;
    void perf_rb_desync_mods(int word);   /* (debug_perf_session.c) */
    int word = net_online ? online_mods_word : MOD_PLAY_UNKNOWN, have = net_online ? online_mods_have : 0;
    perf_rb_desync_mods(word);
    if (records >= DESYNC_RECORDS) return;
    records++;
    char a[200], b[200], t[600];
    size_t at = 0;
    long long good = net_last_good >= net_key0 ? (long long)net_last_good - (long long)net_key0 : -1;
    fprintf(stderr, "[desync] fight %lld: the first difference at fight frame %lld (logic frame %u, found at %u) with player %d: ours %08x, theirs %08x; %lld frames compared, the last alike %lld%s\n",
            (long long)S.fights, (long long)f - (long long)net_key0, f, key, p + 1, ours, theirs, net_checks, good, good < 0 ? " (none: the games did not start the same match)" : "");
    fprintf(stderr, "[desync] match %016llx%s: %d players, this game player %d; input delay %d; %s, round trip %d ms; %lld rollbacks, %lld frames run again, %lld wrong guesses with no state to go back to; stage %#x\n",
            hs_agreed && hs_seed ? net_mix(hs_seed, 0x6265746164617461ull) : 0ull, hs_agreed ? "" : " (NO agreed seed)", net_n, net_local + 1, net_delay,
            net_rb_straight_now() ? "straight" : "through the server", net_ping_shown(&ping_hist[p], now_ms()), net_rollbacks, net_rerun, net_impossible, ld32(MELEE_INFO + 0x420));
    runs_text(a, sizeof a, rb_runs()); runs_text(b, sizeof b, peer_runs[p]);
    const char *build = rt_build_commit();
    fprintf(stderr, "[desync] this game: build %.8s, %s\n", build ? build : "not known", a);
    if (have & 2 && online_mods[1].build) fprintf(stderr, "[desync] the other's: build %08x, %s\n", online_mods[1].build, b);
    else fprintf(stderr, "[desync] the other's: build not said (0.6.5 or older, or a private room's), %s\n", b);
    at = (size_t)snprintf(t, sizeof t, "mods: %s", MODS_WORD[word]);
    for (int k = 0; k < 2 && at < sizeof t - 120; k++) {
        const ModPlay *m = &online_mods[k];
        if (have >> k & 1) at += (size_t)snprintf(t + at, sizeof t - at, "; %s: %u files that change the game (%016llx), %u that may (%016llx)", k ? "the other's" : "this game's",
                                                  m->ngame, (unsigned long long)m->game, m->nmaybe, (unsigned long long)m->maybe);
        else at += (size_t)snprintf(t + at, sizeof t - at, "; %s: not known", k ? "the other's" : "this game's");
    }
    fprintf(stderr, "[desync] %s\n", t);
    at = 0; t[0] = 0;
    for (long long k = rb_hist_n > 12 ? rb_hist_n - 12 : 0; k < rb_hist_n && at < sizeof t - 40; k++) {
        int i = (int)(k % RB_HIST);
        at += (size_t)snprintf(t + at, sizeof t - at, " %u->%u%s", rb_hist[i].at, rb_hist[i].to, rb_hist[i].older ? "(older)" : "");
    }
    fprintf(stderr, "[desync] the last rollbacks, by logic frame:%s\n", at ? t : " none");
    if (in_own.diff) fprintf(stderr, "[desync] frames run again with the same pads here: %lld alike, %lld NOT (%lld of them after a resync), the first at fight frame %lld: %s\n", in_own.same, in_own.diff, in_own.rs_diff,
                             (long long)in_own.frame - (long long)net_key0, in_own.what >= 0 && in_own.what < (int)(sizeof IN_WHAT / sizeof *IN_WHAT) ? IN_WHAT[in_own.what] : "?");
    else fprintf(stderr, "[desync] frames run again with the same pads here: %lld, all alike\n", in_own.same);
}
/* ... and while it runs, once a second: a copy in this program's memory, for a fight that a crash cuts off */
static void perf_net_live(void) {
    PerfFightNet n = {net_delay, net_waits, rb_vsync_skipped, net_desyncs, net_resyncs, net_first_desync - (long long)net_key0,
                      hs_agreed && hs_seed ? net_mix(hs_seed, 0x6265746164617461ull) : 0, NULL};
    n.impossible = net_impossible; n.unguarded = (long long)io_row;
    in_fields(&n);
    perf_fight_live(&n);
}
/* (#686) An Online match rollback left to the game's own netcode (3 or more players, or the other game's rollback off):
 * its fight read here too, as rollback's (ms_sample from the safe point; nothing written), from the fighters' flag on while
 * the Online step plays the match (hle_online_delay.c online_gn_match_now) to its end; hle_online_delay.c's end of that
 * match (the scene's, code 1) takes the result for its report. Rollback's net_gone_* say nothing of that match: not read.
 * SSBU_NET_GAME_OVER=0: not read (as 0.5.8). */
static int ms_gn;   /* (such a fight under way) */
/* (online_setup) the match this game has left to the game's own netcode: said to the addresses its other player may have
 * until its fight begins, as long as it could wait for this one at most */
static struct { double until; int n, off; u32 ip[8]; RblMatch say; } online_left;   /* (off: the fight flag seen clear since) */
static void quit_watch_arm_gn(void);   /* (the opponent-quit notice for such a fight, below) */
static void ms_gn_end(void) {
    if (!ms_gn) return;
    ms_gn = 0;
    ms_gn_ending = 1;
    ms_fight_end();
    ms_gn_ending = 0;
    if (MS.ready && MS.n == 2 && (MS.end == MASTERY_END_NORMAL || MS.end == MASTERY_END_TIME)) quit_watch_arm_gn();   /* (a 1-on-1 fight decided) */
}
static void ms_gn_frame(void) {
    int online_gn_match_now(void);
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_NET_GAME_OVER"); on = !(e && *e == '0'); }
    if (!on || net_mode != 2 || !net_online) return;
    int f = !net_armed && online_gn_match_now() && fight_flag();
    if (f && !ms_gn) {
        ms_gn = 1;
        fprintf(stderr, "[rb] mastery: a fight of the game's own netcode (an Online match left to it): read for its mastery\n");
        ms_fight_start();
    } else if (f) ms_sample();
    else if (ms_gn) ms_gn_end();
}
/* (hle_online_delay.c, at the scene's end of such a match) the fight's end now if the flag is still on; -1 nothing read
 * (no such fight, or no set-up seen), 1 decided or the time limit, 0 read and not decided (a team match, a fight cut off) */
int rb_gn_fight_over(void) {
    ms_gn_end();
    if (!MS.ready) return -1;
    return MS.end == MASTERY_END_NORMAL || MS.end == MASTERY_END_TIME;
}
/* The match's result for its report (net_results.h): me, this game's slot (-1: the one human panel the game built as
 * this game's own). 1 filled (and taken: one report a match), 0 nothing to say. */
int rb_mastery_take(MatchMastery *out, int me) {
    memset(out, 0, sizeof *out);
    if (!MS.ready || MS.n < 1) return 0;
    MS.ready = 0;
    if (me < 0) for (int i = 0, k = 0; i < MS.n; i++) if (MS.local[i]) { me = k++ ? -2 : i; }
    if (me < 0 || me >= MS.n) { fprintf(stderr, "[rb] mastery: this game's own player is not known: no mastery in the report\n"); return 0; }
    out->have = 1; out->me = me; out->end = MS.end; out->left = MS.left; out->stock_start = MS.stock_start; out->n = MS.n;
    for (int i = 0; i < MS.n && i < MASTERY_PLAYERS; i++) {
        results_fighter_key(MS.chara[i], out->p[i].fighter, sizeof out->p[i].fighter);
        out->p[i].stocks = MS.stocks_end[i];
        out->p[i].place = MS.place[i];
    }
    return 1;
}
/* (the fight over, no sudden death to follow) the match to the public lobby's count of matches played (net_results.c,
 * tools/nex/matches.py): its id from the handshake's match seed, the same on every game of this match alone, so the
 * lobby counts it once whichever game's report comes first. Quickplay, Battle Arenas and Local Wireless rooms alike. */
static void online_report_match(void) {
    if (!hs_seed || net_watching) return;   /* (the players report it) */
    MatchPlayed m = {0};
    m.id = results_match_id_seed(hs_seed);
    m.exact = 1;
    m.mode = online_hdr[0];
    m.players = net_n;
    m.seconds = online_agreed_ms > 0 ? (int)((now_ms() - online_agreed_ms) / 1000.0) : 0;
    m.rollback = 1;
    m.path = net_path_since(); online_reported_path = 0;
    rb_mastery_take(&m.mastery, net_local);   /* (OpenSmash mastery points: what this game saw of it) */
    mastery_tag_match_over(&m);               /* (the results' tag: this match's points, hle_mastery_tag.c) */
    results_match_played(&m);
    online_reported = 1;
    fprintf(stderr, "[rb] online: the match goes to the lobby's count of matches played (id %016llx)\n", (unsigned long long)m.id);
}
/* (hle_online_delay.c, at the Online step's "over") 1: this match was reported here already; asked once */
int rb_online_match_reported(void) {
    int r = online_reported;
    online_reported = 0;
    return r;
}
static void quit_watch_arm(void);   /* (the opponent-quit notice, below) */
/* (hle_online_delay.c arena_scene_end) 1: rollback's match that just ended was a Battle Arena's of two and its fight
 * decided it - the last stock or the time limit, both games there to the end. 0: any other match, and one that a player
 * left, was lost from, or that this game was cut off from: those keep the end they have. */
static int online_arena_decided;
int rb_online_arena_decided(void) { return online_arena_decided; }
static int arena_decided_now(void) {
    if (net_watching) return !online_lw && online_hdr[0] == ARENA_MELEE;   /* (nothing it does decides the match: always back to the arena) */
    int p = 1 - net_local;
    if (online_lw || online_hdr[0] != ARENA_MELEE || net_n != 2 || net_local < 0 || net_local > 1) return 0;
    if (net_self_cut || (net_gone_after[p] && net_gone_shown[p])) return 0;   /* (as quit_watch_arm) */
    return MS.ready && MS.end != MASTERY_END_LEFT;
}
/* (ring_on) The results read their rows, filled in the fight by record, through each record's own number at + 0x14: with the arena's
 * records back at places 2 and 3 the winner was shown as the loser and the loser's card stayed empty. So the fighters are records 0
 * and 1 until the results are over, as in the fight; then every record goes to its arena place (ring_places_back). */
#define RBM_REC_ROW 0x14
#define RBM_REC_PLACE 0xa7
static int ring_back;
static void ring_results(u64 rec, int row, int fighter) {
    st32(rec + RBM_REC_FIGHTER, (u32)fighter);
    st32(rec + 0x10, (u32)row + 1);
    st32(rec + RBM_REC_ROW, (u32)row);
    st8(rec + RBM_REC_PLACE, (u8)row);
}
static void ring_places_back(void) {
    if (!ring_back) return;
    ring_back = 0;
    for (int k = 0; k < RBM_PLACES; k++) {
        int p = ring_at[k];
        if (!online_rec_have[p]) continue;
        u64 rec = MELEE_INFO + ONLINE_HDR + (u64)p * ONLINE_REC;
        memcpy(G2W(rec, ONLINE_REC), online_rec[p], ONLINE_REC);
        st32(rec + RBM_REC_FIGHTER, k < 2 ? (u32)k : ~0u);
        if (k < 2) st32(rec + 0x10, (u32)k + 1);
    }
    fprintf(stderr, "[rb] online: the fighters go back to the arena's places %d and %d\n", ring_at[0] + 1, ring_at[1] + 1);
}
static void online_restore(void) {
    if (!online_match) return;
    quit_watch_arm();
    online_arena_decided = arena_decided_now();   /* (before the match's report, which takes MS) */
    rbw_host_close();
    online_report_match();
    /* A Local Wireless room's match (#180): its results go on rollback's own set-up, every player local as in the fight.
     * With the room's set-up back (the other player a network player again) the results no longer matched the fight's
     * fighters, built from rollback's: the room's results sync left the other game's player out (the host's first
     * message 144 bytes where the room's own fight gives 192), the loser's card stayed blank and both games stood at
     * "Gold Earned" for good, every match. On rollback's set-up the results run as a local melee's, the A and B passed
     * between the games (net_results_frame) ready the other player's card, and the room's character select builds its
     * panels anew, the other player a network player again. Quickplay keeps the game's set-up: its results, GSP and next
     * search need the Online one. SSBU_RB_LW_RESTORE=1: a room's match too, as before (and the room's melee mode with it,
     * which the fight no longer has: #181). */
    if (online_lw) {
        const char *e = getenv("SSBU_RB_LW_RESTORE");
        if (!(e && *e == '1')) {
            fprintf(stderr, "[rb] online: the fight is over: a Local Wireless room's: its results on rollback's set-up (every player local)\n");
            { void net_rb_counts_report(void); net_rb_counts_report(); }
            online_match = 0;
            return;
        }
    }
    {   /* (the header put back, but for + 9 and + 0xa where the game changed them in the match - a sudden death's: the results
         * run as without rollback. Only those: the rest - the stage the game picked for a "random" one, the time limit of
         * SSBU_RB_TEST_TIME - goes back to the set-up's, the next search's as before. SSBU_RB_RESTORE_ALL=1: all of it, as before) */
        const char *e = getenv("SSBU_RB_RESTORE_ALL");
        int all = (e && *e == '1') || !online_hdr_rb_have;
        int undone = 0, kept = 0;
        char said[200]; size_t n = 0;
        said[0] = 0;
        for (u32 k = 0; k < ONLINE_HDR; k++) {
            u8 now = ld8(MELEE_INFO + k);
            if (now == online_hdr[k]) continue;
            if (all || (k != 9 && k != 0xa) || now == online_hdr_rb[k]) { st8(MELEE_INFO + k, online_hdr[k]); undone++; continue; }
            if (kept++ < 8 && n < sizeof said - 40)
                n += (size_t)snprintf(said + n, sizeof said - n, " +%#x %u (before the match %u)", k, now, online_hdr[k]);
        }
        fprintf(stderr, "[rb] online: the match block's header back: %d byte%s put back, %d of the sudden death's kept%s%s\n",
                undone, undone == 1 ? "" : "s", kept, kept ? ":" : "", said);
        online_hdr_rb_have = 0;
    }
    {   /* (and the fighter manager's copy of the melee mode, which it took at the match's start: + 0xc0; only
         * another with SSBU_RB_ONLINE_MODE, or after a Local Wireless room's fight, a local melee: #181) */
        u64 impl = fm_impl();
        if (impl && readable(impl + 0xc0, 4) && ld8(impl + 0xc0) != online_hdr[0]) {
            fprintf(stderr, "[rb] online: the fighter manager's melee mode %u -> %u\n", ld32(impl + 0xc0), online_hdr[0]);
            st8(impl + 0xc0, online_hdr[0]);
        }
    }
    int n = 0, keep;   /* (rbm_record_back: the fighters' numbers stay. SSBU_RB_KEEP_FIGHTER=0: the whole record back, as up to 0.6.4-rc.5) */
    { const char *e = getenv("SSBU_RB_KEEP_FIGHTER"); keep = !(e && *e == '0'); }
    for (int p = 0; p < RBM_PLACES; p++) {
        int from = ring_on ? ring_at[p] : p;   /* (ring_on: the fighters stay the first records for the results: ring_results) */
        if (!online_rec_have[from]) continue;
        u64 rec = MELEE_INFO + ONLINE_HDR + (u64)p * ONLINE_REC;
        rbm_record_back(G2W(rec, ONLINE_REC), online_rec[from], ONLINE_REC, keep); n++;
        if (ring_on) ring_results(rec, p, p < 2 ? p : -1);
        fprintf(stderr, "[rb] online: player %d's record back, its fighter's number %d%s\n", from + 1, (int)ld32(rec + RBM_REC_FIGHTER), keep ? " (the fight's)" : "");
    }
    ring_back = ring_on;
    fprintf(stderr, "[rb] online: the fight is over: the game's own match set-up back (melee mode %u, %d players' records) for its results\n",
            ld8(MELEE_INFO), n);
    { void net_rb_counts_report(void); net_rb_counts_report(); }
    online_match = 0; ring_on = 0;
}
static void online_forget(const char *why) {
    if (!net_online) return;
    ring_places_back();
    if (net_local >= 0 || online_match) fprintf(stderr, "[rb] online: %s: this game's number and players forgotten\n", why);
    rbl_relay_online_end();
    if (net_watching) rbw_watch_end();
    rbw_host_close();
    if (net_watching) online_reported_path = 0;   /* (a watcher reports no match: its next one counts its own datagrams) */
    net_watching = 0; watch_fight = 0; watch_cut = 0; ring_on = 0;
    InterlockedIncrement(&quit_gen);   /* (a watch of the opponent-quit notice under way ends: this game's results are over) */
    online_match = 0; online_reported = 0; online_arena_decided = 0; online_agreed_ms = 0; quit_room_end_ms = 0;
    net_local = -1; net_pending = 1; online_own_pad = -1;
    hs_agreed = 0; hs_seed = 0; hs_delay_ready = 0; net_delay = online_delay_set;
    memset(hs_agreed_by, 0, sizeof hs_agreed_by); memset(hs_peer_t, 0, sizeof hs_peer_t); memset(hs_peer_t_at, 0, sizeof hs_peer_t_at);
    memset(hs_rtt_min, 0, sizeof hs_rtt_min); memset(hs_rtt_t0, 0, sizeof hs_rtt_t0); memset(hs_rtt_n, 0, sizeof hs_rtt_n);
    memset(hs_rtt_ring_n, 0, sizeof hs_rtt_ring_n); memset(hs_peer_cost, 0, sizeof hs_peer_cost);
    for (int p = 0; p < RBN_PLAYERS; p++) net_ping_reset(&ping_hist[p]);
    net_delay_how = NET_DELAY_UNKNOWN;
    ch_have_mine = 0; memset(ch_have_peer, 0, sizeof ch_have_peer);
    rules_have = 0; rules_id = 0; rules_chunks = 0;
}
/* (player 1's record about to be built) 1: this set-up is an Online match, now this game's rollback match */
int ldn_in_network(u32 ip);   /* (net.h) */
void net_note_peer(u32 ip);
u32 net_local_ip(void);
int net_room_members(u32 *out, int max);
/* (a match of another melee mode) the other players of this game's Local Wireless room: the room's members (the lobby's
 * room, or a private room's) that are nodes of the game's local wireless network now; 0 outside a room */
static int lw_room_others(u32 *out, int max) {
    u32 m[16], me = net_local_ip();
    int n = net_room_members(m, 16), k = 0;
    if (!me) return 0;
    for (int i = 0; i < n && k < max; i++)
        if (m[i] != me && ldn_in_network(m[i])) out[k++] = m[i];
    return k;
}
/* (host.c, at each frame end on the game's thread, for gpu_display.c's picture shape: 16:9 for these) A networked
 * match is set up or under way: an Online one (melee mode 14, whichever netcode plays it), one agreed for rollback
 * (Online or a Local Wireless room's), a relay room's, or any while this game is in a Local Wireless room with others. */
int net_match_on(void) {
    u32 others[8];
    if (online_match || (net_mode == 2 && net_armed) || lw_room_others(others, 8) > 0) return 1;
    /* The match block's melee mode stays an online one after the match, until the next set-up: it counts only
     * while the game talks to other players (Pia, from the matchmaking on: well before GO!), so the hold ends
     * at the menus once they are gone (15 s). */
    u8 mode = ld8(MELEE_INFO);
    return (mode == ONLINE_MELEE || mode == ARENA_MELEE) && net_recent_peers(others, 8, 15000) > 0;
}
/* (outside a match of rollback's, a safe point: Online mode) every 250 ms a HERE message to each game this one's Pia
 * talks to now - from the matchmaking on, through the loading - so a game whose set-up came first waits for this one's
 * (online_setup). Nothing goes out while this game talks to no other. A match this game has left to the game's own netcode:
 * its players hear that instead (online_left), all others the HERE. */
static double here_quiet_until;   /* (SSBU_RB_ONLINE_COUNT=0: no HERE for a minute after such a match's set-up, as up to 0.6.4-rc.5) */
/* (10/12) The opponent-quit notice. After a 1-on-1 Online or Local Wireless room match whose fight ended normally, the
 * other game closing or losing its connection at or right after the last KO (a crash, its window closed, a rage quit) leaves
 * the game's own results waiting for a player whose game is gone: ~15 s on the last frame, then the game's own connection
 * error (in Quickplay the other card blank). Now: from the fight's end (online_restore) a thread of its own looks every
 * 200 ms at when anything of the other game last came - its game's own traffic (hle_net.c net_heard_ago: Pia, local
 * wireless) or rollback's messages (rbl_relay_heard_ago: the results' MENU, HERE) - and when it has been silent
 * SSBU_QUIT_NOTICE_S seconds (default 3), the silence begun no later than SSBU_QUIT_NOTICE_LATE_S (default 20) after the
 * fight's end, and THIS game's relay link answered within 2.5 s (net_link_heard_ms: a drop of this game's own connection is
 * not the other's leaving), "Opponent disconnected" is shown for 15 s (quit_notice.h has the rules). A game silent before the
 * end (the fight's own "Lost player" box) or heard past that window, this game's results over (online_forget) or 60 s:
 * nothing. SSBU_QUIT_NOTICE=0: no watch (as 0.5.8).
 * SSBU_QUIT_NOERR (default 1; 0 = the game's error as before): after that notice, the game's connection error queued by its
 * fight netcode's end is not queued (quit_errq_hook): the game goes on to its results and back to the menu as after any
 * match. Any other error, from anywhere else or at any other time, is queued as before. Read only otherwise: no state of the
 * match or of the game is touched, nothing runs in the frame.
 * TEST switch SSBU_TEST_QUIT_AT_END=<ms> (default off): this game ends itself that long after a match's fight is over
 * (the other game of a pair is then the one the notice is for). */
#include "quit_notice.h"
/* QUIT_NOTICE_062 begin: the 0.6.2 rules, here and not in quit_notice.h (a changed runtime header would compile the whole
 * runtime again on an update; tests/test_quit_notice.py builds this block with the header). */
/* (0.6.2) Where the watch is armed at all: only a Quickplay (Online, melee mode 14) 1-on-1. In a Battle Arena (melee mode
 * 20) and a Local Wireless room the match's own session ends a moment after the fight - both games go back to the room,
 * whose traffic is not the match's - so both games fell silent to each other ~0.5 s after every normal end and BOTH
 * showed "Opponent disconnected" (0.6.0 player logs, a 2-player Battle Arena: "nothing from the other game for 3.0 s,
 * last heard 0.6 s after the fight's end" on each game, at the same match). Silence there says nothing of a quit.
 * mode: the set-up's melee mode; room: a Local Wireless room's match. */
#define QUIT_NOTICE_ONLINE_MELEE 14
static int quit_notice_armed_for(int mode, int room) { return !room && mode == QUIT_NOTICE_ONLINE_MELEE; }

/* (0.6.2) The silence of a fight of the game's own netcode (#686, no rollback): it must begin within this of the fight's
 * end. Its results are not mirrored between the games, so the other game leaving its results first (its player pressed on)
 * ended its session: a 0.6.0 Quickplay log shows the notice for a silence begun 11.5 s after the end, the other game up and
 * this one already back on character select. A game closed at the last KO falls silent within ~0.5 s. */
#define QUIT_NOTICE_LATE_GN_MS 5000.0

/* (0.6.2) A Battle Arena's rollback 1-on-1: as the fight ends, each game's own netcode ends the match's session on its own
 * clock (rollback ends the fight on each game at its own moment, ~a round trip apart), and the later game's station
 * handler (13.0.5 main+0x16b3bc0: the other station left while this one's arena state is not yet 7 or 8) queues -984
 * (-0x3d8) from main+0x16b3d18: the game's communication error, and it leaves the arena (0.6.0 logs: one game of the
 * pair queued it 0.5 s after the fight's end and was back on the main menu 20 s after the results; the other, whose
 * session ended first, queued nothing and stayed in the arena). Dropped (1) only from that caller, that code, within
 * QUIT_ROOM_END_MS after such a fight's normal end (room_end > 0) and with this game's own relay link alive. */
#define QUIT_ROOM_END_MS 10000.0
static int quit_notice_room_end_drop(double now, double room_end, int code, int from_room_end, double link_ago) {
    if (room_end <= 0 || !from_room_end || code != -0x3d8) return 0;
    if (now < room_end || now - room_end > QUIT_ROOM_END_MS) return 0;
    return link_ago >= 0 && link_ago <= QUIT_NOTICE_LINK_MS;
}
/* QUIT_NOTICE_062 end */
/* QUIT_NOTICE_063 begin: the 0.6.3 rule (SSBU_RB_QP_END_DROP), here for the same reason; tests/test_quit_notice.py builds it.
 * (0.6.3, Discord "[v0.6.2] Quickplay: Post-Match Connection Error (-989)") A Quickplay ROLLBACK 1-on-1: as the fight ends,
 * each game asks its Online step "over" on its own clock, the earlier game's session ends first and the later game's station
 * handler (13.0.5 main+0x16cfc0c / +0x16cfc44 / +0x16cbc9c) queues -989 (-0x3dd) 0.02-0.05 s after the fight's end, the
 * other game up and in its results (0.6.2 player log: every rollback match, both station roles). 0.6.2's hold kept it, heard
 * the other game ~0.5 s on and queued it: "Connection error", back to the main menu, no rematch. As Battle Arena's -984
 * (quit_notice_room_end_drop), that error is now dropped (QUIT_HELD_DROP) when all of these hold:
 *   - the held error would be queued now (h == QUIT_HELD_QUEUE: the other game heard after it; a SHOW / KEEP is left as is);
 *   - rb_end: this match's watch was armed at a rollback fight's normal end (quit_watch_arm: not the game's own netcode's,
 *     not a fight the other game was lost in, the same watch as the error's);
 *   - that code, from the station handler (from_station), held within QUIT_QP_END_MS of the fight's end;
 *   - the other game heard after the error (last > held_at: it is up) and this game's own relay link alive;
 *   - the other game's own LEFT (its fight over) came in this window, at a logic frame within QUIT_QP_END_FRAMES of this
 *     game's end frame: both games reached the same result.
 * Its LEFT not come yet: still held (KEEP) up to QUIT_QP_LEFT_WAIT_MS after the error, then queued as in 0.6.2. A real
 * disconnect is not touched: a silent game gets "Opponent disconnected" (the watch's SHOW, quit_notice_held), a game lost
 * mid-fight arms no watch, and any other code, caller or time is queued as before. */
#define QUIT_QP_END_MS 2000.0         /* (the error held at most this after the fight's end: 0.02-0.05 s in the reports) */
#define QUIT_QP_LEFT_WAIT_MS 1500.0   /* (the other game's LEFT waited for this long after the error, the other game up) */
#define QUIT_QP_END_FRAMES 30u        /* (the two games' end logic frames this close: the same fight's end) */
static int quit_notice_qp_end(int h, double now, double end, double held_at, int code, int from_station, int rb_end, unsigned end_frame,
                              double left_at, unsigned left_frame, double last, double link_ago) {
    if (h != QUIT_HELD_QUEUE || !rb_end || end <= 0 || !from_station || code != -0x3dd) return h;
    if (held_at < end || held_at - end > QUIT_QP_END_MS) return h;
    if (last <= held_at || !(link_ago >= 0 && link_ago <= QUIT_NOTICE_LINK_MS)) return h;
    unsigned d = left_frame > end_frame ? left_frame - end_frame : end_frame - left_frame;
    if (left_at > 0 && left_at >= end - QUIT_QP_END_MS && d <= QUIT_QP_END_FRAMES) return QUIT_HELD_DROP;
    return now - held_at < QUIT_QP_LEFT_WAIT_MS ? QUIT_HELD_KEEP : h;
}
/* QUIT_NOTICE_063 end */
void menu_toast_for(const char *text, unsigned ms);   /* (gpu_menu.c) */
const char *menu_text(const char *source);
double net_heard_ago(u32 ip);   /* (hle_net.c, net.h) */
double net_link_heard_ms(void);   /* (net_relay.c, net.h) */
static double quit_env(const char *name, double otherwise) { const char *e = getenv(name); return e && *e ? atof(e) : otherwise; }
static volatile LONG quit_decided;   /* (the watch under way: 0 looking, 1 decided - shown or given up) */
static volatile LONG quit_verdict;   /* (... and how: QUIT_NOTICE_SHOW or QUIT_NOTICE_STOP) */
static double quit_end_ms, quit_gone_end;   /* (its fight's end; that end once "Opponent disconnected" was shown, else 0) */
static volatile LONG quit_rb_end;   /* (0.6.3: the watch armed at a rollback fight's normal end, quit_watch_arm: quit_notice_qp_end) */
static volatile u32 quit_end_frame;  /* (... and that end's logic frame, as LEFT sends it) */
static double quit_before_ms = 10000;   /* (the other game heard within this before the end, else it went before: 1.5 s for a fight of the game's own netcode) */
static double quit_late_ms = 20000;     /* (the silence begun within this of the end: SSBU_QUIT_NOTICE_LATE_S; 5 s for a fight of the game's own netcode, 0.6.2) */
static SRWLOCK quit_lock = SRWLOCK_INIT;
/* one look (the watch's thread every 200 ms, and quit_errq_hook): QUIT_NOTICE_WAIT / SHOW / STOP; SHOW and STOP once */
static int quit_look(LONG gen, int from_error) {
    if (quit_gen != gen) return QUIT_NOTICE_STOP;
    u32 ip = online_peer_ip;
    double end = quit_end_ms, now = now_ms(), a = net_heard_ago(ip), b = rbl_relay_heard_ago(ip), ago = a < b ? a : b;
    double last = ago < 1e11 ? now - ago : 0, link = net_link_heard_ms();
    int r = quit_notice_step(end, last, now, quit_env("SSBU_QUIT_NOTICE_S", 3) * 1000, quit_env("SSBU_QUIT_NOTICE_LATE_S", quit_late_ms / 1000) * 1000, quit_before_ms, 60000, link);
    if (r == QUIT_NOTICE_WAIT) return r;
    AcquireSRWLockExclusive(&quit_lock);
    int first = quit_gen == gen && !quit_decided;
    if (first) { quit_verdict = r; quit_decided = 1; if (r == QUIT_NOTICE_SHOW) quit_gone_end = end; }
    ReleaseSRWLockExclusive(&quit_lock);
    if (!first) return QUIT_NOTICE_STOP;
    if (r == QUIT_NOTICE_SHOW) {
        fprintf(stderr, "[rb] quit notice: nothing from the other game for %.1f s (last heard %.1f s after the fight's end; this game's relay answered %.0f ms ago)%s: \"%s\" shown\n",
                (now - last) / 1000, (last - end) / 1000, link, from_error ? " (looked at the game's error)" : "", QUIT_NOTICE_TEXT);
        menu_toast_for(QUIT_NOTICE_TEXT, 15000);
    } else
        fprintf(stderr, "[rb] quit notice: no notice: the other game %s\n", last <= 0 || last < end - quit_before_ms ? "was not heard just before the fight's end"
                                                                   : now - end > 60000 ? "was not found gone within 60 s (or this game's link was in doubt)" : "is still up after the match");
    return r;
}
static DWORD WINAPI quit_watch(LPVOID arg) {
    LONG gen = (LONG)(INT_PTR)arg;
    for (;;) {
        if (quit_gen != gen) { fprintf(stderr, "[rb] quit notice: the watch ends (this game's results are over, or a new match)\n"); return 0; }
        if (quit_decided || quit_look(gen, 0) != QUIT_NOTICE_WAIT) return 0;
        Sleep(200);
    }
}
static DWORD WINAPI quit_self(LPVOID arg) {   /* (TEST: SSBU_TEST_QUIT_AT_END) */
    Sleep((DWORD)(INT_PTR)arg);
    fprintf(stderr, "[rb] quit notice: TEST: this game ends itself now (SSBU_TEST_QUIT_AT_END)\n");
    fflush(stderr);
#ifdef _WIN32
    TerminateProcess(GetCurrentProcess(), 0);
#else
    ExitProcess(0);   /* (Linux, #737: the shim has no TerminateProcess; its ExitProcess is fflush + _exit) */
#endif
    return 0;
}
/* The game's network error queue (main+0x167ebf0 in 13.0.5 and 13.0.4: x0 the queue, w1 the code, w2, w3; the same code and
 * type are queued once) and where its fight netcode calls it when the other station is gone: its end (13.0.5 main+0x16cced0 ..
 * +0x16cd5d4; 13.0.4 0x71016cd070 .. 0x71016cd774: -0x3e1 / -0x3de), its station handler (return addresses 13.0.5
 * main+0x16cfc0c / +0x16cfc44; 13.0.4 0x71016cfdac / 0x71016cfde4: -0x3dd; Arena run dc3, the other game closed 0.4 s after the
 * fight's end) and main+0x16cbc9c (13.0.4 0x71016cbe3c: -0x3dd). Found by comparing the two builds' instructions. */
#define QUIT_ERRQ 0x710167ebf0ull
#define ONLINE_OBJ 0x71052c4c58ull   /* (the game's online object: +8, +0x78 is that queue, as its fight netcode reads it before its calls) */
#define QUIT_FIGHT_END_LO 0x71016cced0ull
#define QUIT_FIGHT_END_HI 0x71016cd5d4ull
#define QUIT_STATION_GONE_1 0x71016cfc0cull
#define QUIT_STATION_GONE_2 0x71016cfc44ull
#define QUIT_STATION_GONE_3 0x71016cbc9cull
#define QUIT_ARENA_STATION_LEFT 0x71016b3d18ull   /* (0.6.2: 13.0.5 main+0x16b3bc0's call, -0x3d8: quit_notice_room_end_drop) */
static GuestFn *quit_errq_orig;
/* (10/12 night) The hold (quit_notice.h quit_notice_hold): the station handler's error that comes before the notice is
 * decided (~0.45 s after the fight's end, the other game already gone) is kept here, not queued; the game's thread looks at
 * it at each frame end (quit_held_tick, from frame_end_after: the game's main thread, as the fight netcode that queued it)
 * and drops it once "Opponent disconnected" is shown, or queues it then, as the game would have, when the notice is given
 * up, the other game is heard again, its own link was in doubt or no decision came in time. No wait on the game's thread:
 * a look at a count each frame while nothing is held. */
#define QUIT_HELD_N 4
typedef struct { u64 q, w2, w3, lr; int code; double at; LONG gen; DWORD tid; } QuitHeld;
static QuitHeld quit_held_e[QUIT_HELD_N];
static volatile LONG quit_held_n;
static int quit_hold(Cpu *c, LONG gen, int code) {
    double now = now_ms(), link = net_link_heard_ms();
    if (quit_gen != gen || !quit_notice_hold(now, quit_end_ms, quit_decided, code, 1, link)) return 0;
    AcquireSRWLockExclusive(&quit_lock);
    int k = quit_held_n, dup = 0;
    for (int i = 0; i < k; i++) if (quit_held_e[i].code == code && quit_held_e[i].w3 == (c->x[3] & 0xff)) dup = 1;   /* (the queue takes a code and type once) */
    if (!dup && k < QUIT_HELD_N) {
        quit_held_e[k].q = c->x[0]; quit_held_e[k].code = code; quit_held_e[k].w2 = c->x[2] & 0xff; quit_held_e[k].w3 = c->x[3] & 0xff;
        quit_held_e[k].at = now; quit_held_e[k].gen = gen; quit_held_e[k].tid = GetCurrentThreadId(); quit_held_e[k].lr = c->x[30];
        quit_held_n = k + 1;
    }
    ReleaseSRWLockExclusive(&quit_lock);
    if (!dup && k >= QUIT_HELD_N) return 0;
    fprintf(stderr, "[rb] quit notice: the game's connection error (code %d, w2 %u, w3 %u, from main+%#llx) %.2f s after the fight's end, before the notice is decided: held (this game's relay answered %.0f ms ago; thread %lu)\n",
            code, (unsigned)(c->x[2] & 0xff), (unsigned)(c->x[3] & 0xff), (unsigned long long)(c->x[30] - 0x7100000000ull), (now - quit_end_ms) / 1000, link, (unsigned long)GetCurrentThreadId());
    return 1;
}
static void quit_held_tick(Cpu *c) {   /* (the game's thread, each frame end) */
    if (!quit_held_n) return;
    double now = now_ms(), quiet = quit_env("SSBU_QUIT_NOTICE_S", 3) * 1000;
    u32 ip = online_peer_ip;
    double a = net_heard_ago(ip), b = rbl_relay_heard_ago(ip), ago = a < b ? a : b, last = ago < 1e11 ? now - ago : 0;
    static int qp = -1;   /* (0.6.3 SSBU_RB_QP_END_DROP, default on; 0 = 0.6.2's hold alone) */
    if (qp < 0) { const char *q = getenv("SSBU_RB_QP_END_DROP"); qp = !(q && *q == '0'); }
    int p = 1 - net_local;
    double left_at = qp && p >= 0 && p < RBN_PLAYERS ? net_left_heard_ms[p] : 0, link = qp ? net_link_heard_ms() : -1;
    u32 left_frame = qp && p >= 0 && p < RBN_PLAYERS ? net_left_heard_frame[p] : 0;
    AcquireSRWLockExclusive(&quit_lock);
    int n = quit_held_n, k = 0, m = 0, act[QUIT_HELD_N], qpd[QUIT_HELD_N];
    QuitHeld e[QUIT_HELD_N];
    for (int i = 0; i < n; i++) {
        int same = quit_held_e[i].gen == quit_gen;
        int d = !same ? QUIT_NOTICE_STOP : quit_decided ? (int)quit_verdict : QUIT_NOTICE_WAIT;
        int r = quit_notice_held(now, quit_held_e[i].at, last, d, quiet), r0 = r;
        if (qp) {
            u64 lr = quit_held_e[i].lr;
            int st = lr == QUIT_STATION_GONE_1 || lr == QUIT_STATION_GONE_2 || lr == QUIT_STATION_GONE_3;
            r = quit_notice_qp_end(r, now, quit_end_ms, quit_held_e[i].at, quit_held_e[i].code, st, same && quit_rb_end && net_n == 2,
                                   quit_end_frame, left_at, left_frame, last, link);
        }
        if (r == QUIT_HELD_KEEP) quit_held_e[k++] = quit_held_e[i];
        else { e[m] = quit_held_e[i]; qpd[m] = r != r0; act[m++] = r; }
    }
    quit_held_n = k;
    ReleaseSRWLockExclusive(&quit_lock);
    for (int j = 0; j < m; j++) {
        const char *why = qpd[j] ? "dropped: a Quickplay rollback match both games ended normally at the same frame (the other game up, its LEFT heard; SSBU_RB_QP_END_DROP)"
                        : act[j] == QUIT_HELD_DROP ? "dropped: \"Opponent disconnected\" shown (SSBU_QUIT_NOERR)" : "queued now, as the game would have (the notice given up, the other game heard again, or no decision in time)";
        fprintf(stderr, "[rb] quit notice: the held error (code %d, w2 %u, w3 %u, held %.2f s, thread %lu; this thread %lu): %s\n", e[j].code, (unsigned)e[j].w2, (unsigned)e[j].w3,
                (now - e[j].at) / 1000, (unsigned long)e[j].tid, (unsigned long)GetCurrentThreadId(), why);
        if (act[j] != QUIT_HELD_QUEUE || !quit_errq_orig) continue;
        Cpu t = *c;   /* (a copy: the frame end's own registers stay as they are) */
        t.x[0] = e[j].q; t.x[1] = (u64)(u32)e[j].code; t.x[2] = e[j].w2; t.x[3] = e[j].w3;
        t.sp = (c->sp - 0x4000) & ~15ull; t.x[30] = 0;   /* (below the caller's frame) */
        quit_errq_orig(&t);
    }
}
static void quit_errq_hook(Cpu *c) {
    u64 lr = c->x[30]; int code = (int)(i32)(u32)c->x[1];
    if (lr == QUIT_ARENA_STATION_LEFT) {   /* (0.6.2: a Battle Arena's session ended by the other game first, after a normal fight end) */
        const char *e = getenv("SSBU_ARENA_END_NOERR");
        double now = now_ms(), end = quit_room_end_ms, link = net_link_heard_ms();
        if (!(e && *e == '0') && quit_notice_room_end_drop(now, end, code, 1, link)) {
            fprintf(stderr, "[rb] arena: the game's communication error (code %d, w2 %u, w3 %u) %.2f s after the Battle Arena fight's normal end not queued: "
                            "the other game ended the match's session first (SSBU_ARENA_END_NOERR; this game's relay answered %.0f ms ago)\n",
                    code, (unsigned)(c->x[2] & 0xff), (unsigned)(c->x[3] & 0xff), (now - end) / 1000, link);
            return;
        }
    }
    int from_end = (lr >= QUIT_FIGHT_END_LO && lr < QUIT_FIGHT_END_HI) || lr == QUIT_STATION_GONE_1 || lr == QUIT_STATION_GONE_2 || lr == QUIT_STATION_GONE_3;
    if (from_end) {
        const char *e = getenv("SSBU_QUIT_NOERR");
        LONG gen = quit_gen;
        if (!quit_decided && quit_end_ms > 0) quit_look(gen, 1);   /* (the error may come before the watch's next look) */
        double gone;
        AcquireSRWLockShared(&quit_lock); gone = quit_gen == gen ? quit_gone_end : 0; ReleaseSRWLockShared(&quit_lock);
        if (!(e && *e == '0') && quit_notice_drop_error(now_ms(), gone, code, from_end)) {
            fprintf(stderr, "[rb] quit notice: the game's connection error after the match (code %d, w2 %u, w3 %u) not queued: the opponent disconnected after the fight's normal end (SSBU_QUIT_NOERR)\n",
                    code, (unsigned)(c->x[2] & 0xff), (unsigned)(c->x[3] & 0xff));
            return;
        }
        if (!(e && *e == '0') && quit_hold(c, gen, code)) return;   /* (held: the notice not decided yet; quit_held_tick) */
    }
    {   static LONG n; if (InterlockedIncrement(&n) <= 20) fprintf(stderr, "[rb] the game queues a network error: code %d, w2 %u, w3 %u, from main+%#llx%s\n", code,
                                                                (unsigned)(c->x[2] & 0xff), (unsigned)(c->x[3] & 0xff), (unsigned long long)(lr - 0x7100000000ull), from_end ? " (its fight netcode's end)" : ""); }
    quit_errq_orig(c);
}
static void quit_errq_install(void) {   /* (once, at the first online match's set-up: before any fight's end) */
    static LONG done;
    const char *e = getenv("SSBU_QUIT_NOTICE"), *k = getenv("SSBU_QUIT_NOERR");
    if ((e && *e == '0') || (k && *k == '0') || InterlockedExchange(&done, 1)) return;
    u64 o = rt_hook_function(QUIT_ERRQ, rt_native(quit_errq_hook, "the game's network error queue (SSBU_QUIT_NOERR)"));
    if (o) quit_errq_orig = rt_lookup(o);
    fprintf(stderr, "[rb] quit notice: the game's network error queue %s (SSBU_QUIT_NOERR)\n", o && quit_errq_orig ? "watched" : "NOT watched: its error stays as before");
}
static void quit_watch_arm(void) {
    {   const char *t = getenv("SSBU_TEST_QUIT_AT_END");
        if (t && *t) { HANDLE h = CreateThread(NULL, 0, quit_self, (LPVOID)(INT_PTR)atoi(t), 0, NULL); if (h) CloseHandle(h); } }
    const char *e = getenv("SSBU_QUIT_NOTICE");
    if (e && *e == '0') return;
    LONG gen = InterlockedIncrement(&quit_gen);
    AcquireSRWLockExclusive(&quit_lock); quit_decided = 0; quit_gone_end = 0; quit_end_ms = 0; quit_before_ms = 10000; quit_late_ms = 20000; quit_rb_end = 0; ReleaseSRWLockExclusive(&quit_lock);
    quit_room_end_ms = 0;
    int p = 1 - net_local;
    if (net_n != 2 || net_local < 0 || net_local > 1 || !online_peer_ip) return;   /* (1-on-1 only) */
    if (net_self_cut || (net_gone_after[p] && net_gone_shown[p])) {
        fprintf(stderr, "[rb] quit notice: no watch: the other game was gone before this fight's end (its box said so)\n");
        return;
    }
    {   /* (0.6.2) Quickplay only: in a Battle Arena or a Local Wireless room both games fall silent to each other after every
         * normal end (QUIT_NOTICE_062 quit_notice_armed_for). SSBU_QUIT_NOTICE_ROOMS=1: watched there too, as 0.6.0/0.6.1. */
        const char *r = getenv("SSBU_QUIT_NOTICE_ROOMS");
        if (!(r && *r == '1') && !quit_notice_armed_for(online_hdr[0], online_lw)) {
            if (!online_lw && online_hdr[0] == ARENA_MELEE) quit_room_end_ms = now_ms();   /* (its session's end error: quit_errq_hook) */
            fprintf(stderr, "[rb] quit notice: no watch: %s's match (the room's session, not the match's, goes on after the fight)\n",
                    online_lw ? "a Local Wireless room" : "a Battle Arena");
            return;
        }
    }
    quit_end_frame = ld32(LOGIC_FRAME);   /* (as net_left_send, called after this, sends it: the other game's LEFT the same) */
    quit_rb_end = 1;   /* (0.6.3: SSBU_RB_QP_END_DROP, quit_notice_qp_end) */
    quit_end_ms = now_ms();
    HANDLE h = CreateThread(NULL, 0, quit_watch, (LPVOID)(INT_PTR)gen, 0, NULL);
    if (h) CloseHandle(h);
    fprintf(stderr, "[rb] quit notice: watching the other game's messages after the fight (SSBU_QUIT_NOTICE; its connection error dropped then: %s)\n",
            quit_errq_orig ? "yes" : "no");
}
/* (#686 + the notice) A 1-on-1 Online fight of the GAME'S OWN netcode (the other game's rollback off) decided normally or by
 * the clock (ms_gn_end, on the game's thread): the same watch and the same hold. The other game is only its game's own traffic
 * (Pia, through the relay: net_heard_ago), every frame while its session lives, also on the results; heard within 1.5 s before
 * the fight's end (a game gone mid-fight is not this). Its error queued during the fight is never held (only after the end). */
static void quit_watch_arm_gn(void) {
    const char *e = getenv("SSBU_QUIT_NOTICE");
    if (e && *e == '0') return;
    u32 ips[8];
    int n = net_recent_peers(ips, 8, 3000);
    LONG gen = InterlockedIncrement(&quit_gen);
    AcquireSRWLockExclusive(&quit_lock); quit_decided = 0; quit_gone_end = 0; quit_end_ms = 0; quit_before_ms = 1500; quit_late_ms = QUIT_NOTICE_LATE_GN_MS; quit_rb_end = 0; ReleaseSRWLockExclusive(&quit_lock);
    quit_room_end_ms = 0;
    if (n != 1) { fprintf(stderr, "[rb] quit notice: no watch: %d other games heard at this fight's end (the game's own netcode)\n", n); return; }
    {   const char *r = getenv("SSBU_QUIT_NOTICE_ROOMS");   /* (0.6.2: Quickplay only, as quit_watch_arm) */
        u8 mode = ld8(MELEE_INFO);
        if (!(r && *r == '1') && !quit_notice_armed_for(mode, 0)) {
            fprintf(stderr, "[rb] quit notice: no watch: a match of melee mode %u (a Battle Arena's or a room's: the room goes on after the fight)\n", mode);
            return;
        }
    }
    online_peer_ip = ips[0];
    quit_errq_install();   /* (SSBU_QUIT_NOERR: once; already there if this match's set-up got as far) */
    quit_end_ms = now_ms();
    HANDLE h = CreateThread(NULL, 0, quit_watch, (LPVOID)(INT_PTR)gen, 0, NULL);
    if (h) CloseHandle(h);
    fprintf(stderr, "[rb] quit notice: watching the other game's traffic after a fight of the game's own netcode (SSBU_QUIT_NOTICE; its connection error held and dropped then: %s)\n",
            quit_errq_orig ? "yes" : "no");
}
int rb_movie_ready(void);   /* (hle_rb_movie.c: Final Smash movies by the logic frame) */
#ifdef __linux__
int rt_ww_whole(void);      /* (linux/win32.c: 0 when some guest memory's writes are seen by nobody) */
#else
static int rt_ww_whole(void) { return 1; }
#endif
static void online_here(void) {
    static double last;
    double t = now_ms();
    if (t - last < 250.0 || t < here_quiet_until) return;
    last = t;
    u32 ips[8];
    int n = net_recent_peers(ips, 8, 3000), k = t < online_left.until ? online_left.n : 0;
    for (int i = 0; i < k; i++) rbl_relay_match(online_left.ip[i], RBN_VERSION, &online_left.say);
    if (!n || !rb_movie_ready() || !rt_ww_whole()) return;
    for (int i = 0; i < n; i++) rbw_can_send(ips[i]);   /* (delayed spectating) */
    for (int i = 0; i < n; i++) {
        int left = 0;
        for (int j = 0; j < k; j++) left |= online_left.ip[j] == ips[i];
        if (!left) { rbl_relay_here(ips[i], RBN_VERSION); rbl_relay_mods(ips[i], mod_play_own()); }
    }
}
/* In a match: once a second, to the others in the arena, that this game plays and watches with rollback (their arena's note). */
static void online_here_busy(void) {
    static double last;
    double t = now_ms();
    if (t - last < 1000.0) return;
    last = t;
    u32 ips[8];
    int n = net_recent_peers(ips, 8, 3000);
    if (!n || !rb_movie_ready() || !rt_ww_whole()) return;
    for (int i = 0; i < n; i++) { rbw_can_send(ips[i]); rbw_name_send(ips[i]); }
}
/* The arena's note, twice a second in the menus: every other game this one talks to, and whether it has said it plays with rollback
 * (HERE) and can look on at it (SPEC). What a game has said holds while it is here: an older one says nothing in a match of its own.
 * A new one has HERE_ASK_MS to speak. SSBU_RB_ARENA_NOTE=0: not shown. */
#define HERE_ASK_MS 5000.0
/* The arena's members by the game's own list (13.0.5; found 29 Dec): the object at main's 0x71052ab958, from + 0x40018 on 120 bytes each,
 * the player's id twice, 24 bytes of its session, the name's hash, its length and the name in UTF-16; after the last, id 0. Read only,
 * and every field checked: another object there gives no names. */
#define ARENA_LIST_PTR 0x71052ab958ull
static int arena_names(char (*out)[33], int max) {
    int n = 0;
    struct { u64 id, again; u8 session[28]; u32 len; u16 name[36]; } list[8];
    _Static_assert(sizeof list == 8 * 120, "the arena's list, 120 bytes a member");
    u64 p = 0;
    if (!peek(ARENA_LIST_PTR, &p, 8) || !p || (p & 7) || !peek(p + 0x40018, list, sizeof list)) return 0;
    for (int i = 0; i < 8 && n < max; i++) {
        u32 len = list[i].len;
        if (!list[i].id || list[i].id != list[i].again || !len || len > 16) break;
        const u16 *w = list[i].name;
        int k = 0;
        u32 j = 0;
        for (; j < len && w[j]; j++) {   /* (UTF-8, as net_player_name's; what the note's font lacks it shows as it does elsewhere) */
            u32 ch = w[j];
            if (ch < 0x80) { if (k > 31) break; out[n][k++] = ch < 0x20 ? '?' : (char)ch; }
            else if (ch < 0x800) { if (k > 30) break; out[n][k++] = (char)(0xC0 | ch >> 6); out[n][k++] = (char)(0x80 | (ch & 63)); }
            else { if (k > 29) break; out[n][k++] = (char)(0xE0 | ch >> 12); out[n][k++] = (char)(0x80 | (ch >> 6 & 63)); out[n][k++] = (char)(0x80 | (ch & 63)); }
        }
        if (j < len && !w[j]) break;   /* (its length is not its own: no such list) */
        out[n++][k] = 0;
    }
    return n;
}
const char *net_player_name(void);   /* (net_relay.c) */
/* An older version doesn't say its player's name: the arena's names less this player's and those that were said are theirs. */
static void arena_name_rest(RbmHere *h, int n) {
    char all[8][33];
    int left = 0, k;
    for (int i = 0; i < n; i++) left += !h[i].name[0];
    if (!left || !(k = arena_names(all, 8))) return;   /* (every name said, or nobody here: nothing asked) */
    for (int i = -1; i < n; i++) {
        const char *said = i < 0 ? net_player_name() : h[i].name;
        if (!said || !*said) continue;
        for (int j = 0; j < k; j++) {   /* (the game cuts a long name) */
            size_t l = strlen(all[j]);
            if (l && !strncmp(all[j], said, l) && (!said[l] || l >= 10)) { all[j][0] = 0; break; }
        }
    }
    for (int i = 0, j = 0; i < n; i++) {
        if (h[i].name[0]) continue;
        while (j < k && !all[j][0]) j++;
        if (j < k) snprintf(h[i].name, sizeof h[i].name, "%s", all[j++]);
    }
}
void menu_arena_note(const char *text, int kind);   /* (gpu_menu.c) */
/* (a match's fighters are there, from its loading to the end of its results: FighterManager's entry count, impl + 0xa0. The note is the
 * arena's alone: without this it lay over the results screen) */
static int note_fighters(void) { u64 impl = fm_impl(); u32 n = 0; return impl && peek(impl + 0xa0, &n, 4) && n > 0; }
/* This game's own rollback is off (rbw_say_off's thread, twice a second): its player is told too, in an arena with others, outside fights. */
void rb_off_note(void) {
    static int on = -1, was;
    char all[8][33], text[80];
    const char *name = net_player_name();
    if (on < 0) { const char *e = getenv("SSBU_RB_ARENA_NOTE"); on = rbw_on() && !(e && *e == '0'); }
    if (!on) return;
    u32 ip;
    int show = net_recent_peers(&ip, 1, 3000) > 0 && arena_names(all, 8) > 1 && !fight_flag() && !note_fighters();   /* (in this order: this runs before the game is loaded, too) */
    if (show != was) { was = show; fprintf(stderr, "[rb] online: the arena's note: this game's own rollback is off (%s)\n", show ? "shown" : "not shown"); }
    if (!show) return;
    snprintf(text, sizeof text, "Rollback: Disabled\n%s: Rollback Set to OFF", name && *name ? name : "Someone");
    menu_arena_note(text, 0);
}
static void online_arena_note(void) {
    static struct { u32 ip; double first, last; int state; } who[8];
    static double at; static int on = -1, said = -2;
    static char was[400];
    double t = now_ms();
    if (on < 0) { const char *e = getenv("SSBU_RB_ARENA_NOTE"); on = rbw_on() && !(e && *e == '0'); }
    if (!on || t - at < 500) return;
    if (at > 0 && t - at > 2000) for (int j = 0; j < 8; j++) if (who[j].ip) { who[j].last += t - at; who[j].first += t - at; }   /* (this game was in a match: not looked at) */
    at = t;
    u32 ips[8];
    int n = net_recent_peers(ips, 8, 3000);
    for (int i = 1; i < n; i++) for (int j = i; j > 0 && ips[j] < ips[j - 1]; j--) { u32 x = ips[j]; ips[j] = ips[j - 1]; ips[j - 1] = x; }   /* (the names keep their order) */
    RbmHere h[8];
    for (int i = 0; i < n; i++) {
        int k = -1, old = 0;
        for (int j = 0; j < 8; j++) { if (who[j].ip == ips[i]) k = j; if (who[j].last < who[old].last) old = j; }
        if (k < 0 || t - who[k].last > 60000) { if (k < 0) k = old; who[k].ip = ips[i]; who[k].first = t; who[k].state = RBH_ASKING; }
        who[k].last = t;
        int v = rbl_relay_other_version(ips[i]);
        int s = rbw_off_said(ips[i], 3000) ? RBH_OFF : rbw_can_said(ips[i], 3000) ? RBH_FULL : v > RBN_VERSION ? RBH_NEWER : v ? RBH_NONE
              : rbl_relay_heard_ago(ips[i]) < 3000 ? RBH_NO_WATCH : RBH_ASKING;
        /* (a game that can look on says both, HERE a moment sooner: an old one is only called so once its time to speak is over) */
        if (s == RBH_OFF || s == RBH_FULL || v || (s == RBH_NO_WATCH && who[k].state != RBH_FULL && t - who[k].first > HERE_ASK_MS)) who[k].state = s;
        else if (who[k].state == RBH_ASKING && t - who[k].first > HERE_ASK_MS) who[k].state = RBH_NONE;
        h[i].state = who[k].state;
        if (!rbw_name_of(ips[i], h[i].name)) net_peer_name(ips[i], h[i].name);   /* (an older version says none itself) */
        rbw_name_send(ips[i]);
    }
    char text[400];
    arena_name_rest(h, n);
    int kind = rbm_arena_note(h, n, text, sizeof text);
    if (kind >= 0 && note_fighters()) kind = -1;   /* (nobody else here: nothing to show, nothing asked) */
    menu_arena_note(kind < 0 ? NULL : text, kind);
    if (kind != said || strcmp(text, was)) {
        int by[RBH_FULL + 1] = {0};
        said = kind; snprintf(was, sizeof was, "%s", text);
        for (int i = 0; i < n; i++) by[h[i].state]++;
        /* (how many of each, not who: a pre-release sends its log) */
        fprintf(stderr, "[rb] online: the arena's note: %s (%d others: %d ready, %d off, %d without a word of it, %d that can't look on, %d newer, %d asked)\n",
                kind < 0 ? "none" : kind == 0 ? "Disabled" : kind == 1 ? "Enabled" : "Checking", n, by[RBH_FULL], by[RBH_OFF], by[RBH_NONE], by[RBH_NO_WATCH], by[RBH_NEWER], by[RBH_ASKING]);
    }
}
/* (each safe point) its fight has begun: the other game waits for nothing any more. The flag must have been clear since the match was
 * left: the controls screen leaves it set (net_leftover). */
static void online_left_over(int fight) {
    if (!fight) online_left.off = 1;
    else if (online_left.off) online_left.until = 0;
}
static int online_setup_try(u64 st);
/* The match being set up (hle_rb_match.h): its players by the game's own table, the addresses the other one may have, and what
 * this game says to them. SSBU_RB_ONLINE_COUNT=0: the players counted by the addresses sent to in the last 30 s, nothing said
 * to the other game and no HERE for a minute, as up to 0.6.4-rc.5. */
static struct { int n, why, players; RbmPeer p[8]; RblMatch say; } online_up;
static int online_count_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_ONLINE_COUNT"); on = !(e && *e == '0'); }
    return on;
}
static void online_say(int state) {
    if (!online_count_on()) return;
    online_up.say.state = state;
    for (int i = 0; i < online_up.n; i++) rbl_relay_match(online_up.p[i].ip, RBN_VERSION, &online_up.say);
}
static void online_listen(void) {   /* (what they said, as of now) */
    for (int i = 0; i < online_up.n; i++) online_up.p[i].said_ago = online_count_on() ? rbl_relay_match_said(online_up.p[i].ip, &online_up.p[i].said) : 1e12;
}
static int online_setup(u64 st) {
    /* (every set-up starts anew: nothing kept of the last match's, whoever it was with) */
    online_left.until = 0;
    memset(&online_up, 0, sizeof online_up);
    perf_fight_left("", 0, 0);
    {   const char *e = getenv("SSBU_RB_TEST_LATE_MS"); if (e && atoi(e) > 0) Sleep((DWORD)atoi(e)); }   /* (tests: this set-up comes that much later, nothing said meanwhile) */
    int ok = online_setup_try(st);
    if (ok || !online_up.why) { if (!ok && !online_count_on()) here_quiet_until = now_ms() + 60000.0; return ok; }
    /* a match this game leaves to the game's own netcode: the other game is told, so that it leaves it too and does not wait */
    fprintf(stderr, "[rb] online: left to the game's own netcode: %s; players %d, addresses %d\n", rbm_word(online_up.why), online_up.players, online_up.n);
    perf_fight_left(rbm_word(online_up.why), online_up.players, online_up.n);
    if (!online_count_on()) { here_quiet_until = now_ms() + 60000.0; return 0; }
    online_up.say.reason = online_up.why & 63;
    online_say(RBL_MATCH_LEFT);
    online_left.n = online_up.n; online_left.say = online_up.say; online_left.until = now_ms() + ONLINE_WAIT_MAX_MS; online_left.off = 0;
    for (int i = 0; i < online_up.n; i++) online_left.ip[i] = online_up.p[i].ip;
    return 0;
}
/* The game's own table of the match's 8 places (13.0.5 main+0x5308770, 0x1c8 bytes each: the panel being built is made from it,
 * main+0x1787690; +0x30 who plays there, +0x40 the fighter), read and never written. 0: not there, or not this match's. */
#define PLACES_TYPE 0x71053087a0ull
#define PLACES_CHARA 0x71053087b0ull
#define PLACES_STEP 0x1c8
/* (a Battle Arena) the game marks its own place of the table at + 0x4e (13.0.5: three games in one arena, the mark on place 0, 1 and,
 * looking on, 2; with place 0 empty, its own game had none marked) */
#define PLACES_MINE 0x71053087beull
static int online_places(u64 st, u32 *key, int *people) {
    unsigned type[RBM_PLACES]; unsigned long long chara[RBM_PLACES];
    *key = 0; *people = 0;
    if (!readable(PLACES_TYPE, RBM_PLACES * PLACES_STEP)) return 0;
    for (int i = 0; i < RBM_PLACES; i++) { type[i] = ld32(PLACES_TYPE + (u64)i * PLACES_STEP); chara[i] = ld64(PLACES_CHARA + (u64)i * PLACES_STEP); }
    int n = rbm_players(type, chara, ld32(st + 0x78), ld64(st + 0x88));
    if (n) { *key = rbm_key(type, chara); *people = rbm_people(type); }
    char t[RBM_PLACES * 12 + 1]; size_t k = 0;
    for (int i = 0; i < RBM_PLACES; i++) k += (size_t)snprintf(t + k, sizeof t - k, " %x", type[i]);
    fprintf(stderr, "[rb] online: the match's places by the game's table:%s: %d players, %d people%s\n", t, n, *people, n ? "" : " (NOT this match's table: the addresses are counted)");
    return n;
}
/* The side of the ring the member at a place of the arena stands on, 0 left and 1 right, as the game keeps it: it numbers the match's
 * fighters by it (main+0x17897b0), and gives the result's cards and the win by that number. -1: not there. */
#define ARENA_SESSION 0x71052c4c58ull
#define ARENA_SIDES 0x23740
#define ARENA_MEMBER 0x1e0
static int ring_side(int place) {
    u64 p = readable(ARENA_SESSION, 8) ? ld64(ARENA_SESSION) : 0;
    p = p && readable(p + 8, 8) ? ld64(p + 8) : 0;
    p = p && readable(p + 0x88, 8) ? ld64(p + 0x88) : 0;
    p += ARENA_SIDES + (u64)place * ARENA_MEMBER;
    return p > 0x100000 && readable(p, 1) ? (signed char)ld8(p) : -1;
}
/* (a Battle Arena of two fighters) rbm_ring by the game's table, into ring_at; the fighters by the ring's sides, as the game numbers
 * them: by their places, the one who lost was shown as the winner whenever the two stood the other way round. At the first two places
 * nothing is moved and the game's own numbers stay. */
static int ring_places(int *mine) {
    unsigned type[RBM_PLACES]; unsigned char mark[RBM_PLACES];
    *mine = -1;
    if (!readable(PLACES_TYPE, RBM_PLACES * PLACES_STEP)) return 0;
    for (int i = 0; i < RBM_PLACES; i++) { type[i] = ld32(PLACES_TYPE + (u64)i * PLACES_STEP); mark[i] = ld8(PLACES_MINE + (u64)i * PLACES_STEP); }
    *mine = rbm_ring(type, mark, ring_at);
    if (*mine >= 0 && (ring_at[0] != 0 || ring_at[1] != 1)) {
        int a = ring_side(ring_at[0]), b = ring_side(ring_at[1]);
        fprintf(stderr, "[rbw] the fighters' sides of the ring, by their places: %d %d\n", a, b);
        if (a == 1 && b == 0) { int t = ring_at[0]; ring_at[0] = ring_at[1]; ring_at[1] = t; if (*mine < 2) *mine = 1 - *mine; }
    }
    return *mine >= 0;
}
/* A panel, filled again from another place: main+0x1787690 (the place, the panel), as the match set-up's loop calls it before each record */
#define PANEL_FROM_PLACE 0x7101787690ull
static void ring_panel(Cpu *c, u64 st, int place) {
    static Cpu keep;
    keep = *c;
    c->x[0] = (u64)place; c->x[1] = st;
    rt_call(c, PANEL_FROM_PLACE);
    *c = keep;
}
/* (the other player's address chosen: this match's link is with it) */
static int online_take(int own, u32 ip) {
    u32 ips[RBN_PLAYERS] = {0};
    ips[1 - own] = ip;
    net_n = 2;
    if (!rbl_relay_online(own, net_n, ips)) return 0;
    net_local = own; net_pending = 0;
    online_peer_ip = ip;   /* (the opponent-quit notice: quit_watch) */
    if (own == 0) rbl_players(net_n);
    return 1;
}
/* (0.6.6) Mods that change the game and are not the same on the two games (mod_play.h): the match is not played. Both games hear each
 * other's mods from the moment they meet, so both stop here, while the match is set up; both players are told, and the game gets the
 * network error its own fight netcode queues when the other game is gone (QUIT_ERRQ, code -0x3dd): it ends the match and goes back
 * to the menu by its own way. In a Battle Arena, and for mods that only may change the game: a warning, and the match is played. */
static volatile LONG mods_error_due;   /* (queued by the game's own thread: mods_error_tick) */
static int online_mods_differ(u32 ip, int arena) {
    ModPlay theirs;
    const ModPlay *mine = mod_play_own();
    int said = rbl_relay_mods_said(ip, &theirs), v = mine && said ? mod_play_verdict(mine, &theirs) : MOD_PLAY_GO;
    void perf_rb_mods(int word);   /* (debug_perf_session.c) */
    memset(online_mods, 0, sizeof online_mods);   /* (kept for a desync's record: desync_first) */
    if (mine) online_mods[0] = *mine;
    if (said) online_mods[1] = theirs;
    online_mods_have = (mine != NULL) | (said ? 2 : 0);
    online_mods_word = mod_play_word(mine, said ? &theirs : NULL);
    perf_rb_mods(online_mods_word);
    if (v == MOD_PLAY_GO && mine && said && mine->was != theirs.was) fprintf(stderr, "[mods] online: cloth, cameras or an added costume slot's parameters are not the same (here: %s): the match is played\n", *mod_play_names(1) ? mod_play_names(1) : "none");
    if (v == MOD_PLAY_GO) return 0;
    int was = theirs.old;   /* (a 0.6.6 or 0.6.7: by its rule, as it stops by it) */
    unsigned ours_n = was ? mine->nwas : mine->ngame;
    fprintf(stderr, "[mods] online: the other game's mods are not this one's%s: %u files that change the game here, %u there (%s); %u that may here, %u there (%s): %s\n",
            was ? " (by the rule of 0.6.6, the other game's)" : "", ours_n, theirs.ngame, (was ? mine->was : mine->game) == theirs.game ? "the same" : "DIFFERENT", mine->nmaybe, theirs.nmaybe, mine->maybe == theirs.maybe ? "the same" : "different",
            v == MOD_PLAY_STOP && !arena ? "the match is stopped before its start" : "a warning, the match is played");
    if (v == MOD_PLAY_STOP && !arena) {
        if (ours_n) {
            char t[640];
            snprintf(t, sizeof t, "%s\n%s", menu_text(MOD_PLAY_STOP_TEXT), mod_play_names(was));
            menu_toast_for(t, 20000);
        } else menu_toast_for(menu_text(MOD_PLAY_STOP_THEIRS_TEXT), 20000);
        for (int k = 0; k < 5; k++) { rbl_relay_mods(ip, mine); Sleep(20); }   /* (so that the other game knows why, too) */
        InterlockedExchange(&mods_error_due, 1);
        return 1;
    }
    menu_toast_for(menu_text(MOD_PLAY_WARN_TEXT), 10000);
    return 0;
}
static void mods_error_tick(Cpu *c) {   /* (the game's thread, each frame end) */
    if (!mods_error_due) return;
    mods_error_due = 0;
    u64 o = readable(ONLINE_OBJ, 8) ? ld64(ONLINE_OBJ) : 0;
    o = o && readable(o + 8, 8) ? ld64(o + 8) : 0;
    o = o && readable(o + 0x78, 8) ? ld64(o + 0x78) : 0;
    GuestFn *f = quit_errq_orig ? quit_errq_orig : rt_lookup(QUIT_ERRQ);
    if (!o || !f) { fprintf(stderr, "[mods] online: the game's network error queue was not found: the match goes on with the game's own netcode\n"); return; }
    Cpu t = *c;   /* (a copy, as quit_held_tick) */
    t.x[0] = o; t.x[1] = (u64)(u32)-0x3dd; t.x[2] = 2; t.x[3] = 0;
    t.sp = (c->sp - 0x4000) & ~15ull; t.x[30] = 0;
    f(&t);
    fprintf(stderr, "[mods] online: the game's network error queued: it ends this match\n");
}
/* A watcher's set-up: player 1's game is found by what it says of this match (RblMatch: the same key, slot 0), and asked for its
 * seed, delay, rules and choices; they come as a player's would. 1: this game watches. 0: the players' match is the game's own
 * netcode's (they said so, or said nothing). */
#define WATCH_WAIT_MS 50000.0   /* (the players' own wait for each other lasts 45 s at most) */
static int online_watch(const u32 *seen, int peers, u32 key) {
    double t0 = now_ms();
    int host = -1, other = -1;
    fprintf(stderr, "[rbw] this game looks on: asking the players' games for the match (%d addresses)\n", peers);
    here_quiet_until = 0;
    while (now_ms() - t0 < WATCH_WAIT_MS) {
        int waits = 0;
        for (int i = 0; i < peers; i++) {
            rbw_can_send(seen[i]);
            RblMatch m;
            if (rbl_relay_match_said(seen[i], &m) > RBM_FRESH_MS || m.key != key || m.slot > 1) continue;
            if (m.state == RBL_MATCH_LEFT) {
                if (host >= 0) online_forget("the players leave this match to the game's own netcode");
                fprintf(stderr, "[rbw] the players leave this match to the game's own netcode: so does this game\n");
                online_up.why = RBM_WATCHER;
                net_wait_say(NULL);
                return 0;
            }
            waits++;
            if (m.slot == 0 && host < 0) {
                u32 ips[RBN_PLAYERS] = {0};
                host = i;
                for (int k = 0; k < peers; k++) if (k != i) other = k;
                ips[0] = seen[i]; ips[1] = other >= 0 ? seen[other] : 1;
                if (!rbl_relay_online(2, 2, ips)) { fprintf(stderr, "[rbw] no link to player 1's game\n"); online_up.why = RBM_LINK; return 0; }
                net_n = 2; net_local = 2; net_pending = 0; net_watching = 1; online_peer_ip = 0;
                watch_host = seen[i]; watch_key = key; watch_fight = 0;
            }
        }
        if (host >= 0) net_hello(1);
        if (hs_agreed) {
            rbw_watch_begin(watch_host, watch_match_id(1), net_n);
            net_wait_say(NULL);
            fprintf(stderr, "[rbw] watching: the match's set-up from player 1's game after %.1f s\n", (now_ms() - t0) / 1000);
            online_mods_differ(watch_host, 1);   /* (its fight may look different here: said, and watched) */
            return 1;
        }
        if (host < 0 && !waits && now_ms() - t0 > ONLINE_WAIT_MS) break;
        net_wait_say("Waiting for the players' games...");
        Sleep(16);
    }
    net_wait_say(NULL);
    fprintf(stderr, "[rbw] nothing to watch from the players' games: the game's own netcode\n");
    online_forget("nothing to watch");
    online_up.why = RBM_NO_ANSWER;
    return 0;
}
static int online_setup_try(u64 st) {
    online_forget("a new match set-up");
    u8 mode = ld8(MELEE_INFO);
    u32 seen[8];
    int peers, room = 0;
    const char *what = mode == ARENA_MELEE ? "a Battle Arena match" : "an Online match";
    if (mode != ONLINE_MELEE && mode != ARENA_MELEE) {
        /* (a Local Wireless room's match: set up by both games from the room's own, as an Online one is; the same
         * rollback, the room's other game the peer) */
        peers = lw_room_others(seen, 8);
        if (!peers) { fprintf(stderr, "[rb] online: a match of melee mode %u (not an Online one, no Local Wireless room): played here alone\n", mode); return 0; }
        what = "a Local Wireless room's match"; room = 1;
    } else {
        /* (SSBU_RB_TEST_OLD_PEERS=<n>, tests: n other games sent to a moment ago, as after another match or a search) */
        const char *e = getenv("SSBU_RB_TEST_OLD_PEERS");
        for (int i = 0, k = e ? atoi(e) : 0; i < k && i < 6; i++) net_note_peer(0x0A0D4D01u + (u32)i);
        peers = net_recent_peers(seen, 8, 30000);
    }
    if (!readable(st, 0x460)) { online_up.why = RBM_PANEL; return 0; }
    int own = ld32(st + 0x78) == 0 && !ld8(st + 0x451) ? 0 : 1;   /* (player 1's panel is this game's own, or the network player's) */
    u32 key = 0;
    online_up.n = peers;
    for (int i = 0; i < peers; i++) { online_up.p[i].ip = seen[i]; online_up.p[i].heard = net_heard_ago(seen[i]); }
    int people = 0, players = online_count_on() ? online_places(st, &key, &people) : 0, may = rbm_may(room ? people : players, mode == ARENA_MELEE, room, online_up.p, peers, &online_up.players);
    if (!online_count_on()) { online_up.players = peers + 1; may = peers == 1 ? RBM_OK : RBM_PLAYERS; }
    online_up.say = (RblMatch){RBL_MATCH_WAITS, 0, online_up.players, own, key};
    {   char t[200]; size_t k = 0; t[0] = 0;
        for (int i = 0; i < peers; i++)
            k += online_up.p[i].heard > 1e11 ? (size_t)snprintf(t + k, sizeof t - k, "%snever", i ? ", " : "") : (size_t)snprintf(t + k, sizeof t - k, "%s%.1f", i ? ", " : "", online_up.p[i].heard / 1000);
        fprintf(stderr, "[rb] online: %s: %d players; %d addresses sent to in the last 30 s, last heard (s ago): %s\n", what, online_up.players, peers, peers ? t : "none");
    }
    if (!rb_movie_ready()) {
        online_up.why = RBM_MOVIE;
        fprintf(stderr, "[rb] online: Final Smash movies cannot follow the logic frame here (movie frames: NOT on): the game's own netcode plays this match\n");
        return 0;
    }
    if (!rt_ww_whole()) {
        online_up.why = RBM_MEMORY;
        fprintf(stderr, "[rb] online: some of the game's memory is not watched for writes ([mem] above): the game's own netcode plays this match\n");
        return 0;
    }
    {   const char *e = getenv("SSBU_RB_TEST_LEAVE"); if (e && *e == '1' && may == RBM_OK) may = RBM_PLAYERS; }   /* (tests: this game leaves the match, the other one hears it) */
    int others = 0;   /* (games in the arena that are not in this match, every one of which can stay out of it or watch it late) */
    if (may == RBM_WATCHER && rbw_on() && online_count_on() && key) {
        int mine;
        if (!ring_places(&mine)) mine = -1;
        ring_on = mine >= 0 && (ring_at[0] != 0 || ring_at[1] != 1);
        if (!ring_on && mine >= 0 && (mine == 0) != (own == 0)) mine = -1;   /* (it must agree with player 1's panel; a watcher's shows a network player's too) */
        others = 1;
        for (int i = 0; i < peers; i++) if (online_up.p[i].heard <= RBM_ARENA_MS && !rbw_can_said(seen[i], 30000)) others = 0;
        fprintf(stderr, "[rbw] %d other games in the arena; the fighters are at places %d and %d; this game is %s; %s\n", peers, ring_at[0] + 1, ring_at[1] + 1,
                mine == 0 ? "player 1" : mine == 1 ? "player 2" : mine > 1 ? "looking on" : "not known",
                mine < 0 ? "not known" : others ? "all of them know delayed watching" : "not all of them know delayed watching");
        if (mine < 0) others = ring_on = 0;
        if (mine > 1) {
            online_up.say.slot = mine;   /* (never a player's, should this game leave the match) */
            if (!online_watch(seen, peers, key)) return 0;
            goto agreed;
        }
        if (others) { may = RBM_OK; own = mine; online_up.say.slot = own; }
    } else if (may == RBM_OK && mode == ARENA_MELEE && rbw_on() && online_count_on() && key) {
        int mine;   /* (nobody else there, but the two are not the arena's first places: an older version can't play that with this one) */
        if (ring_places(&mine) && (ring_at[0] != 0 || ring_at[1] != 1)) {
            int known = 0;
            for (int i = 0; i < peers; i++) if (online_up.p[i].heard <= RBM_ARENA_MS) known = rbw_can_said(seen[i], 30000);
            fprintf(stderr, "[rbw] the two fighters are at the arena's places %d and %d; this game is player %d\n", ring_at[0] + 1, ring_at[1] + 1, mine + 1);
            if (known && (mine == 0 || mine == 1)) { ring_on = 1; own = mine; online_up.say.slot = own; }
            else may = RBM_PLAYERS;
        }
    }
    if (may != RBM_OK) {
        ring_on = 0;
        online_up.why = may;
        fprintf(stderr, "[rb] online: %s with %d other players' games%s: left to the game's own netcode (rollback plays 2)\n", what, online_up.players - 1,
                may == RBM_WATCHER ? " and others looking on" : "");
        return 0;
    }
    /* Which address: the only one; or, with others from before this match, the one that says it is in it (RblMatch: both games
     * say so while they set up), and after RBM_HOLD_MS without a word the one the game itself last heard. */
    int sure = 0, at;
    online_say(RBL_MATCH_WAITS); online_listen();
    at = rbm_pick(online_up.p, peers, own, key, &sure);
    if (!online_count_on()) at = 0;
    int held = peers > 1 && !sure;
    if (!online_take(own, seen[at])) {
        online_up.why = RBM_LINK;
        fprintf(stderr, "[rb] online: %s: the rollback link could not take this match's players (the link is %s): the game's own netcode plays it\n",
                what, rbl_relay ? "open" : "not open");
        return 0;
    }
    quit_errq_install();   /* (SSBU_QUIT_NOERR) */
    fprintf(stderr, "[rb] online: %s (melee mode %u): this game is player %d; waiting for the other game's rollback (up to %.0f s)\n",
            what, mode, own + 1, ONLINE_WAIT_MS / 1000);
    /* (#389 follow-up) The wait: ONLINE_WAIT_MS, and up to ONLINE_WAIT_MAX_MS while the other game's rollback is heard -
     * its HERE messages from before its own set-up (online_here), or its hellos - in the last ONLINE_HEARD_MS: a game that
     * reaches its set-up later (a slower loading, a stall) is waited for, a game with rollback off still is not. The
     * hellos go out every 16 ms either way (a lost one is sent again at once). */
    {   /* (SSBU_RB_TEST_SETUP_DELAY_MS=<ms>, tests: this game's set-up comes that much later - a slow loading - its HERE
         * going out meanwhile, as it would from a game still loading: the other game must wait for it) */
        const char *e = getenv("SSBU_RB_TEST_SETUP_DELAY_MS");
        if (e && atoi(e) > 0) {
            fprintf(stderr, "[rb] online: SSBU_RB_TEST_SETUP_DELAY_MS: this game's set-up held %d ms (HERE still sent)\n", atoi(e));
            double t1 = now_ms(), last = 0;
            while (now_ms() - t1 < atoi(e)) {
                if (now_ms() - last >= 250.0) { rbl_relay_here(seen[at], RBN_VERSION); last = now_ms(); }
                Sleep(16);
            }
        }
    }
    rbl_relay_mods(seen[at], mod_play_own());
    rbl_relay_here(seen[at], RBN_VERSION);   /* (also sets the version the peer's HEREs are checked against) */
    double t0 = now_ms(), extended = 0, said_at = 0;
    for (;;) {
        if (!held) net_hello(1);
        if (hs_agreed) break;
        if (online_count_on() && now_ms() - said_at >= 100) {
            said_at = now_ms();
            online_say(RBL_MATCH_WAITS); online_listen();
            rbl_relay_mods(seen[at], mod_play_own());
            if ((online_up.why = rbm_refused(online_up.p, peers, own, key)) != 0) break;
            int now_sure = 0, k = rbm_pick(online_up.p, peers, own, key, &now_sure);
            if (!sure && (now_sure || (held && !others && said_at - t0 >= RBM_HOLD_MS))) {
                if (k != at) {
                    int ring = ring_on;
                    online_forget("another of the addresses is the other player's");
                    ring_on = ring;   /* (the same two fighters, only the address is another) */
                    if (!online_take(own, seen[k])) { online_up.why = RBM_LINK; break; }
                    at = k;
                }
                if (peers > 1) fprintf(stderr, "[rb] online: the other player's game is address %d of %d (%s), after %.1f s\n", at + 1, peers,
                                       now_sure ? "it says so itself" : "none has said so: the last one heard", (said_at - t0) / 1000);
                sure = now_sure; held = 0;
            }
        }
        double waited = now_ms() - t0, heard = rbl_relay_heard_ago(seen[at]);
        if (waited >= ONLINE_WAIT_MS) {
            if (heard > ONLINE_HEARD_MS || waited >= ONLINE_WAIT_MAX_MS) break;
            if (!extended) {
                extended = waited;
                fprintf(stderr, "[rb] online: no agreement in %.0f s, but the other game's rollback was heard %.1f s ago: waiting on (up to %.0f s)\n",
                        waited / 1000, heard / 1000, ONLINE_WAIT_MAX_MS / 1000);
            }
        }
        {   /* (a line every 5 s: what is heard) */
            static double said;
            if (waited - said >= 5000 || waited < said) {
                said = waited;
                if (waited >= 4999) fprintf(stderr, "[rb] online: waiting %.0f s: the other game last heard %s\n", waited / 1000,
                                            heard > 1e11 ? "never" : heard < 1000 ? "under a second ago" : "seconds ago");
            }
        }
        net_wait_say("Connecting rollback...");
        Sleep(16);
    }
    net_wait_say(NULL);
    if (online_mods_differ(seen[at], mode == ARENA_MELEE)) {
        online_forget("the two games' mods differ");
        online_up.why = 0;   /* (not left to the game's own netcode: stopped) */
        return 0;
    }
    if (!hs_agreed && online_up.why) {
        fprintf(stderr, "[rb] online: the other player's game leaves this match to the game's own netcode (%s), said after %.1f s: so does this one\n",
                rbm_word(online_up.why), (now_ms() - t0) / 1000);
        online_forget("no rollback on the other side");
        return 0;
    }
    if (!hs_agreed) {
        double heard = rbl_relay_heard_ago(seen[at]);
        online_up.why = heard > 1e11 ? RBM_NO_ANSWER : RBM_NO_AGREEMENT;
        fprintf(stderr, "[rb] online: no answer from the other game's rollback in %.0f s (%s): the game's own netcode plays this match\n",
                (now_ms() - t0) / 1000, heard > 1e11 ? "nothing heard from it: rollback off there, or another build" : "heard, but no agreement");
        int theirs = rbl_relay_other_version(seen[at]);   /* (a room without this project's relay lets every version in) */
        if (theirs) {
            online_up.why = RBM_VERSION;
            fprintf(stderr, "[rb] online: the other game's rollback speaks version %d, this one %d: no rollback between them\n", theirs, RBN_VERSION);
            menu_toast_for(theirs < RBN_VERSION ? "No rollback: the other player must update OpenSmash" : "No rollback: update OpenSmash, yours is older", 15000);
        }
        online_forget("no rollback on the other side");
        return 0;
    }
    for (int k = 0; k < 5; k++) { net_hello_send(); Sleep(20); }   /* (the other's answer, again) */
    if (own == 0 && key && mode == ARENA_MELEE) {   /* (delayed spectating: from now on a watcher that asks is answered) */
        RbnHello h = {0, RBN_VERSION, 1, net_delay + 1, hs_seed};
        u8 out[RBN_HELLO_BYTES];
        h.players = net_n; h.delay_how = net_delay_how;
        rbw_host_open(key);
        if (rbn_hello_build(out, sizeof out, &h)) rbw_host_blob(0, out, RBN_HELLO_BYTES);
    }
    fprintf(stderr, "[rb] online: agreed after %.1f s (input delay %d): %s is played with rollback, both players local on both games (the set-up's melee mode %u)\n",
            (now_ms() - t0) / 1000, net_delay, what, mode);
agreed:
    online_agreed_ms = now_ms();
    memcpy(online_hdr, P(u8, MELEE_INFO), ONLINE_HDR);
    online_hdr_rb_have = 0;   /* (taken once rollback's set-up is done: record_before) */
    memset(online_rec_have, 0, sizeof online_rec_have);
    ring_back = 0;
    /* (Quickplay and Battle Arenas: the melee mode stays the game's, 14 or 20: the scene loads as an Online match - its
     * results, the GSP and the next search run as without rollback, and so do its rules for the players, as the kick for
     * too many self-destructs. Only the players are local ones here. SSBU_RB_ONLINE_MODE=<n>, research: the fight set up
     * with melee mode n instead; 0, a local melee, plays alike but ends on a local results screen the Online scene never
     * leaves. A Local Wireless room's match: below) */
    online_match = 1; online_lw = mode != ONLINE_MELEE && mode != ARENA_MELEE;
    /* (#181: a Local Wireless room's fight is set up as a local melee, mode 0. With the room's own mode, 1, two games with
     * the same pads split on a fighter that had just used the C-stick: two games on one PC in a room, both players bots,
     * player 1's SSBU_RB_NET_BOT_CSTICK, SSBU_NET_SIM=70,0,5: DESYNC at logic frame 381 of the first match (player 1 in
     * status 0x36, x speed 0.0100 on one game, 0.1432 on the other, the pads of frames 362-381 identical); with mode 0,
     * three matches, 0 of 924, 1862 and 2107 hashes different, 250-1164 rollbacks a game a match in those three, up to 11
     * frames deep. The room's results already run on rollback's set-up as a local melee's (#180), and the room's
     * character select builds the match block anew: every set-up after a mode-0 fight in these runs logged melee mode 1
     * again (nothing here puts it back: online_restore leaves a room's match as it is). Only byte 0 is written; whether
     * a local melee's byte 1 differs from a room's was not checked. SSBU_RB_ONLINE_MODE=1: the room's own mode, as
     * before.
     * The cause, found later (2026-11-17): with the room's mode the pad frame controller (main+0x52c50f0) is in its
     * online mode (+0x8 = 1), and the fight read each player's pads from the game's own lockstep queues, filled by the
     * Online step from what the other game's step sent over Pia, not from rollback's pads (a local melee's controller
     * is in its local mode, so mode 0 never had it). hle_online_delay.c (online_pads_local, the step left out) has put
     * that controller in its local mode during any rollback Online match since 99f74818; with it, the room's own mode
     * stays in sync too (bot pairs as above, 2 matches, 1424/1303 and 2063/1962 hashes compared, 0 DIFFERENT), and
     * with the old path back (SSBU_RB_FC_LOCAL=0 SSBU_RB_STEP_RUN=1) the same pair split at logic frame 1614. Mode 0
     * stays the default: the room's results already run as a local melee's.) */
    {   const char *e = getenv("SSBU_RB_ONLINE_MODE");
        if (e && *e) st8(MELEE_INFO, (u8)atoi(e));
        else if (online_lw) st8(MELEE_INFO, LOCAL_MELEE);
    }
    return 1;
}
/* (ring_on) The fighters' numbers, which the game gives as every record is built: by the ARENA'S members (ARENA_FIGHTERS, a bit for
 * each one in this match), so a record moved to another place loses its fighter or gets none. The game's own numbers are kept for
 * after the fight, by place; the fight's are the records' own order. */
#define ARENA_FIGHTERS 0x7105314494ull
static int ring_number[RBM_PLACES];
/* signature: 16 words, sha256 6d4738a989111ec5 */
HLE_WRAP(7101789230) {
    u8 kind[RBM_PLACES];
    int on = ring_on && online_match;
    for (int k = 0; on && k < RBM_PLACES; k++) kind[k] = ld8(MELEE_INFO + ONLINE_HDR + (u64)k * ONLINE_REC + 0xa);
    f_7101789230_orig(c);
    if (!on) return;
    for (int k = 0; k < RBM_PLACES; k++) {
        u64 rec = MELEE_INFO + ONLINE_HDR + (u64)k * ONLINE_REC;
        ring_number[k] = (int)ld32(rec + RBM_REC_FIGHTER);
        st8(rec + 0xa, k < 2 ? kind[k] : 2);
        st32(rec + RBM_REC_FIGHTER, k < 2 ? (u32)k : ~0u);
        st32(rec + 0x10, (u32)k + 1);
    }
    fprintf(stderr, "[rb] online: the fighters numbered 1 and 2; the game's own numbers by place: %d %d %d %d (in the match: %#x)\n",
            ring_number[0], ring_number[1], ring_number[2], ring_number[3], ld32(ARENA_FIGHTERS));
}
/* (ring_on) The VS screen makes an entry (0xd8 bytes, + 0xf0 to + 0xf8 of its x0) for every place of the game's table that fights, with
 * the name and the fighter from there, then takes the player's number and side from the record of the same index: with the fighters at
 * places 2 and 3 that was the wrong player's record and an empty one, and a side stayed empty. The entries' places are the records'
 * numbers while it builds, and the arena's again after. */
/* signature: 16 words, sha256 0a5c29ab03201f21 */
HLE_WRAP(7101ee9990) {
    u64 vs = c->x[0], at[RBM_PLACES]; u32 was[RBM_PLACES]; int n = 0;
    if (ring_on && online_match && readable(vs, 0x100)) {
        u64 e = ld64(vs + 0xf0), end = ld64(vs + 0xf8);
        for (; e < end && n < RBM_PLACES && readable(e, 0xd8); e += 0xd8, n++) {
            at[n] = e; was[n] = ld32(e);
            for (int k = 0; k < RBM_PLACES; k++) if ((u32)ring_at[k] == was[n]) { st32(e, (u32)k); break; }
        }
    }
    f_7101ee9990_orig(c);
    for (int i = 0; i < n; i++) st32(at[i], was[i]);
}
static u64 record_caller;
void f_71017880c0_orig(Cpu *c);   /* (the record builder itself: hle_each_frame.c's wrap) */
/* (ring_on) The game's own record of place idx, from the panel as the game filled it, kept for after the fight; then the panel of the
 * player that fights as idx. In this order: the builder leaves marks of its own by the index, and the last one built must be the fight's. */
static void ring_record(Cpu *c, int idx) {
    static u8 was[ONLINE_REC];
    static Cpu keep;
    u64 st = c->x[0], rec = c->x[3];
    if (!rec || !readable(rec, ONLINE_REC)) return;
    memcpy(was, P(u8, rec), ONLINE_REC);
    keep = *c;
    f_71017880c0_orig(c);
    *c = keep;
    memcpy(online_rec[idx], P(u8, rec), ONLINE_REC); online_rec_have[idx] = 1;
    memcpy(G2W(rec, ONLINE_REC), was, ONLINE_REC);
    ring_panel(c, st, ring_at[idx]);
}
/* (FRAME_HOOK_RECORD's after, SSBU_RB_LOG: the record as built and the match block's melee mode) */
static void record_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    u64 rec = args[3];
    int idx = (int)args[1];
    if (net_online && online_match && net_armed && idx >= 0 && idx < net_n && !ring_on && rec && readable(rec, ONLINE_REC) && readable(args[0], 0x460)) {
        /* (the game's own record of this player, for after the fight: built again from the panel as the game left it) */
        static u8 conv_rec[ONLINE_REC], conv_panel[0x460];
        static Cpu keep;
        memcpy(conv_rec, P(u8, rec), ONLINE_REC);
        memcpy(conv_panel, P(u8, args[0]), 0x460);
        memcpy(G2W(args[0], 0x460), online_panel[idx], 0x460);
        keep = *c;
        for (int k = 0; k < 8; k++) c->x[k] = args[k];
        f_71017880c0_orig(c);
        *c = keep;
        memcpy(online_rec[idx], P(u8, rec), ONLINE_REC); online_rec_have[idx] = 1;
        memcpy(G2W(rec, ONLINE_REC), conv_rec, ONLINE_REC);
        memcpy(G2W(args[0], 0x460), conv_panel, 0x460);
    }
    if (!rb_log) return;
    fprintf(stderr, "[rb] record %d built (caller %#llx): melee mode %u, record at %#llx\n", (int)args[1],
            (unsigned long long)record_caller, ld8(MELEE_INFO), (unsigned long long)rec);
    if (rec && readable(rec, 0x100))
        for (u32 o = 0; o < 0x100; o += 0x40) {
            char t[200]; size_t n = 0;
            for (u32 k = 0; k < 0x40; k += 4) n += snprintf(t + n, sizeof t - n, " %08x", ld32(rec + o + k));
            fprintf(stderr, "[rb] record %d +%03x:%s\n", (int)args[1], o, t);
        }
}
/* (FRAME_HOOK_RECORD's before: the game's builder runs next, on the panel as left here) */
void watchdog_note(const char *what);   /* (debug_watchdog.c: named in a freeze report; NULL clears) */
static void record_before_steps(Cpu *c);
/* (0.6.2) The freeze after an online match's results (crash review 15/12, family G4: 15 of 23 reports with the game's thread
 * in main+0x178e200, the match set-up, which calls the record builder, then in a wait of the runtime's): each step of this
 * hook named for the watchdog, so a freeze report says which one waits. */
static void record_before(Cpu *c, const u64 args[8], void *ctx) {
    (void)args; (void)ctx;
    watchdog_note("rollback: the record builder's hook (record_before)");
    record_before_steps(c);
    watchdog_note(NULL);
}
static void record_before_steps(Cpu *c) {
    int idx = (int)c->x[1];
    u64 st = c->x[0];
    record_caller = c->x[30];
    if (idx > 0 && idx < RBM_PLACES && ring_on && online_match && net_armed && record_caller == MATCH_SETUP_CALLER) ring_record(c, idx);
    ms_record(idx, st, c->x[30]);   /* (mastery: a match's set-up, and this game's own player as the game built the panel) */
    if (rb_log && readable(st, 0x460))
        fprintf(stderr, "[rb] record %d: panel type %u, slot %d, ui_chara %016llx, colour %u, +0x450 %02x %02x\n", idx, ld32(st + 0x78),
                (int)ld32(st + 0x210), (unsigned long long)ld64(st + 0x88), ld8(st + 0x90), ld8(st + 0x450), ld8(st + 0x451));
    if (idx == 0) {   /* (research, 10-31: the controls screen builds records too; who calls, to tell a match's set-up apart) */
        char chain[160]; int k = snprintf(chain, sizeof chain, "%#llx", (unsigned long long)c->x[30]);
        u64 fp = c->x[29];
        for (int d = 0; d < 5 && fp && readable(fp, 16) && k < (int)sizeof chain - 20; d++) {
            k += snprintf(chain + k, sizeof chain - k, " %#llx", (unsigned long long)ld64(fp + 8));
            fp = ld64(fp);
        }
        fprintf(stderr, "[rb] record build: player 1's, called from %s\n", chain);
        if (c->x[30] == MATCH_SETUP_CALLER) { void ra_set_up(void); watchdog_note("rollback: record_before -> ra_set_up"); ra_set_up(); }   /* (run-ahead: its first save's copy in the loading) */
        if (net_mode == 2) {
            if (sd_holding && c->x[30] == MATCH_SETUP_CALLER) sd_hold_end("a new match is set up");
            if (c->x[30] == MATCH_SETUP_CALLER && (!net_online || net_match_on())) { void gfx_match_setup(void), game_fight_next(void); game_fight_next(); gfx_match_setup(); }   /* (gpu_vk.c: the shader threads stop now) */
            net_armed = c->x[30] == MATCH_SETUP_CALLER; net_armed_at = S.fights;
            watchdog_note("rollback: record_before -> online_setup (the other game's rollback, up to 15-45 s)");
            if (net_online) net_armed = net_armed && online_setup(st);   /* (Online mode: only its own matches, agreed) */
            if (net_armed && online_match && ring_on) { ring_record(c, 0); ms_record(0, st, c->x[30]); }
            if (!net_armed) { void gfx_match_refused(void); gfx_match_refused(); }   /* (gpu_vk.c: a match that may never load) */
            watchdog_note("rollback: record_before (after online_setup)");
            if (net_armed && fight_flag()) { net_leftover = 1; fprintf(stderr, "[rb] net mode: the controls screen's fight flag is still set: the fight starts once the game sets it anew\n"); }
            if (!net_armed) fprintf(stderr, "[rb] net mode: not a match's set-up (another screen builds records: controls?): no wait, played here alone\n");
        }
    }
    if (net_mode == 2 && idx == 0 && net_armed) {   /* (HDR's custom modes, off in a relay room's match too: known as one only now) */
        void web_modes_online(Cpu *c);   /* (hle_applet.c, whose own hook has the other networked matches) */
        web_modes_online(c);
    }
    if (net_mode == 2 && idx == 0 && net_armed) {
        fprintf(stderr, "[rb] net mode: player 1's record is built (a match set-up): the %d players hold nothing until the fight\n", net_n);
        InterlockedExchange64(&own_reads, 0); InterlockedExchange64(&own_live, 0); own_first = 0;   /* (this match's own input counted anew) */
        tag_restore("a new set-up");
        memset(tag_given, 0, sizeof tag_given);
        watchdog_note("rollback: record_before -> net_hello_wait (the seed, up to 10 min)");
        net_hello_wait();
        watchdog_note("rollback: record_before -> net_seed_global");
        net_seed_global("match set-up");
        watchdog_note("rollback: record_before -> net_rules_setup (the host's rules, up to 10 min)");
        net_rules_setup(st);   /* (streamlining 2: the host's rules on every game) */
        watchdog_note("rollback: record_before (after the rules)");
        if (online_match) { memcpy(online_hdr_rb, P(u8, MELEE_INFO), ONLINE_HDR); online_hdr_rb_have = 1; }   /* (online_restore) */
        net_countdown = 1;
        net_pre_reset();       /* (the GO! freeze: a new set-up's loading watched again) */
        { extern void (*gfx_wait_hook)(void); gfx_wait_hook = net_load_keepalive; }   /* (round 4: heard through the match's shader wait) */
        if (net_results) { InterlockedExchange(&net_results, 0); fprintf(stderr, "[rb] results: a new match set up: A and B no longer passed\n"); }
    }
    if (net_mode == 2 && idx == 0) net_panel0 = st;   /* (the results' research: character select's panel, watched after the fight) */
    if (net_mode == 2 && net_armed && idx >= 0 && idx < net_n && readable(st, 0x460)) {
        /* (the panel state, read off the PR's runs: + 0x78 type (0 human), + 0x88 ui_chara, + 0x90 colour,
         * + 0x210 the controller slot, + 0x450 "human with a name tag") */
        u32 cur = ld32(SEL_CUR);
        u64 sel = SEL_BASE + 0x20ull * (cur < 3 ? cur : 0);
        u32 type = ld32(st + 0x78), slot = ld32(st + 0x210);
        fprintf(stderr, "[rb] handshake: panel %d as the select screen left it: type %u (0 human, 1 CPU, 3 none), controller slot %d, ui_chara %016llx, colour %d\n",
                idx + 1, type, (int)slot, (unsigned long long)ld64(st + 0x88), ld8(st + 0x90));
        panel_dump("left", idx, st);
        if (idx == 0) {
            ch_have_mine = 0;   /* (a new set-up: this game's own choice read again) */
            memset(&su_peer, 0, sizeof su_peer); su_colours[0] = 0;
            if (!net_online && su_test_hazards() >= 0) st8(SEL_HAZ, (u8)su_test_hazards());
            su_own = setup_here(sel);
            for (int k = 0; k < 0x20; k++) su_entry[k] = ld8(sel + (u64)k);
        }
        int kept = net_online || su_test_hazards() >= 0;   /* (the stage as this game has it, not as player 1's game says) */
        if (net_local != 0 && rules_have) { st8(st + 5, rules_blob[RULES_TOTAL - 2]); st8(st + 0xa, rules_blob[RULES_TOTAL - 1]); }   /* (the host's rule kind and stocks) */
        /* This game's own player is the human panel its own controller joined (controller slot = this game's
         * player, as controllers_rollback_p<n>.ini puts it), at whichever index: the other slot may be a CPU,
         * added first or after (no keyboard stand-in needed). Its choice goes to the peer. */
        /* (v0.9.3) on a joiner any human panel is its own player - the others never join its select screen. One its
         * controller joined on another slot (as player 1, before the host's game was up and gave it its number) is held
         * as a spare: its choice if no panel on its own slot comes by its own panel (it may join again once numbered) */
        static RbnChoice ch_spare; static int ch_have_spare;
        if (idx == 0) ch_have_spare = 0;
        if (net_online) memcpy(online_panel[idx], P(u8, st), 0x460);   /* (as the game left it: record_after builds its own record too) */
        if (net_online) {   /* (an Online match: this game's own panel is the one not a network player's; it plays on its number's slot) */
            if (idx == net_local && online_own_pad < 0) {
                if (type == 0 && !ld8(st + 0x451) && slot < 8) {   /* (PAD_SLOTS) */
                    online_own_pad = (int)slot;   /* (before hid_slot_is_gc below: the pad's own style goes to the peer) */
                    fprintf(stderr, "[rb] online: this game's player %d picked with this PC's controller slot %u: it plays the match with it\n",
                            net_local + 1, slot + 1);
                } else fprintf(stderr, "[rb] online: this game's player %d: its panel (type %u, network %u, controller slot %d) names no "
                               "controller slot here: it plays with slot 1\n", net_local + 1, type, ld8(st + 0x451), (int)slot);
            }
            slot = type == 0 && !ld8(st + 0x451) ? (u32)net_local : (u32)idx;
            st32(st + 0x210, slot); st8(st + 0x451, 0);
        }
        int exact = type == 0 && slot == (u32)net_local, spare = !exact && type == 0 && net_local > 0 && !ch_have_spare && !net_online;
        if (!ch_have_mine && (exact || spare)) {
            memset(&ch_mine, 0, sizeof ch_mine);
            ch_mine.player = net_local; ch_mine.chara = ld64(st + 0x88); ch_mine.colour = ld8(st + 0x90);
            tag_mine(st);
            ch_mine.gc = hid_slot_is_gc((u32)net_local);
            if (ch_mine.gc) fprintf(stderr, "[rb] handshake: this game's player plays a GameCube controller: its slot is one on every PC\n");
            if (kept) {   /* (each keeps its own stage: every game says it, to compare) */
                ch_mine.has_stage = 1; ch_mine.hazards = su_own.hazards;
                memcpy(ch_mine.stage, su_entry, sizeof su_entry);
            } else if (net_local == 0) {   /* (player 1's game says the stage) */
                ch_mine.has_stage = 1; ch_mine.hazards = ld8(SEL_HAZ);
                for (int k = 0; k < 0x20; k++) ch_mine.stage[k] = ld8(sel + (u64)k);
            }
            if (spare) {
                ch_spare = ch_mine; ch_have_spare = 1; memset(&ch_mine, 0, sizeof ch_mine);
                fprintf(stderr, "[rb] handshake: this game's player picked on panel %d with controller slot %d, not %d: its choice unless its own slot's panel comes\n",
                        idx + 1, (int)slot, net_local);
            } else {
                ch_have_mine = 1;
                fprintf(stderr, "[rb] handshake: this game's player %d (panel %d): ui_chara %016llx, colour %d%s (stage entry %u: %016llx, hazards %d)\n", net_local + 1, idx + 1,
                        (unsigned long long)ch_mine.chara, ch_mine.colour, net_local == 0 ? ", sent with the stage" : "", cur, (unsigned long long)ld64(sel), ld8(SEL_HAZ));
                for (int k = 0; k < 3; k++) { net_choice_send(0); Sleep(5); }
            }
        }
        if (idx == net_local && !ch_have_mine && ch_have_spare) {
            ch_mine = ch_spare; ch_have_mine = 1;
            fprintf(stderr, "[rb] handshake: this game's player %d: the choice it made on another panel (ui_chara %016llx, colour %d)\n",
                    net_local + 1, (unsigned long long)ch_mine.chara, ch_mine.colour);
            for (int k = 0; k < 3; k++) { net_choice_send(0); Sleep(5); }
        }
        if (idx == net_local) {   /* this game's own player's slot: its own choice */
            if (ch_have_mine && net_online) {   /* (an Online match: the game server's set-up is the same on both: kept) */
            } else if (ch_have_mine) {
                st64(st + 0x88, ch_mine.chara); st8(st + 0x90, (u8)ch_mine.colour);
            } else fprintf(stderr, "[rb] handshake: player %d's own controller hasn't joined before this panel: join with your own controller FIRST (this match will not be the agreed one)\n", idx + 1);
        } else {   /* the other player: its game's choice, waited for */
            if (!ch_have_peer[idx]) {
                fprintf(stderr, "[rb] handshake: waiting for player %d's choice from its game\n", idx + 1);
                watchdog_note("rollback: record_before -> the other player's choice (up to 10 min)");
                double t0 = now_ms();
                while (!ch_have_peer[idx] && now_ms() - t0 < 600000) { net_hello(1); net_choice_send(1); net_wait_say("Waiting for the others to pick their fighters..."); Sleep(16); }   /* (ours asks for theirs) */
                net_wait_say(NULL);
            }
            if (ch_have_peer[idx]) setup_heard(idx, &ch_peer[idx], st, kept);
            if (ch_have_peer[idx] && net_online) {   /* (an Online match: both games have the same players, colours and stage) */
                if (ch_peer[idx].chara != ld64(st + 0x88))
                    fprintf(stderr, "[rb] online: player %d's fighter differs between the games (%016llx here, %016llx there)\n", idx + 1,
                            (unsigned long long)ld64(st + 0x88), (unsigned long long)ch_peer[idx].chara);
            } else if (ch_have_peer[idx]) {
                const RbnChoice *pc = &ch_peer[idx];
                u64 was = ld64(st + 0x88);
                st64(st + 0x88, pc->chara); st8(st + 0x90, (u8)pc->colour);
                if (pc->has_stage && !kept) {
                    for (int k = 0; k < 0x20; k++) st8(sel + (u64)k, pc->stage[k]);
                    st8(SEL_HAZ, (u8)pc->hazards);
                }
                fprintf(stderr, "[rb] handshake: player %d set from its game's choice (ui_chara %016llx, was %016llx; colour %d)%s\n", idx + 1,
                        (unsigned long long)pc->chara, (unsigned long long)was, pc->colour, pc->has_stage && !kept ? "; the stage too" : "");
            } else fprintf(stderr, "[rb] handshake: no choice from the other game after 10 min: player %d as this game has it\n", idx + 1);
        }
        /* every game builds the same players: human, each on its own controller slot (whatever joined the panel
         * first), each with its own game's name tag (a tag brings its own controls): this game's from its list, the
         * others' put in a free slot here (version 10; before, no tag for anyone) */
        if (!tag_given[idx]) {
            if (idx == net_local) tag_given[idx] = ch_have_mine && ch_mine.has_tag ? tag_mine_slot : 0;
            else if (ch_have_peer[idx] && ch_peer[idx].has_tag) tag_given[idx] = tag_place(ch_peer[idx].tag, idx);
        }
        /* (+ 0x450: 1 for a human's panel, 0 for a CPU's - tag research, 10-31; the PR's 0 for everyone left every
         * player on the default controls, the tag's own never applied: R jumped nowhere, gc1) */
        if (!kept) su_own = setup_here(sel);   /* (the stage player 1's game said, written above) */
        st32(st + 0x78, 0); st32(st + 0x210, (u32)idx); st8(st + 0x450, 1);
        st8(st + 0x454, 0); st8(st + 0x455, 0); st32(st + 0x214, tag_given[idx]);
        panel_dump("built", idx, st);
    }
}

/* FUN 0x7103549720: kicks the task workers (see the top of this file). */
/* (hle_rb_wraps.c's wrap of it calls this. Never inlined: the frame below is this function's own,
 * the same every frame, reached through the same calls.) */
__attribute__((noinline)) void rb_job_kick(Cpu *c, GuestFn *orig) {
    if (!rb_on) { orig(c); return; }
    u64 lr = c->x[30];
    if (!kick_skipped(lr)) orig(c);
    if (rb_on && lr == SAFE_POINT) {
        uintptr_t frame = (uintptr_t)__builtin_frame_address(0);
        rb_main_kthread = c->thread;
        {   /* the frame now ending: safe point -> poll -> frame end -> frame end's return -> here */
            double now = now_ms();
            if (rb_fast > 0 && fp_out && seg_poll > fp_out && seg_fe_in > seg_poll && seg_fe_out >= seg_fe_in) {
                seg_sum[0] += seg_poll - fp_out; seg_sum[1] += seg_fe_in - seg_poll;
                seg_sum[2] += seg_fe_out - seg_fe_in; seg_sum[3] += now - seg_fe_out; seg_n++;
            }
            seg_poll = 0;
        }
        fp_in = now_ms(); fp_fast = rb_fast > 0 ? (rb_fast > 1 ? 1 : 2) : 0; fp_loaded = 0;
        double game = fp_out ? fp_in - fp_out : 0;
        safe_point(c, frame);
        double census = fp_census_last;
        /* (net mode: from a match set-up, the entrance and countdown too: on real time there, the two PCs
         * began the fight with the fighters at different points of their entrances (twopc2-5)) */
        if (clock_on) rb_clock_frame(S.in_fight || (net_countdown && net_early_on()), rt_now_ns());
        savestates(c, frame);
        /* (after a load this runs in the save's frame: the statics, not the locals of then, are now's) */
        double out = now_ms();
        if (fp_fast && !fp_loaded) {
            int k = fp_fast - 1;
            fp_n[k]++;
            fp_sum[k][0] += game; fp_sum[k][1] += census;
            fp_sum[k][2] += rb_save_ms[0]; fp_sum[k][3] += rb_save_ms[1]; fp_sum[k][4] += rb_save_ms[2] - rb_save_ms[0] - rb_save_ms[1];
            fp_sum[k][5] += out - fp_in - census - rb_save_ms[2] - fp_hash_last;
            fp_sum[k][6] += fp_hash_last;
        }
        fp_out = out;
    }
}

/* ---- Run-ahead (local play) ------------------------------------------------------------------
 * SSBU_RUNAHEAD=<n> (0-3), or display.ini's runahead (the settings menu's Display page: off, 1, 2):
 * in a fight, each frame shown runs n frames ahead of the game's own pipeline (runahead.h has the
 * schedule): a real frame hidden, a save, n - 1 frames predicted on the controls held now, the frame
 * shown, a load back to the save. 1 predicts nothing (the picture shown is the real logic frame's, one
 * frame sooner); 2 shows one logic frame ahead. Only in fights (the fighter manager's ready-go flag, as
 * ssbu-recomp's ra_fight_on), never with the net mode, the ring, the replay check, the save benchmark
 * or the auto test (they own the savestates); every pad is read live then (no tape). The hidden frames
 * run as a catch-up's (rb_fast: not shown, not paced; with rb_fast 1, so no presentation work is left
 * out: the camera and the HUD go on in the real frames); the sound queued in the frames thrown away
 * is mixed over after the load (ipc_audio.c's splice, SSBU_RB_AUDIO_SPLICE). A load refused leaves the predicted
 * frames as the real ones (counted); a save refused makes that frame a normal one.
 * SSBU_RA_TRACE=<file> (tests, with or without run-ahead): per fight safe point, "R <logic frame> <fight
 * hash> <player 1's status> <motion>" for a real state, "S <frame shown> <logic frame> <hash> <status>
 * <motion>" for the state the next frame shown draws, and "P <frame shown> <logic frame> <buttons>"
 * when player 1's buttons change (tools/runahead_trace.py reads them: the delay from a press to its
 * picture, and the real frames against a run without run-ahead). Its fight hash costs some 5 ms.
 * The "[rb] run-ahead" lines, every 10 s of frames shown, time each part; SSBU_RA_STATS=1 times the frames shown
 * without run-ahead too. At normal speed a fight whose frames shown come more than 18.5 ms apart for 2 s goes on
 * without run-ahead (SSBU_RA_KEEP=1: kept on). */
static RaSched ra;
static FILE *ra_tf;
static long long ra_shown, ra_seg_host;   /* frames shown in fights; the frame shown the segment running now belongs to */
static double ra_t_start, ra_t_save0, ra_t_save1, ra_t_load0;
static double ra_ms[5], ra_ms_max[5]; static long long ra_ms_n;   /* real frame, save, the frames after, load; [4] the time between frames shown */
static double ra_shown_t; static long long ra_gaps, ra_gaps_late;
static int ra_slow;   /* (this fight: too slow with run-ahead, off) */
static long long ra_ended_ahead;
static long long ra_unshown; static double ra_show_wait_ms;   /* (loads with the frame shown's picture still queued; time waited for it) */
static u64 ra_last_buttons = ~0ull;

static int ra_frames(void) {
    static int env = -2;
    if (env == -2) { const char *e = getenv("SSBU_RUNAHEAD"); env = e && *e ? atoi(e) : -1; }
    int display_runahead(void);
    int n = env >= 0 ? env : display_runahead();
    return n < 0 ? 0 : n > 3 ? 3 : n;
}
int rb_ra_predicting(void) { return rb_on && ra_predicting(&ra); }

static void ra_trace(Cpu *c, char kind, u32 key) {
    if (!ra_tf) return;
    static FFrame f;
    static long long at = -1;
    if (at != S.points) { fight_frame(c, &f); at = S.points; }   /* (R and S of one safe point: one hash) */
    int i = 0;
    while (i < (int)f.n && f.f[i].entry != 0) i++;
    if (i == (int)f.n) i = 0;
    int st = f.n ? f.f[i].st : -1;
    u64 mot = f.n ? f.f[i].mot : 0;
    if (kind == 'S') fprintf(ra_tf, "S %lld %u %016llx %d %llx\n", ra_shown, key, (unsigned long long)f.h, st, (unsigned long long)mot);
    else fprintf(ra_tf, "R %u %016llx %d %llx\n", key, (unsigned long long)f.h, st, (unsigned long long)mot);
}
/* (rb_pad: player 1's reads, live; only the real frames' count) */
void ra_pad_read(u32 id, u64 buttons) {
    if (!ra_tf || id != 0 || ra_predicting(&ra) || buttons == ra_last_buttons) return;
    ra_last_buttons = buttons;
    fprintf(ra_tf, "P %lld %u %llx\n", ra_seg_host, ld32(LOGIC_FRAME), (unsigned long long)buttons);
}

static long long ra_jobs_waits, ra_jobs_late;
static double ra_jobs_wait_ms, ra_jobs_wait_max;   /* (run-ahead's saves and the task workers' jobs: below) */
static void ra_report(const char *why);
/* the next segment hidden or shown */
static void ra_next(Cpu *c, u32 key, int hide) {
    extern volatile int gpu_hide_fast;
    static int draw_hidden = -1;
    if (draw_hidden < 0) { const char *e = getenv("SSBU_RA_DRAW_HIDDEN"); draw_hidden = e && *e == '1'; }
    gpu_hide_fast = hide && !draw_hidden;
    InterlockedExchange(&rb_fast, hide ? 1 : 0);
    ra_seg_host = ra_shown;
    if (!hide) {
        ra_trace(c, 'S', key); ra_shown++;
        double t = now_ms();
        if (ra_shown_t && (ra.phase != RA_IDLE || !ra.n)) { double g = t - ra_shown_t; ra_ms[4] += g; if (g > ra_ms_max[4]) ra_ms_max[4] = g; ra_gaps++; ra_gaps_late += g > 20; }
        ra_shown_t = t;
        /* (too slow for 60 frames a second: run-ahead off for the rest of this fight, rather than the game at half speed.
         * At normal speed only; SSBU_RA_KEEP=1 keeps it on, to measure) */
        static int keep = -1; static double win_t0; static long long win_n;
        if (keep < 0) { const char *e = getenv("SSBU_RA_KEEP"); double display_speed(void); keep = (e && *e == '1') || display_speed() != 1; }
        if (!keep && ra.phase != RA_IDLE && !ra_slow) {
            if (!win_n++) win_t0 = t;
            else if (win_n > 120) {
                double mean = (t - win_t0) / (double)(win_n - 1);
                if (mean > 18.5) {
                    ra_slow = 1;
                    fprintf(stderr, "[rb] run-ahead: a frame shown every %.1f ms over the last 2 s, too slow for 60 a second: off for the rest of this fight\n", mean);
                }
                win_n = 0;
            }
        }
        if (ra_gaps && ra_gaps % 600 == 0) ra_report("10 s");
    }
}

extern double rb_load_parts[6]; extern long long rb_load_count;   /* (hle_rb_state.c) */
extern long long rb_save_away_waits, rb_save_away_refused;
static void ra_report(const char *why) {
    if (!ra_ms_n && !ra_gaps && !ra.paused && !ra.save_failed && !ra.load_refused) return;
    double n = ra_ms_n ? (double)ra_ms_n : 1;
    {   /* the save's and the load's parts since the last line */
        static double sp[4], lp[6]; static long long sn, ln;
        double ds = rb_save_count - sn ? (double)(rb_save_count - sn) : 1, dl = rb_load_count - ln ? (double)(rb_load_count - ln) : 1;
        fprintf(stderr, "[rb] run-ahead: a save's parts: hold %.2f ms, GPU drain %.2f, memory %.2f, the rest %.2f; a load's: hold %.2f, check and stacks %.2f, "
                "GPU drain %.2f, memory %.2f, host state %.2f, the rest %.2f (means)\n",
                (rb_save_parts[0] - sp[0]) / ds, (rb_save_parts[1] - sp[1]) / ds, (rb_save_parts[2] - sp[2]) / ds,
                (rb_save_parts[3] - sp[3] - (rb_save_parts[0] - sp[0]) - (rb_save_parts[1] - sp[1]) - (rb_save_parts[2] - sp[2])) / ds,
                (rb_load_parts[0] - lp[0]) / dl, (rb_load_parts[1] - lp[1]) / dl, (rb_load_parts[2] - lp[2]) / dl, (rb_load_parts[3] - lp[3]) / dl,
                (rb_load_parts[4] - lp[4]) / dl, (rb_load_parts[5] - lp[5] - (rb_load_parts[0] - lp[0]) - (rb_load_parts[1] - lp[1]) - (rb_load_parts[2] - lp[2])
                                                   - (rb_load_parts[3] - lp[3]) - (rb_load_parts[4] - lp[4])) / dl);
        memcpy(sp, rb_save_parts, sizeof sp); memcpy(lp, rb_load_parts, sizeof lp); sn = rb_save_count; ln = rb_load_count;
    }
    {
        extern double gpu_q_busy_ms[2]; extern long long gpu_q_jobs[2];
        static double gb[2]; static long long gj[2];
        double fr = ra_gaps ? (double)ra_gaps : 1;
        fprintf(stderr, "[rb] run-ahead: the GPU thread per frame shown: %.2f ms in %.1f submissions of hidden frames, %.2f ms in %.1f of shown ones\n",
                (gpu_q_busy_ms[1] - gb[1]) / fr, (gpu_q_jobs[1] - gj[1]) / fr, (gpu_q_busy_ms[0] - gb[0]) / fr, (gpu_q_jobs[0] - gj[0]) / fr);
        memcpy(gb, gpu_q_busy_ms, sizeof gb); memcpy(gj, gpu_q_jobs, sizeof gj);
        extern double watch_prof_ms[2][2]; extern long long watch_prof_n[2][3];
        static double wm[2][2]; static long long wn[2][3];
        for (int w = 0; w < 2; w++)
            fprintf(stderr, "[rb] run-ahead: the write watch per frame shown, %s: asked %.1f times in %.2f ms, reset %.1f times in %.2f ms (%.0f pages)\n", w ? "the savestates" : "the renderer",
                    (watch_prof_n[w][0] - wn[w][0]) / fr, (watch_prof_ms[w][0] - wm[w][0]) / fr, (watch_prof_n[w][1] - wn[w][1]) / fr, (watch_prof_ms[w][1] - wm[w][1]) / fr, (watch_prof_n[w][2] - wn[w][2]) / fr);
        memcpy(wm, watch_prof_ms, sizeof wm); memcpy(wn, watch_prof_n, sizeof wn);
    }
    fprintf(stderr, "[rb] run-ahead %d (%s): %lld frames shown ahead; per frame: the real frame %.2f ms (max %.1f), save %.2f (max %.1f), "
            "the frames after %.2f (max %.1f), load %.2f (max %.1f); a frame shown every %.2f ms (max %.1f, %lld over 20 ms); "
            "%lld paused frames, %lld saves and %lld loads refused (%lld saves waited for a job, %lld of them in vain), %lld fights ended ahead\n",
            ra.n, why, ra.cycles, ra_ms[0] / n, ra_ms_max[0], ra_ms[1] / n, ra_ms_max[1], ra_ms[2] / n, ra_ms_max[2], ra_ms[3] / n, ra_ms_max[3],
            ra_gaps ? ra_ms[4] / (double)ra_gaps : 0, ra_ms_max[4], ra_gaps_late, ra.paused, ra.save_failed, ra.load_refused, rb_save_away_waits, rb_save_away_refused, ra_ended_ahead);
    {   extern long long rb_save_gate_refused;
        fprintf(stderr, "[rb] run-ahead: the saves waited for the task workers' jobs %lld times, %.2f ms on average (max %.1f), %lld still busy at the limit; %lld saves refused for them\n",
                ra_jobs_waits, ra_jobs_waits ? ra_jobs_wait_ms / (double)ra_jobs_waits : 0.0, ra_jobs_wait_max, ra_jobs_late, rb_save_gate_refused);
        ra_jobs_waits = ra_jobs_late = 0; ra_jobs_wait_ms = ra_jobs_wait_max = 0; }
    fprintf(stderr, "[rb] run-ahead: %lld of %lld loads came before the frame shown's picture was taken (never shown); %.2f ms waited for it per load\n",
            ra_unshown, ra_ms_n, ra_ms_n ? ra_show_wait_ms / (double)ra_ms_n : 0.0);
    ra_unshown = 0; ra_show_wait_ms = 0;
    memset(ra_ms, 0, sizeof ra_ms); memset(ra_ms_max, 0, sizeof ra_ms_max); ra_ms_n = 0; ra_gaps = ra_gaps_late = 0;
}
static void ra_add(int k, double ms) { ra_ms[k] += ms; if (ms > ra_ms_max[k]) ra_ms_max[k] = ms; }

static void ra_fight_over(void) {
    if (ra.phase == RA_AHEAD) ra_ended_ahead++;   /* (the predicted frames stay: the fight is over) */
    if (ra.phase != RA_IDLE) InterlockedExchange(&rb_fast, 0);
    { extern volatile int gpu_hide_fast; gpu_hide_fast = 0; }
    ra_stop(&ra);
    ra_shown_t = 0; ra_slow = 0;
    if (ra_engaged) ra_report("the fight is over");
    ra_engaged = 0;
    if (ra_tf) fflush(ra_tf);
}

/* (savestates, at a fight's safe point) 1: run-ahead (or its trace) has this safe point. */
static int ra_blocked(void) { return net_mode || ring_from >= 0 || ver_at >= 0 || bench_from >= 0 || auto_at >= 0; }
/* Nothing in this fight needs the savestates: run-ahead off (the settings menu's, read each time), no net mode, no test
 * mode, and SSBU_RB not asked for by hand (F7/F8 saves, the research switches). Unknown net mode (-1): not idle.
 * Run-ahead switched off as too slow (ra_slow) counts as off. */
static int rb_idle(void) {
    static int by_hand = -1;
    if (by_hand < 0) { const char *e = getenv("SSBU_RB"); by_hand = e && *e && *e != '0'; }
    return net_mode == 0 && !by_hand && !ra_blocked() && (ra_frames() == 0 || ra_slow);   /* (ra_slow: off as too slow, this fight) */
}

/* The fight's first save copied all of memory (2 GB, about a second) at GO!, as the net mode's did (its "GO! freeze",
 * net_pre_fight): here too that copy is taken at the match set-up, in the loading screen, and kept current every
 * RA_PRE_EVERY frames through the loading, the entrances and the countdown (each refresh waiting 4 ms at most for the
 * threads, else left out), every state let go after; the save at GO! then copies a few frames' changes. */
#define RA_PRE_EVERY 4
static int ra_pre;
static long long ra_pre_frames, ra_pre_ok, ra_pre_skipped;
/* (the ring test, SSBU_RB_RING, offline: the same copy at the set-up, so that its first save at <frame> is a fight
 * save as a match's is, not the whole 2 GB copy - 376-538 ms in its logs, a freeze no match has) */
static int ra_jobs_on(void);   /* (below) */
void ra_set_up(void) {
    if (net_mode < 0) return;
    if (ring_from >= 0 ? net_mode != 0 : (ra_blocked() || !ra_frames())) return;
    ra_pre = 1; ra_pre_frames = 0;
    ra_jobs_on();   /* (its hooks placed in the loading screen, not at the first fight frame) */
    sm_pre_reset();
}
extern double rb_park_quick_ms;   /* (hle_rb_state.c) */
int ra_pre_point(Cpu *c, u64 frame) {
    if (!ra_pre) return 0;
    if (ra_pre_frames > 1800) { ra_pre = 0; return 0; }   /* (a set-up left without a fight, or a long loading: 30 s, then no more) */
    void rb_ring_drop(void);
    sm_pre_step(ra_pre_frames + 1);   /* (the GO! hitch: the state map on in the entrances) */
    if (ra_pre_frames++ % RA_PRE_EVERY) return 1;
    double t0 = now_ms();
    if (ra_pre_frames > 1) rb_park_quick_ms = 4;
    rb_quiet(1);
    rb_save_tag = 0xFFFFFFFFu;
    int saved = rb_save(c, frame);
    rb_park_quick_ms = 0;
    if (saved == 1) { rb_ring_drop(); ra_pre_ok++; } else ra_pre_skipped++;
    if (ra_pre_frames == 1)
        fprintf(stderr, "[rb] run-ahead, before the fight: the whole copy at the set-up %s in %.0f ms\n", saved == 1 ? "taken" : "NOT taken (the threads didn't stop)", now_ms() - t0);
    return 1;
}

/* ---- (2026-11-24) run-ahead's save waits for the task workers' jobs ----------------------------------------------
 * The safe point comes right after the main loop kicks the task workers (rb_job_kick): the render jobs of the frame
 * just prepared are queued then (the queue: +0x68, 0x28 a batch, the count at +0x1468; a worker takes one with
 * main+0x3816350 and runs it in main+0x3816730, each job's vtable +0x10, then destroys it). The jobs and their batches
 * live in the graphics module's buffers, which the state map leaves out of the states (hle_rb_map.c, site
 * 0x7103816ef4). Run-ahead saved at once (the net mode waits up to 4 ms for the threads there, run-ahead did not),
 * so its state had the batch queued or in a worker's hands; the shown frame S then ran those jobs and destroyed them
 * in memory no load puts back, and after the load the workers took the same batch again: a destroyed job's vtable,
 * the game's pure-virtual handler, std::terminate, svcBreak (about every other run-ahead fight, 0.1 ms after a load).
 * So the save waits (SSBU_RA_JOBS_MS, default 8) for no batch queued and none being run, and checks it again with
 * every thread held (rb_save_gate); otherwise the save is refused and the frame is a normal one. SSBU_RA_JOBS=0: off. */
#define RA_QUEUES 8
static volatile u64 ra_queues[RA_QUEUES];
static volatile LONG ra_jobs_running, ra_jobs_gen;
static __declspec(thread) LONG ra_jobs_mine;   /* (this worker's batch: the generation it was taken in, 0: none) */
static GuestFn *ra_take_orig, *ra_run_orig;
static void ra_take_hook(Cpu *c) {   /* main+0x3816350(out, queue): out+0x20 = 1 when a batch was taken */
    u64 out = c->x[0], q = c->x[1];
    for (int i = 0; i < RA_QUEUES; i++) {
        if (ra_queues[i] == q) break;
        if (!ra_queues[i] && InterlockedCompareExchange64((volatile LONG64 *)&ra_queues[i], (LONG64)q, 0) == 0) break;
        if (ra_queues[i] == q) break;
    }
    ra_take_orig(c);
    /* (a batch noted in a generation before the last load counts as none: the load put this worker back to before it,
     * but not this thread's own variable - left as it was, the batch taken now would go uncounted) */
    if (ld32(out + 0x20) == 1 && ra_jobs_mine != ra_jobs_gen + 1) { ra_jobs_mine = ra_jobs_gen + 1; InterlockedIncrement(&ra_jobs_running); }
}
static void ra_run_hook(Cpu *c) {    /* main+0x3816730: one batch (or the wait for one) */
    ra_run_orig(c);
    if (ra_jobs_mine) { if (ra_jobs_mine == ra_jobs_gen + 1) InterlockedDecrement(&ra_jobs_running); ra_jobs_mine = 0; }
}
static int ra_jobs_idle(void) {
    if (ra_jobs_running > 0) return 0;
    for (int i = 0; i < RA_QUEUES && ra_queues[i]; i++) if (ld64(ra_queues[i] + 0x1468)) return 0;
    return 1;
}
static int ra_jobs_on(void) {
    static int on = -1;
    if (on < 0) {
        const char *e = getenv("SSBU_RA_JOBS");
        on = !(e && *e == '0');
        if (on) {
            u64 a = rt_hook_function(0x7103816350ull, rt_native(ra_take_hook, "run-ahead: a task worker takes a batch"));
            if (a) ra_take_orig = rt_lookup(a);
            u64 b = a ? rt_hook_function(0x7103816730ull, rt_native(ra_run_hook, "run-ahead: a task worker's batch")) : 0;
            if (b) ra_run_orig = rt_lookup(b);
            on = a && b;
            fprintf(stderr, "[rb] run-ahead: the saves wait for the task workers' jobs%s\n", on ? "" : ": NOT HOOKED, saves as before");
        } else fprintf(stderr, "[rb] run-ahead: SSBU_RA_JOBS=0: the saves do not wait for the task workers' jobs\n");
    }
    return on;
}
/* (a load came back to a save made with no batch queued or run: every worker is idle there; what ran since is forgotten) */
static void ra_jobs_loaded(void) { InterlockedIncrement(&ra_jobs_gen); InterlockedExchange(&ra_jobs_running, 0); }

/* (diagnostic, 2026-11-24) The game's pure-virtual handler (main+0x37f4780: 752 vtable slots, std::terminate): where it
 * was called from and on what, said before the game stops. The task worker's job batch (main+0x3816730's x26..x27). */
static GuestFn *pv_orig;
static double ra_load_end_ms;
static void pv_hook(Cpu *c) {
    u64 o = c->x[0], b = c->x[26], e = c->x[27];
    fprintf(stderr, "[rb] PURE VIRTUAL call from %#llx: object %#llx (vtable %#llx); x19 %#llx x20 %#llx x25 %#llx batch %#llx..%#llx; "
            "run-ahead phase %d, %lld frames shown ahead, %.1f ms after the last load; task workers' batches running %ld\n", c->x[30], o, o ? ld64(o) : 0,
            c->x[19], c->x[20], c->x[25], b, e, ra.phase, ra.cycles, ra_load_end_ms ? now_ms() - ra_load_end_ms : -1.0, (long)ra_jobs_running);
    int rb_left_out(u64 g);
    fprintf(stderr, "[rb]   object's page %s, batch's page %s of the states\n", rb_left_out(o & ~0xFFFull) ? "LEFT OUT" : "in", rb_left_out(b & ~0xFFFull) ? "LEFT OUT" : "in");
    fflush(stderr);
    pv_orig(c);
}

int runahead_point(Cpu *c, u64 frame) {
    static int blocked = -1;
    if (ra_pre) {
        fprintf(stderr, "[rb] run-ahead, before the fight: the copy refreshed %lld times in %lld frames, %lld left out (threads busy)\n", ra_pre_ok, ra_pre_frames, ra_pre_skipped);
        ra_pre = 0; ra_pre_ok = ra_pre_skipped = 0;
    }
    if (blocked < 0) {
        blocked = ra_blocked();
        const char *t = getenv("SSBU_RA_TRACE");
        if (t && *t && !blocked) { ra_tf = fopen(t, "w"); if (!ra_tf) fprintf(stderr, "[rb] SSBU_RA_TRACE: cannot write %s\n", t); }
        if (ra_frames() || ra_tf)
            fprintf(stderr, "[rb] run-ahead: %d frame(s)%s%s\n", ra_frames(), blocked ? ": OFF, another test mode has the savestates" : "",
                    ra_tf ? "; the trace (SSBU_RA_TRACE) on" : "");
    }
    if (blocked) return 0;
    ra.n = ra_slow ? 0 : ra_frames();
    static int stats = -1;   /* (SSBU_RA_STATS=1: the frames shown timed without run-ahead too, to compare) */
    if (stats < 0) { const char *e = getenv("SSBU_RA_STATS"); stats = e && *e == '1'; }
    if (!ra.n && ra.phase == RA_IDLE && !ra_tf && !stats) {
        if (ra_engaged) { ra_report("off"); ra_engaged = 0; }
        return 0;
    }
    if (!ra_engaged) {
        ra_engaged = 1;
        if (!pv_orig) { u64 o = rt_hook_function(0x71037f4780ull, rt_native(pv_hook, "pure virtual (diagnostic)")); if (o) pv_orig = rt_lookup(o); fprintf(stderr, "[rb] pure-virtual handler %s\n", o ? "watched" : "NOT watched"); }
        static int quiet;
        if (!quiet++) rb_quiet(1);   /* (a save and a load a frame: their lines only when slow) */
    }
    u32 key = ld32(LOGIC_FRAME);
    int hide = 0, act = ra_point(&ra, key, &hide);
    if (act == RA_SAVE) {
        ra_trace(c, 'R', key);
        extern int (*rb_save_gate)(void);
        int jobs = ra_jobs_on();
        if (jobs && !ra_jobs_idle()) {   /* (R's render jobs: let the workers finish them first) */
            static double limit = -1;
            if (limit < 0) { const char *e = getenv("SSBU_RA_JOBS_MS"); limit = e && *e ? atof(e) : 8; }
            double tw = now_ms(), w;
            while (!ra_jobs_idle() && now_ms() - tw < limit) SwitchToThread();
            w = now_ms() - tw;
            ra_jobs_waits++; ra_jobs_wait_ms += w;
            if (w > ra_jobs_wait_max) ra_jobs_wait_max = w;
            if (!ra_jobs_idle()) ra_jobs_late++;
        }
        ra_t_save0 = now_ms();
        rb_save_tag = key;
        extern int rb_save_home_only;
        rb_save_home_only = 1;
        if (jobs) rb_save_gate = ra_jobs_idle;
        int r = rb_save(c, frame);
        rb_save_home_only = 0;
        rb_save_gate = NULL;
        if (r == 2) {   /* a load came back here: the real game, at the logic frame after R's */
            logic_frame_loaded();
            double t = now_ms();
            ra_add(3, t - ra_t_load0);
            ra_ms_n++;
            ra_loaded(&ra, ld32(LOGIC_FRAME), &hide);
            ra_jobs_loaded();
            ra_load_end_ms = t;
            ra_t_start = t;
            ra_next(c, ld32(LOGIC_FRAME), hide);
            return 1;
        }
        if (r == 1) { ra_t_save1 = now_ms(); ra_add(0, ra_t_save0 - ra_t_start); ra_add(1, ra_t_save1 - ra_t_save0); }
        ra_saved(&ra, r == 1, &hide);
        if (r != 1 && (ra.save_failed <= 5 || ra.save_failed % 600 == 0))
            fprintf(stderr, "[rb] run-ahead: save refused at logic frame %u (%lld so far): a normal frame\n", key, ra.save_failed);
    } else if (act == RA_LOAD) {
        {   /* (the frame shown's picture still queued at the load: the load gives its slot back to the game and it is
             * never shown, and with no picture shown the game's loop ran unpaced - a cycle every ~11 ms, a present every
             * 33 ms, the game at half speed (600 of 600 loads, 2026-11-24). So the load waits up to SSBU_RA_SHOW_WAIT ms
             * (default 20; 0: no wait) for the vsync thread to take it first: a frame shown every 16.7 ms, present gaps
             * over 25 ms 1274 -> 16 in 1800 frames, press -> present 31.9 -> 26.4 ms against no run-ahead with low_latency
             * off (with low_latency on, 23.3 without run-ahead and 26.7 with: the two do not add up yet)) */
            int vi_ra_before_load(int wait_ms, double *waited_ms);
            static int show_wait = -1;
            if (show_wait < 0) { const char *e = getenv("SSBU_RA_SHOW_WAIT"); show_wait = e && *e ? atoi(e) : 20; }
            double w = 0;
            if (vi_ra_before_load(show_wait, &w)) ra_unshown++;
            ra_show_wait_ms += w;
        }
        ra_t_load0 = now_ms();
        ra_add(2, ra_t_load0 - ra_t_save1);
        rb_load(c, frame);   /* (returns only if refused) */
        ra_refused(&ra, &hide);
        if (ra.load_refused <= 5 || ra.load_refused % 600 == 0)
            fprintf(stderr, "[rb] run-ahead: load refused at logic frame %u (%lld so far): the predicted frames stay\n", key, ra.load_refused);
    } else if (ra.phase != RA_AHEAD) {
        ra_trace(c, 'R', key);   /* (a normal frame's state, or R's start: real) */
        if (ra.phase == RA_REAL) ra_t_start = now_ms();
    }
    if (act != RA_LOAD) { u32 fiber_rb_sweep_states(u32 most); fiber_rb_sweep_states(2); }   /* (hle_fiber.c: a load a frame leaves stacks behind here too) */
    ra_next(c, key, hide);
    return 1;
}

#endif   /* _WIN32 */
