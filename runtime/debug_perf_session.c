/* The session's performance summary (v0.5.0): ONE small file a session, reports/perf_session.json, written
 * again every 30 s and when the game closes, for the launcher to send after the game (OpenSmash.Core PerfReport.cs,
 * only for a signed-in player who has not turned it off: config/telemetry.txt "off"). Aggregates only: counts,
 * percentiles and a fixed histogram of the times between frames shown, what held frames (shader waits), the rollback's
 * totals and memory use. Nothing per frame, and nothing that names the player or the PC: no path, no name, no address.
 * SSBU_PERF_SESSION=0: nothing is counted or written.
 * SSBU_PERF_FIGHTS=1 (0.6.4: a pre-release's launcher sets it, OpenSmash.Core BetaReport.cs): each fight too, a line of
 * reports/perf_fights.jsonl after it, and the session's frame times by what was on screen (below). Without it: as before.
 *
 * Counted here from three places: ipc_vi.c's show (a frame shown), the renderers' first-use waits (gpu_d3d11.c
 * wait_logged, gpu_vk.c make_note_pipe) and hle_rb_core.c (a rollback's catch-up done, a fight over). */
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#ifdef _WIN32
#include <psapi.h>
#endif

#include "perf_fight.h"

#define FT_STEP 0.25           /* ms a bucket of the fine histogram (percentiles) */
#define FT_BUCKETS 800         /* to 200 ms; the last also takes what is longer */
static const double hist_edge[] = {8, 12, 15, 17.5, 20, 25, 33.4, 50, 100};   /* the histogram sent: "<8", "<12", ..., ">=100" */
#define HIST_N ((int)(sizeof hist_edge / sizeof *hist_edge) + 1)

static int on = -1;
#ifndef SESSION_EVERY_MS
#define SESSION_EVERY_MS 30000   /* (tests write it sooner) */
#endif
static double freq, t_start, t_last, t_written;
static unsigned ft[FT_BUCKETS], rbt[FT_BUCKETS];
static unsigned long long frames, hist[HIST_N], stutters, late, shader_waits, rb_rollbacks, rb_frames_again;
static double ft_max, shader_wait_ms, refresh_ms = 1000.0 / 60.0;
static unsigned rb_fights, rb_desyncs, rb_depth_max;
static unsigned rb_mods[4]; static int rb_desync_mods = -1;   /* (mod_play.h's words: the matches with each, and the first desync's) */
static unsigned long long rb_over;   /* (catch-ups longer than a refresh) */
static unsigned long long commit_peak_mb, avail_min_mb = ~0ull;
static volatile LONG busy;

static double now_ms(void) {
    LARGE_INTEGER c;
    if (!freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); freq = (double)f.QuadPart / 1000.0; }
    QueryPerformanceCounter(&c);
    return (double)c.QuadPart / freq;
}
static int fights_on;
static int is_on(void) {
    if (on < 0) {
        const char *e = getenv("SSBU_PERF_SESSION");
        const char *each = getenv("SSBU_PERF_FIGHTS");
        on = !(e && !strcmp(e, "0"));
        fights_on = on && each && !strcmp(each, "1");
        t_start = t_written = now_ms();
    }
    return on;
}
static double pct(const unsigned *h, unsigned long long n, double p) {
    if (!n) return 0;
    unsigned long long want = (unsigned long long)((double)n * p), sum = 0;
    for (int i = 0; i < FT_BUCKETS; i++) { sum += h[i]; if (sum > want) return (i + 0.5) * FT_STEP; }
    return FT_BUCKETS * FT_STEP;
}
static void memory_look(void) {
#ifdef _WIN32
    PROCESS_MEMORY_COUNTERS pm;
    MEMORYSTATUSEX ms;
    pm.cb = sizeof pm; ms.dwLength = sizeof ms;
    if (GetProcessMemoryInfo(GetCurrentProcess(), &pm, sizeof pm) && pm.PeakPagefileUsage >> 20 > commit_peak_mb) commit_peak_mb = pm.PeakPagefileUsage >> 20;
    if (GlobalMemoryStatusEx(&ms) && ms.ullAvailPhys >> 20 < avail_min_mb) avail_min_mb = ms.ullAvailPhys >> 20;
#endif
}

static void hist_print(FILE *f, const unsigned long long *h) {
    fprintf(f, "\"hist\":{");
    for (int i = 0; i < HIST_N; i++) {
        if (i < HIST_N - 1) fprintf(f, "\"<%g\":%llu,", hist_edge[i], h[i]);
        else fprintf(f, "\">=%g\":%llu},", hist_edge[HIST_N - 2], h[i]);
    }
}

/* ---- SSBU_PERF_FIGHTS: fight by fight ------------------------------------------------------------------------------
 * Counted in memory while the fight runs - additions to the tables below, on the threads that count for the session - and
 * written by the helper thread a second after its end: no file, no lock and no wait in a fight. A fight starts at the first
 * frame shown with the game's ready-go flag set (hle_fight_test.c) and is over once the flag stayed cleared for 60 frames
 * shown (a rollback can clear it for a frame). What names anybody is not here: fighters, stage, numbers. */
#define RTT_MS 500
typedef struct { unsigned b[FT_BUCKETS]; unsigned long long frames, late, stutters, hist[HIST_N]; double max; } Times;
enum { SCREEN_FIGHT, SCREEN_MENU, SCREEN_LOAD, SCREENS };
#define PIPES 64   /* (a row of the testers' table has no room for more: the server's limit) */
typedef struct {
    int n, again, online, end_quit, have_net;
    unsigned long long stage, chara[8];
    unsigned stage_id;
    double t_go, t_end, load_ms, load_max, shader_ms;
    Times ft;
    unsigned rbt[FT_BUCKETS], rtt[RTT_MS], depth_max;
    unsigned long long tex_back, tex_back_mb, tex_again, tex_again_before;   /* (fight_textures) */
    unsigned long long shaders, rollbacks, again_frames, over, rtts, max_at;   /* (max_at: the longest frame, counted from the first after GO) */
    PerfFightNet net;
    const char *left; int left_players, left_seen;   /* (perf_fight_left) */
    struct Pipes {   /* the pipelines its draws needed and were not ready, from its set-up on: all counted, PIPES different ones named */
        unsigned long long made;
        double ms, max;
        int n;
        struct { unsigned sum, outputs; unsigned long long vs, ps; int listed, ms; char state[161]; } e[PIPES];
    } pipes;
} Fight;
/* (the drawing thread adds, the one that shows the frames takes and the helper looks) */
static struct Pipes pipes_now;
static volatile LONG pipes_busy, pipes_told;
static unsigned pipes_list;
static void pipes_lock(void) { while (InterlockedExchange(&pipes_busy, 1)) Sleep(0); }
static void pipes_free(void) { InterlockedExchange(&pipes_busy, 0); }
static void pipes_take(struct Pipes *to, int start) {   /* (start: the next fight's begin; to NULL: none wants them) */
    pipes_lock();
    if (to) *to = pipes_now;
    if (start) memset(&pipes_now, 0, offsetof(struct Pipes, e));
    pipes_free();
}
static Times screens[SCREENS];
static Fight cur, done;
static volatile LONG done_state;           /* done: 0 free, 1 to be written, 2 being written */
static volatile unsigned flag_stage;
static volatile LONG flag_on, flag_online; /* the ready-go flag, and an online match at its last rise */
static int in_fight, off_frames, fights_n, lines_n;
static struct { unsigned long long stage, chara[8]; double t; volatile LONG fresh, loading; } setup;
static double load_max;
static struct { const char *why; int players, seen; } left_next = {"off", 0, 0};   /* (perf_fight_left: this word until it is told) */
static long long skipped_before;
static PerfFightNet live;                  /* the rollback's totals so far in the fight under way (perf_fight_live) */
static volatile LONG live_on;
#define NOW_FILE "reports\\perf_fight_now.json"
static int async_kick(void);
static void now_kick(double now);

static void times_add(Times *t, double dt) {
    int b = (int)(dt / FT_STEP), h = 0;
    t->b[b < 0 ? 0 : b >= FT_BUCKETS ? FT_BUCKETS - 1 : b]++;
    while (h < HIST_N - 1 && dt >= hist_edge[h]) h++;
    t->hist[h]++; t->frames++;
    if (dt > t->max) t->max = dt;
    if (dt > 50) t->stutters++;
    if (dt > refresh_ms * 1.5) t->late++;
}
static void times_print(FILE *f, const Times *t) {
    fprintf(f, "\"frames\":%llu,\"ft_p50\":%.2f,\"ft_p95\":%.2f,\"ft_p99\":%.2f,\"ft_max\":%.1f,\"late\":%llu", t->frames, pct(t->b, t->frames, 0.50),
            pct(t->b, t->frames, 0.95), pct(t->b, t->frames, 0.99), t->max, t->late);
}
static int rtt_pct(const Fight *x, double p) {
    unsigned long long want = (unsigned long long)((double)x->rtts * p), sum = 0;
    for (int i = 0; i < RTT_MS; i++) { sum += x->rtt[i]; if (sum > want) return i; }
    return RTT_MS;
}
static int (*fighter_key)(unsigned long long ui_chara, char *out, size_t cap);
extern unsigned long long gfx_stat_card_bytes, (*gfx_card_ask)(void);   /* (below) */
extern unsigned perf_stat_pipelines, rt_romfs_blocks_open;
/* (OpenSmash.Core BetaReport.cs sends these fields and no others; the server keeps the first ones: those in no list come first, the longest
 * wait first among them) */
static int pipe_before(const struct Pipes *p, int a, int b) { return p->e[a].listed != p->e[b].listed ? p->e[a].listed < p->e[b].listed : p->e[a].ms > p->e[b].ms; }
static void pipes_print(FILE *f, const struct Pipes *p) {
    fprintf(f, "\"pipelines_list\":\"%08x\",\"pipelines_made\":%llu,\"pipelines_wait_ms\":%.0f,\"pipelines_max_ms\":%.0f,", pipes_list, p->made, p->ms, p->max);
    if (!p->n) return;
    const char *sep = "\"pipelines_missing\":[";
    unsigned char order[PIPES];
    for (int i = 0; i < p->n; i++) {
        int k = i;
        while (k && pipe_before(p, i, order[k - 1])) { order[k] = order[k - 1]; k--; }
        order[k] = (unsigned char)i;
    }
    for (int k = 0; k < p->n; k++) {
        int i = order[k];
        fprintf(f, "%s{\"s\":\"%08x\",\"v\":\"%016llx\",\"p\":\"%016llx\",\"o\":\"%x\",\"d\":\"%s\",\"w\":%d,\"ms\":%d}", sep, p->e[i].sum, p->e[i].vs, p->e[i].ps,
                p->e[i].outputs, p->e[i].state, p->e[i].listed, p->e[i].ms);
        sep = ",";
    }
    fprintf(f, "],");
}
/* a fight's line, and the file closed (over: the fight has ended by itself) */
static void fight_line(FILE *f, const Fight *x, int over) {
    fprintf(f, "{\"n\":%d,\"online\":%s,\"rollback\":%s,\"mode\":\"%s%s\",", x->n, x->online || x->have_net ? "true" : "false", x->have_net ? "true" : "false",
            x->have_net ? "rollback" : x->online ? "online" : "offline", x->again ? "_again" : "");
    fprintf(f, "\"stage\":\"%010llx\",", x->stage);
    if (x->stage_id != ~0u) fprintf(f, "\"stage_id\":%u,", x->stage_id);
    fprintf(f, "\"fighters\":[");
    for (int i = 0, k = 0; i < 8; i++) {
        char key[48];
        if (x->chara[i] && fighter_key && fighter_key(x->chara[i], key, sizeof key)) fprintf(f, "%s\"%s\"", k++ ? "," : "", key);
    }
    fprintf(f, "],\"length_s\":%.1f,", (x->t_end - x->t_go) / 1000.0);
    if (!x->again) fprintf(f, "\"load_s\":%.2f,\"load_ft_max\":%.1f,", x->load_ms / 1000.0, x->load_max);
    times_print(f, &x->ft);
    if (x->max_at) fprintf(f, ",\"ft_max_at\":%llu", x->max_at);
    fprintf(f, ",\"late_pct\":%.3f,\"stutters\":%llu,", x->ft.frames ? 100.0 * (double)x->ft.late / (double)x->ft.frames : 0.0, x->ft.stutters);
    hist_print(f, x->ft.hist);
    fprintf(f, "\"shader_compiles\":%llu,\"shader_hitch_ms\":%.0f,", x->shaders, x->shader_ms);
    if (x->tex_back || x->tex_again || x->tex_again_before)
        fprintf(f, "\"tex_back\":%llu,\"tex_back_mb\":%llu,\"tex_remade_before\":%llu,\"tex_remade\":%llu,", x->tex_back, x->tex_back_mb, x->tex_again_before, x->tex_again);
    if (x->rollbacks)
        fprintf(f, "\"rb_rollbacks\":%llu,\"rb_frames_again\":%llu,\"rb_depth_max\":%u,\"rb_tick_p50\":%.2f,\"rb_tick_p99\":%.2f,\"rb_over\":%llu,",
                x->rollbacks, x->again_frames, x->depth_max, pct(x->rbt, x->rollbacks, 0.50), pct(x->rbt, x->rollbacks, 0.99), x->over);
    if (x->rtts) fprintf(f, "\"rtt_p50\":%d,\"rtt_p95\":%d,", rtt_pct(x, 0.50), rtt_pct(x, 0.95));
    if (x->have_net) {
        if (!x->rollbacks) fprintf(f, "\"rb_rollbacks\":0,");
        fprintf(f, "\"delay\":%d,\"slipped\":%lld,\"waits\":%lld,\"desyncs\":%lld,\"resyncs\":%lld,", x->net.delay, x->net.slipped, x->net.waits, x->net.desyncs, x->net.resyncs);
        fprintf(f, "\"rb_impossible\":%lld,\"rb_unguarded\":%lld,", x->net.impossible, x->net.unguarded);
        if (x->net.desyncs > 0) fprintf(f, "\"desync_frame\":%lld,", x->net.first_desync);
        if (x->net.own_same || x->net.own_diff) fprintf(f, "\"rb_own_same\":%lld,\"rb_own_diff\":%lld,", x->net.own_same, x->net.own_diff);
        if (x->net.own_diff) fprintf(f, "\"rb_own_diff_resync\":%lld,\"rb_own_frame\":%lld,\"rb_own_what\":%d,", x->net.own_diff_resync, x->net.own_frame, x->net.own_what);
        if (x->net.upper >= 0 && x->net.own_same) fprintf(f, "\"rb_upper\":%lld,\"rb_upper_unmarked\":%lld,", x->net.upper, x->net.upper_unmarked);
        if (x->net.mem_mb) fprintf(f, "\"rb_mem_mb\":%u,", x->net.mem_mb);
        if (x->net.match) fprintf(f, "\"match\":\"%016llx\",", x->net.match);
    }
    if (x->online && !x->have_net && x->left && *x->left) {   /* (an online fight of the game's own netcode: why it is not rollback's) */
        fprintf(f, "\"rb_left\":\"%s\",", x->left);
        if (x->left_players) fprintf(f, "\"rb_players\":%d,\"rb_seen\":%d,", x->left_players, x->left_seen);
    }
    if (x->end_quit || x->net.end) fprintf(f, "\"end\":\"%s\",", x->end_quit ? "quit" : x->net.end);
    /* (Direct3D's own figure costs a call to the driver: asked after a fight alone, never in one nor as the game closes) */
    unsigned long long card = gfx_stat_card_bytes;
    if (!card && over && gfx_card_ask) card = gfx_card_ask();
    if (card) fprintf(f, "\"card_mb\":%llu,", card >> 20);
    if (perf_stat_pipelines) fprintf(f, "\"pipelines\":%u,", perf_stat_pipelines);
    if (pipes_told) pipes_print(f, &x->pipes);
    unsigned long long commit = 0, avail = 0;
#ifdef _WIN32
    PROCESS_MEMORY_COUNTERS pm;
    MEMORYSTATUSEX ms;
    pm.cb = sizeof pm; ms.dwLength = sizeof ms;
    if (GetProcessMemoryInfo(GetCurrentProcess(), &pm, sizeof pm)) commit = pm.PagefileUsage >> 20;
    if (GlobalMemoryStatusEx(&ms)) avail = ms.ullAvailPhys >> 20;
#endif
    fprintf(f, "\"blocks_open\":%u,", rt_romfs_blocks_open);   /* (0 too: all confirmed, not an older program) */
    fprintf(f, "\"commit_mb\":%llu,\"ram_avail_mb\":%llu}\n", commit, avail);
    fclose(f);
}
/* the line of the fight in done, if one waits */
static void fight_write(void) {
    if (InterlockedCompareExchange(&done_state, 2, 1) != 1) return;
#ifdef _WIN32
    CreateDirectoryA("reports", NULL);
    FILE *f = lines_n < 200 ? fopen("reports\\perf_fights.jsonl", "a") : NULL;
#else
    CreateDirectoryA("reports", NULL);
    FILE *f = lines_n < 200 ? fopen("reports/perf_fights.jsonl", "a") : NULL;
#endif
    if (f) { lines_n++; fight_line(f, &done, !done.end_quit); }
#ifdef _WIN32
    DeleteFileA(NOW_FILE);   /* (it has its own line now) */
#endif
    InterlockedExchange(&done_state, 0);
}
/* The fight under way, for one that a crash cuts off (0.6.4-rc.2: an online fight's rollback numbers went with the crash they were wanted
 * for): the same line in reports\perf_fight_now.json, a second after GO and then every NOW_MS, by the helper thread alone, from a copy of
 * the numbers. The fight's threads do no more for it than before: the thread that shows the frames sets an event, the game's thread copies
 * the rollback's few totals once a second (perf_fight_live). All of it is this program's own memory: no rollback saves or hashes it.
 * Removed when the fight's own line is written; the launcher takes it only from a game that did not end by itself. Windows only: the
 * others have no helper thread, and the frame thread writes no file in a fight. */
#ifdef _WIN32
#define NOW_MS 5000
static void fight_now_write(void) {
    static Fight x;
    if (!in_fight || done_state) return;
    x = cur;
    pipes_take(&x.pipes, 0);
    if (live_on) { x.net = live; x.net.slipped -= skipped_before; x.have_net = 1; }
    CreateDirectoryA("reports", NULL);
    FILE *f = fopen(NOW_FILE ".tmp", "w");
    if (!f) return;
    fight_line(f, &x, 0);
    MoveFileExA(NOW_FILE ".tmp", NOW_FILE, MOVEFILE_REPLACE_EXISTING);
}
#endif
/* The renderers' old textures (gpu_texture_keep.h: they count, on the thread that shows the frames): given back since the
 * fight before this one, and made again, in the way here and in the fight itself. */
unsigned long long gfx_stat_tex_back, gfx_stat_tex_back_bytes, gfx_stat_tex_remade;
/* ... and what they hold (Vulkan's own counts, as they change; Direct3D 11 is asked, card_ask, and has no pipelines) */
unsigned long long gfx_stat_card_bytes;
unsigned perf_stat_pipelines;
unsigned rt_romfs_blocks_open;   /* 16 KB blocks of the game's files an update left unconfirmed (hle_fs.c sets it once, at the start) */
unsigned long long (*gfx_card_ask)(void);
static void fight_textures(int over) {
    static unsigned long long back, bytes, again;
    if (over) { cur.tex_again = gfx_stat_tex_remade - again; back = gfx_stat_tex_back; bytes = gfx_stat_tex_back_bytes; }
    else {
        cur.tex_back = gfx_stat_tex_back - back; cur.tex_back_mb = (gfx_stat_tex_back_bytes - bytes) >> 20;
        cur.tex_again_before = gfx_stat_tex_remade - again;
    }
    again = gfx_stat_tex_remade;
}
static void fight_done(int quit) {
    in_fight = 0;
    fight_textures(1);
    /* (a rollback fight left from its pause menu: the rollback says that it is over only as the next match is set up, so its last totals) */
    if (live_on && !cur.have_net) { cur.net = live; cur.net.slipped -= skipped_before; cur.net.end = "left"; cur.have_net = 1; }
    InterlockedExchange(&live_on, 0);
    pipes_take(&cur.pipes, 1);
    if (done_state) return;   /* (the fight before still being written, a disk that answers after minutes: this one is not kept) */
    cur.end_quit = quit;
    done = cur;
    InterlockedExchange(&done_state, 1);
}
/* a frame shown, dt ms after the one before (the thread that shows them) */
static void fight_frame(double now, double dt) {
    int fight = (int)flag_on;
    if (setup.loading && now - setup.t > 120000) setup.loading = 0;   /* (a set-up that led to no fight) */
    if (dt >= 0) {
        times_add(&screens[fight ? SCREEN_FIGHT : setup.loading ? SCREEN_LOAD : SCREEN_MENU], dt);
        if (in_fight && fight) {
            if (dt > cur.ft.max) cur.max_at = cur.ft.frames + 1;
            times_add(&cur.ft, dt);
        }
        else if (setup.loading && dt > load_max) load_max = dt;
    }
    if (in_fight) {
        if (fight) { off_frames = 0; cur.t_end = now; now_kick(now); }
        else if (++off_frames >= 60) { fight_done(0); if (!async_kick()) fight_write(); }
    } else if (fight) {
        memset(&cur, 0, sizeof cur);
        if (InterlockedExchange(&setup.fresh, 0)) {
            fights_n++;
            cur.load_ms = now - setup.t; cur.load_max = load_max;
        } else { cur.again = 1; if (!fights_n) fights_n = 1; }   /* (no new set-up: a sudden death, a training or a replayed start) */
        cur.n = fights_n; cur.stage = setup.stage; cur.stage_id = flag_stage;
        memcpy(cur.chara, setup.chara, sizeof cur.chara);
        cur.online = (int)flag_online; cur.t_go = cur.t_end = now;
        cur.left = left_next.why; cur.left_players = left_next.players; cur.left_seen = left_next.seen;
        setup.loading = 0; load_max = 0; off_frames = 0; in_fight = 1;
        fight_textures(0);
    }
}
/* hle_fight_test.c, the game's thread: a player's record is built for the next fight (idx 0, the first: with its stage) */
void perf_fight_setup(int idx, unsigned long long chara, unsigned long long stage) {
    if (!is_on() || !fights_on || idx < 0 || idx > 7) return;
    if (idx == 0) {
        memset(setup.chara, 0, sizeof setup.chara);
        setup.stage = stage; setup.t = now_ms();
        pipes_take(NULL, 1);   /* (the menus' are no fight's) */
        InterlockedExchange(&setup.loading, 1); InterlockedExchange(&setup.fresh, 1);
    }
    setup.chara[idx] = chara;
}
int perf_loading(void) { return setup.loading != 0; }   /* (gpu_vk.c: a slow present then says nothing) */
void perf_fight_keys(int (*key)(unsigned long long ui_chara, char *out, size_t cap)) { fighter_key = key; }
/* ... and its ready-go flag has changed */
void perf_fight_flag(int fight, int online, unsigned stage_id) {
    if (fight) { flag_stage = stage_id; InterlockedExchange(&flag_online, online); }
    InterlockedExchange(&flag_on, fight);
}
void perf_fight_left(const char *why, int players, int addresses) { left_next.why = why; left_next.players = players; left_next.seen = addresses; }
/* hle_rb_core.c: a round trip measured; the fight over, with what the rollback says of it (skipped: since the game's start) */
void perf_fight_rtt(double ms) {
    if (!fights_on || !in_fight || ms < 0) return;
    cur.rtt[ms < RTT_MS ? (int)ms : RTT_MS - 1]++; cur.rtts++;
}
void perf_fight_net(const PerfFightNet *n) {
    if (!is_on() || !fights_on) return;
    cur.net = *n; cur.net.slipped = n->slipped - skipped_before; skipped_before = n->slipped;
    cur.have_net = 1;
    InterlockedExchange(&live_on, 0);
}
void perf_fight_live(const PerfFightNet *n) {
    if (!fights_on) return;
    live = *n;
    InterlockedExchange(&live_on, 1);
}

/* The file, whole each time (written beside and renamed over: never half a file). clean: the game is closing by itself. */
void h264_ahead_closed(void);   /* (gpu_h264.c) */
void perf_session_write(int clean) {
    if (clean) h264_ahead_closed();   /* (every clean end comes here: the window's X, Quit, the restart, svcExitProcess) */
    if (!is_on() || !frames) return;
    if (fights_on) {
        fight_write();
        if (clean && in_fight) { for (int i = 0; i < 20 && done_state; i++) Sleep(10); fight_done(1); fight_write(); }   /* (closed in a fight) */
    }
#if defined _WIN32 || defined __APPLE__ || defined __linux__   /* (macOS, Linux: the window's close comes on another thread than the write every 30 s) */
    if (InterlockedExchange(&busy, 1)) return;
#endif
    memory_look();
    unsigned long long rb_n = 0;
    for (int i = 0; i < FT_BUCKETS; i++) rb_n += rbt[i];
#ifdef _WIN32
    CreateDirectoryA("reports", NULL);
    const char *tmp = "reports\\perf_session.tmp", *path = "reports\\perf_session.json";
#else
    CreateDirectoryA("reports", NULL);
    const char *tmp = "reports/perf_session.tmp", *path = "reports/perf_session.json";
#endif
    {   const char *slow = clean ? NULL : getenv("SSBU_TEST_SLOW_FILES"); if (slow && atoi(slow) > 0) Sleep((DWORD)atoi(slow)); }
    FILE *f = fopen(tmp, "w");
    if (f) {
        fprintf(f, "{\"schema\":1,\"clean_exit\":%s,\"session_s\":%.0f,\"frames\":%llu,", clean ? "true" : "false", (t_last - t_start) / 1000.0, frames);
        fprintf(f, "\"ft_p50\":%.2f,\"ft_p95\":%.2f,\"ft_p99\":%.2f,\"ft_max\":%.1f,", pct(ft, frames, 0.50), pct(ft, frames, 0.95), pct(ft, frames, 0.99), ft_max);
        fprintf(f, "\"late_pct\":%.3f,\"stutters\":%llu,", 100.0 * (double)late / (double)frames, stutters);
        hist_print(f, hist);
        if (fights_on) {
            static const char *const NAME[SCREENS] = {"fight", "menu", "load"};
            fprintf(f, "\"fights\":%d,\"late\":%llu,\"screens\":{", fights_n, late);
            for (int i = 0; i < SCREENS; i++) { fprintf(f, "%s\"%s\":{", i ? "," : "", NAME[i]); times_print(f, &screens[i]); fprintf(f, "}"); }
            fprintf(f, "},");
        }
        fprintf(f, "\"shader_compiles\":%llu,\"shader_hitch_ms\":%.0f,", shader_waits, shader_wait_ms);
        fprintf(f, "\"rb_fights\":%u,\"rb_rollbacks\":%llu,\"rb_frames_again\":%llu,\"rb_depth_max\":%u,\"rb_tick_p50\":%.2f,\"rb_tick_p99\":%.2f,\"rb_over_pct\":%.3f,\"rb_desyncs\":%u,",
                rb_fights, rb_rollbacks, rb_frames_again, rb_depth_max, pct(rbt, rb_n, 0.50), pct(rbt, rb_n, 0.99),
                rb_n ? 100.0 * (double)rb_over / (double)rb_n : 0.0, rb_desyncs);
        if (rb_mods[0] | rb_mods[1] | rb_mods[2] | rb_mods[3])   /* (the online matches by what the two games' mods were) */
            fprintf(f, "\"mods_online\":{\"unknown\":%u,\"same\":%u,\"near\":%u,\"different\":%u},", rb_mods[0], rb_mods[1], rb_mods[2], rb_mods[3]);
        if (rb_desync_mods >= 0) fprintf(f, "\"desync_mods\":%d,", rb_desync_mods);
        fprintf(f, "\"commit_peak_mb\":%llu,\"ram_avail_min_mb\":%llu}\n", commit_peak_mb, avail_min_mb == ~0ull ? 0 : avail_min_mb);
        fclose(f);
#ifdef _WIN32
        MoveFileExA(tmp, path, MOVEFILE_REPLACE_EXISTING);
#else
        rename(tmp, path);
#endif
    }
    t_written = now_ms();
#if defined _WIN32 || defined __APPLE__ || defined __linux__
    InterlockedExchange(&busy, 0);
#endif
}

/* (v0.5.5) The game is ending by the player's or its own choice: the summary written with clean_exit true. Before, only
 * the window's close (gpu_window.c WM_CLOSE) wrote it so: the settings menu's Quit - most players' way out - the
 * settings' restart and the game's own exit (svcExitProcess) ended with the last 30 s write's false, and telemetry
 * counted them as crashes (0.5.4's sessions: "crashed" was most of them). Called by gpu_menu.c's Quit,
 * hle_settings.c's restart and kernel.c's svcExitProcess; a launcher that wants the game closed sends WM_CLOSE first
 * (OpenSmash.Launcher GameFolder.Close). A 30 s write under way is waited for (up to 200 ms), not skipped.
 * OPENSMASH_CLEAN_EXIT=0: nothing here, as before (only WM_CLOSE writes clean_exit true). */
void perf_session_clean_exit(void) {
    const char *v = getenv("OPENSMASH_CLEAN_EXIT");
    if (v && (!strcmp(v, "0") || !strcmp(v, "off"))) return;
#if defined _WIN32 || defined __APPLE__ || defined __linux__
    for (int i = 0; i < 20 && busy; i++) Sleep(10);
#endif
    perf_session_write(1);
}
/* (perf-055) SSBU_PERF_SESSION_ASYNC (default 1; 0 = as before): the write every 30 s no longer runs on the thread that shows
 * the frames (ipc_vi.c's show: the vsync thread). It creates, writes and renames a file: on a PC whose disk or virus scanner
 * holds file calls that thread waited with it (a field freeze report: the vsync thread 5.1 s inside perf_session_write ->
 * WriteFile, no frame shown). A helper thread below normal priority writes it now; the frame thread only sets an event. The
 * write at the window's close stays where it was (the process ends right after it).
 * (0.6.4) macOS and Linux too: there the thread that shows the frames still wrote it, every 30 s, in a fight as well. The fight under
 * way (now_kick) stays Windows only. SSBU_TEST_SLOW_FILES=<ms> (TEST ONLY): each write takes that long more, as on a busy disk. */
static HANDLE async_ev;
static volatile LONG write_due, now_due;   /* (what the helper is asked for) */
static DWORD WINAPI async_main(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"perf session writer");
    for (;;) {
        WaitForSingleObject(async_ev, INFINITE);
#ifdef _WIN32
        if (InterlockedExchange(&now_due, 0)) fight_now_write();
#endif
        if (InterlockedExchange(&write_due, 0)) perf_session_write(0);
    }
}
static int async_on(void) {
    static int a = -1;
    if (a < 0) {
        const char *e = getenv("SSBU_PERF_SESSION_ASYNC");
        a = !(e && e[0] == '0');
        if (a) {
            HANDLE t = NULL;
            async_ev = CreateEventA(NULL, FALSE, FALSE, NULL);
            if (async_ev) t = CreateThread(NULL, 256 << 10, async_main, NULL, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
            if (t) { SetThreadPriority(t, THREAD_PRIORITY_BELOW_NORMAL); CloseHandle(t); } else a = 0;
        }
    }
    return a;
}
static int async_kick(void) {   /* 1: handed to the helper */
    if (!async_on()) return 0;
    InterlockedExchange(&write_due, 1);
    SetEvent(async_ev);
    return 1;
}
#ifdef _WIN32
static void now_kick(double now) {   /* (the thread that shows the frames, in a fight) */
    static double next, go;
    if (go != cur.t_go) { go = cur.t_go; next = go + 1000; }
    if (now < next || !async_on()) return;
    next = now + NOW_MS;
    InterlockedExchange(&now_due, 1);
    SetEvent(async_ev);
}
#else
static void now_kick(double now) { (void)now; }
#endif

/* SSBU_PERF_FRAMES=<file> (tests: tools/dev/stutter_run.py): every frame's time since the one before, in ms, a line
 * each, whatever the telemetry setting - the hitches a player sees, frame by frame. */
static void perf_frame_log(void) {
    static FILE *f;
    static int asked;
    static double last;
    static unsigned n;
    if (!asked) { asked = 1; const char *p = getenv("SSBU_PERF_FRAMES"); if (p && *p) f = fopen(p, "w"); }
    if (!f) return;
    double now = now_ms();
    if (n) fprintf(f, "%.2f\n", now - last);
    last = now;
    if (++n % 30 == 0) fflush(f);
}

/* ipc_vi.c: a frame was shown */
void perf_frame_shown(void) {
    perf_frame_log();
    if (!is_on()) return;
    double now = now_ms();
    if (fights_on) fight_frame(now, frames && now - t_last < 2000 ? now - t_last : -1);
    if (frames) {
        double dt = now - t_last;
        if (dt < 2000) {   /* (a pause longer than that is the game held by a window drag, a debugger or a sleep: not a frame time) */
            int b = (int)(dt / FT_STEP);
            ft[b < 0 ? 0 : b >= FT_BUCKETS ? FT_BUCKETS - 1 : b]++;
            int h = 0;
            while (h < HIST_N - 1 && dt >= hist_edge[h]) h++;
            hist[h]++;
            if (dt > ft_max) ft_max = dt;
            if (dt > 50) stutters++;
            if (dt > refresh_ms * 1.5) late++;
        }
    }
    frames++;
    t_last = now;
    if (now - t_written >= SESSION_EVERY_MS) { if (async_kick()) t_written = now; else perf_session_write(0); }      /* (perf-055) SSBU_PERF_SESSION_ASYNC */
}
/* the renderers: a draw waited ms for a shader or a pipeline first used now */
void perf_shader_wait(double ms) {
    if (!is_on() || ms < 1) return;
    shader_waits++; shader_wait_ms += ms;
    if (in_fight) { cur.shaders++; cur.shader_ms += ms; }
}
void perf_pipe_list(unsigned sum) { pipes_list = sum; InterlockedExchange(&pipes_told, 1); }
int perf_pipes_on(void) { return is_on() && fights_on && pipes_told; }
void perf_pipe_made(const PerfPipe *p) {
    if (!perf_pipes_on()) return;
    double ms = p->ms > 0 ? p->ms : 0;
    struct Pipes *q = &pipes_now;
    int listed = p->listed > 0, i = 0, whole = (int)(ms < 600000 ? ms + 0.5 : 600000);
    pipes_lock();
    q->made++; q->ms += ms;
    if (ms > q->max) q->max = ms;
    while (i < q->n && q->e[i].sum != p->sum) i++;
    if (i < q->n) { if (whole > q->e[i].ms) q->e[i].ms = whole; i = PIPES; }   /* (named already) */
    else if (i == PIPES) {   /* (no room: in place of the least useful one, if that is less so) */
        int last = 0;
        for (int k = 1; k < PIPES; k++) if (pipe_before(q, last, k)) last = k;
        if (listed != q->e[last].listed ? listed < q->e[last].listed : whole > q->e[last].ms) i = last;
    }
    if (i < PIPES) {
        q->e[i].sum = p->sum; q->e[i].outputs = p->outputs; q->e[i].vs = p->vs; q->e[i].ps = p->ps; q->e[i].listed = listed;
        q->e[i].ms = whole;
        snprintf(q->e[i].state, sizeof q->e[i].state, "%s", p->state);
        if (i == q->n) q->n++;
    }
    pipes_free();
}
/* hle_rb_core.c: a rollback's catch-up is done: depth frames run again, ms from its load to their end */
void perf_rb_catch(int depth, double ms) {
    if (!is_on()) return;
    rb_rollbacks++; rb_frames_again += (unsigned long long)(depth > 0 ? depth : 0);
    if ((unsigned)depth > rb_depth_max) rb_depth_max = (unsigned)depth;
    int b = (int)(ms / FT_STEP);
    rbt[b < 0 ? 0 : b >= FT_BUCKETS ? FT_BUCKETS - 1 : b]++;
    if (ms > 1000.0 / 60.0) rb_over++;
    if (in_fight) {
        cur.rollbacks++; cur.again_frames += (unsigned long long)(depth > 0 ? depth : 0);
        if ((unsigned)depth > cur.depth_max) cur.depth_max = (unsigned)depth;
        cur.rbt[b < 0 ? 0 : b >= FT_BUCKETS ? FT_BUCKETS - 1 : b]++;
        if (ms > 1000.0 / 60.0) cur.over++;
    }
}
/* hle_rb_core.c: an online match is set up, and what the two games' mods are (MOD_PLAY_UNKNOWN ..); and in the first fight that goes out of sync */
void perf_rb_mods(int word) { rb_mods[word & 3]++; }
void perf_rb_desync_mods(int word) { if (rb_desync_mods < 0) rb_desync_mods = word & 3; }
/* hle_rb_core.c: a rollback fight is over, with so many frames found different from the other game's */
void perf_rb_fight(int desyncs) {
    if (!is_on()) return;
    rb_fights++; rb_desyncs += (unsigned)(desyncs > 0 ? desyncs : 0);
}
