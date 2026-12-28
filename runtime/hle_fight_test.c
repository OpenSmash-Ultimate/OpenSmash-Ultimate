/* Fights in test runs (docs/TESTING-RUNS.md): SSBU_FIGHT_HASH, SSBU_DETERMINISTIC (SSBU_DET_OFF),
 * SSBU_FIXED_SEED, SSBU_DEBUG_MATCH, SSBU_DEBUG_MATCH_LIST and SSBU_DEBUG_END, ported from
 * ssbu-recomp (fighter_sdk/fighter_host.c, runtime/debug_mode.c; fight_test.h has their logic).
 * Each is off unless its variable is set, and the wraps here then only call the game's function;
 * so do the frame hooks', with nothing of this file registered on them.
 *
 * The fighters' frame line (lua2cpp::L2CFighterCommon::sys_line_system_control_fighter, which the
 * game runs for every fighter once a frame before its status scripts) and the frame end are
 * reached through the frame hooks (frame_hooks.h; hle_each_frame.c wraps both), which rollback
 * shares. The frame line's first call for a fighter is the first battle frame: SSBU_SEQ's mark
 * "fight", and the generators' fixed state. Calls since then are that fighter's fight frames,
 * which the hash log and the sequence's steps count.
 *
 * The wraps have no code signature yet (tools/recomp.py wrap-sig prints one, from the game).
 *
 * Not ported, as ssbu-recomp's research or online play: SSBU_FIGHT_HASH_WORK, the match seed of
 * its online rollback, SSBU_DEBUG_KEEP, _P34, _DUMP, _SCAN, _WATCH, _RESEARCH and the other dumps,
 * and the fighter kind numbers its log looked up in a bindings file. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>

#include "fight_test.h"
#include "frame_hooks.h"
#include "game_addr.h"
#include "host.h"
#include "input_seq.h"
#include "pad.h"
#include "perf_fight.h"

#define FD(s) "_ZN3app8lua_bind" s "EPNS_26BattleObjectModuleAccessorE"
#define FIGHTER_MANAGER "_ZN3lib9SingletonIN3app14FighterManagerEE9instance_E"

/* ---- calls into the game ----------------------------------------------------------------- */
/* An exported getter of a fighter's module accessor, x1 an int argument, on this thread's
 * context, which is put back after; a float result through *f. 0 when no module exports it. */
static u64 getter(Cpu *c, const char *name, u64 boma, u64 x1, float *f) {
    u64 fn = rt_symbol(name);
    if (!fn) return 0;
    Cpu saved = *c;
    c->x[0] = boma;
    c->x[1] = x1;
    memset(&c->v[0], 0, sizeof c->v[0]);
    rt_call(c, fn);
    u64 r = c->x[0];
    if (f) memcpy(f, &c->v[0], 4);
    *c = saved;
    return r;
}

/* A Lua constant's value, as lua2cpp_common gets its constants: lib::lua_bind_get_value<int> of the
 * XXH64 of the name, seed ~0 (as ssbu-recomp read it off the game). 1: found. */
static int lua_const(Cpu *c, const char *name, u64 *value) {
    u64 fn = rt_symbol("_ZN3lib18lua_bind_get_valueIiEEbmRT_");   /* bool (u64 key, int &) */
    if (!fn) return -1;
    Cpu saved = *c;
    u64 sp = (c->sp - 0x40) & ~15ull, out = sp + 0x20;   /* (below the caller's frame) */
    st32(out, 0);
    c->sp = sp;
    c->x[0] = fight_xxh64(name, strlen(name), ~0ull);
    c->x[1] = out;
    rt_call(c, fn);
    int found = (int)(c->x[0] & 1);
    *value = (u64)(i64)(i32)ld32(out);
    *c = saved;
    return found;
}

/* FIGHTER_INSTANCE_WORK_ID_INT_ENTRY_ID's value (ssbu-recomp itself read it from the constant table by an
 * index its build made). Not found: every line's e is -1, as there without the table. */
static int entry_work_id(Cpu *c, u64 *id) {
    static int state;   /* 0 not asked yet, 1 found, -1 not */
    static u64 value;
    if (!state) {
        static const char NAME[] = "FIGHTER_INSTANCE_WORK_ID_INT_ENTRY_ID";
        int r = lua_const(c, NAME, &value);
        state = r > 0 ? 1 : -1;
        if (state > 0) fprintf(stderr, "[fight] %s is %lld: the fighters' entry ids\n", NAME, (long long)value);
        else fprintf(stderr, "[fight] %s not found (lib::lua_bind_get_value<int>%s): e is -1 on every line\n", NAME,
                     r == 0 ? " said no" : " is not exported");
    }
    *id = value;
    return state > 0;
}

/* The game's FighterManager says a fight is on: its ready-go flag (impl + 0xd2). Any thread. */
static int ready_go(void);
int net_match_now(void);   /* (host.c) */
/* (gpu_overlay.c's ping badge: hidden while a fight is on) Read on the game's thread at each frame end and kept
 * here: the overlay runs on the presenting thread, which must not take the kernel's lock (kernel_read64) - the
 * game's thread holds it while it waits for the renderer, and the first try froze the game that way. */
static volatile LONG fight_flag;
/* (the frame line, below: a fight has ended since its fighters were listed - the next fighter seen starts the next fight) */
static volatile LONG fight_ended;
int game_fight_on(void) { return (int)fight_flag; }
/* The Controls screen (Options > Controls) and the stage editor have a test fight of their own, and leaving them does not clear the flag (hle_rb_core.c
 * net_leftover found it so): every menu after it read as a fight until the next one was loaded, the mouse gone from them
 * (2026-12-25). So a flag that came on in such a screen ends with it: once another scene is up it is
 * no fight, until the game clears it, as it loads one, and sets it anew. raw: the flag; now: ms; scene: the scene's name, ""
 * between two. The name is looked at ten times a second, and only for a flag's first five seconds or while it is that screen's. */
static int fight_of_a_scene(int raw, u64 now, void (*scene)(char name[32])) {
    static int here, over;   /* (which of the two it is; that screen has been left) */
    static const char *const of[2] = {"OptionButtonScene", "StageMakeEditScene"}, *const said_as[2] = {"Controls screen", "stage editor"};
    static u64 since, at;
    if (!raw) { since = 0; here = over = 0; return 0; }
    if (!since) { since = now ? now : 1; at = 0; }
    if (over) return 0;
    if ((here || now - since < 5000) && (!at || now - at >= 100)) {
        char name[32] = "";
        at = now ? now : 1;
        scene(name);
        int k = !strcmp(name, of[0]) ? 1 : !strcmp(name, of[1]) ? 2 : 0;
        if (k) here = k;
        else if (here && name[0]) {
            static int said;
            over = 1;
            if (said++ < 5) fprintf(stderr, "[fight] the %s's own fight is over: that screen was left for %s\n", said_as[here - 1], name);
            return 0;
        }
    }
    return 1;
}
void news_scene_name(char name[32]);   /* (gpu_news.c) */
int rb_ra_predicting(void);   /* (hle_rb_core.c: a run-ahead frame, thrown away at the load) */
/* The flag as a pre-release's test data takes it (debug_perf_session.c), and only that. The controls screen's test area
 * (stage 309, "settingstage" in the game's stage table) sets the ready-go flag too, and leaving the screen does not clear
 * it: the data had a fight of minutes, to the next match or the game's end. So there the scene is remembered, and once
 * it is another one the data's fight is over, until the game has cleared its flag. The scene record: gpu_news.c scene_now. */
#define CONTROLS_STAGE 309
#define SCENE_ROOT 0x710523cd78ull   /* (13.0.5) */
static int scene_name(u64 name[2]) {
    u64 q, x, p;
    return kernel_read64(SCENE_ROOT, &q) && q && kernel_read64(q + 0x20, &x) && x && kernel_read64(x + 0x60, &p) && p &&
           kernel_read64(p + 0x10, &name[0]) && kernel_read64(p + 0x18, &name[1]) && name[0];
}
/* A match left from its pause menu, or by a lost connection, leaves the flag set as well: it is still set on the character select
 * screen, until the next match (24/12). So for a fight of any kind the scene is looked at twice a second, and once it has been
 * another one for two seconds the flag is stale: the renderer's shader threads and cache saves go on (gpu_vk.c fight_now), and
 * so do the select screens' choices (below). The fight's scene seen again takes that back at once: a scene that only changes for a
 * while must not leave a real fight without its quiet - but not once the next match has been set up (game_fight_next). A scene that cannot be read says nothing. */
#define STALE_EVERY 30
#define STALE_TIMES 4
static volatile LONG flag_stale;
static volatile LONG stale_kept;   /* (a match has been set up since: the flag is the left one's until the game clears it) */
int game_fight_stale(void) { return (int)flag_stale; }   /* (any thread, any renderer, all systems: the flag is set, but its fight's scene has been left) */
/* (shaders_end below and hle_rb_core.c, the game's thread, any renderer) The next match reaches the scene the left one had while it loads, before the game clears the
 * flag: that is no fight coming back. */
void game_fight_next(void) { if (flag_stale) InterlockedExchange(&stale_kept, 1); }
/* SSBU_FIGHT_SCENE=0: the scene is not looked at, as before. */
static int stale_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_FIGHT_SCENE"); on = !(e && *e == '0'); }
    return on;
}
static void stale_look(int on) {
    static u32 frame, other;
    static u64 scene[2];
    u64 now[2];
    if (!stale_on()) return;
    if (!on) { frame = other = 0; scene[0] = 0; flag_stale = stale_kept = 0; return; }
    if (++frame % STALE_EVERY || !scene_name(now)) return;
    if (!scene[0]) { scene[0] = now[0]; scene[1] = now[1]; return; }
    if (now[0] == scene[0] && now[1] == scene[1]) {   /* (back in it: a fight after all) */
        other = 0;
        if (stale_kept) return;
        if (flag_stale) fprintf(stderr, "[fight] the match's scene is back: its fight counts again\n");
        flag_stale = 0;
        return;
    }
    if (flag_stale || ++other < STALE_TIMES) return;
    flag_stale = 1;
    fprintf(stderr, "[fight] the match was left with the game's ready-go still set (scene %.16s, now %.16s)\n", (const char *)scene, (const char *)now);
}
static void data_flag(int on) {
    static int was, test_area, left;
    static u64 scene[2];
    if (!on) left = test_area = 0;
    else if (!was && !left) {
        u32 stage = ld32(GAME_ADDR(MATCH_BLOCK) + 0x420);
        test_area = stage == CONTROLS_STAGE;
        scene[0] = scene[1] = 0;
        was = 1;
        perf_fight_flag(1, net_match_now(), stage);
    }
    if (test_area) {
        u64 now[2];
        if (scene_name(now)) {
            if (!scene[0]) { scene[0] = now[0]; scene[1] = now[1]; }
            else if (now[0] != scene[0] || now[1] != scene[1]) { left = 1; test_area = 0; }
        }
    }
    if (was && (!on || left)) { was = 0; perf_fight_flag(0, 0, ~0u); }
}
static void fight_flag_hook(Cpu *c, const u64 args[8], void *unused) {
    (void)c; (void)args; (void)unused;
    LONG on = fight_of_a_scene(ready_go(), GetTickCount64(), news_scene_name), was = InterlockedExchange(&fight_flag, on);
    stale_look((int)on);
    data_flag(on && !flag_stale);   /* (a pre-release's fight by fight, over too once its scene has been left; fight_flag, which the rest of the runtime reads, is the game's own) */
    /* (only a ready-go that stays cleared ends the fight: one cleared on a predicted frame, or by a "GAME!" a rollback
     * undoes, is set again at the next frame end and takes the end back) */
    if (rb_ra_predicting()) return;
    if (was && !on) InterlockedExchange(&fight_ended, 1);
    else if (!was && on) InterlockedExchange(&fight_ended, 0);
}
static int ready_go(void) {
    static u64 inst;
    u64 mgr, impl, word;
    if (!inst) inst = rt_symbol(FIGHTER_MANAGER);
    return inst && kernel_read64(inst, &mgr) && mgr && kernel_read64(mgr, &impl) && impl &&
           kernel_read64(impl + 0xd0, &word) && (word >> 16 & 0xff);
}

/* [[[root]]]: the 9 script random generators (fight_test.h), or 0 before there are any. */
static u64 rng_base(void) {
    u64 p = ld64(GAME_ADDR(SCRIPT_RNG_ROOT));
    if (p) p = ld64(p);
    if (p) p = ld64(p);
    return p;
}

/* ---- SSBU_FIGHT_HASH, SSBU_DETERMINISTIC --------------------------------------------------- */
static int hash_on, det, det_off;
static FILE *hash_out;
void (*fight_lat_status)(int st, unsigned long long mot);   /* (SSBU_LAT_TRACE, ipc_vi.c: the first fighter's status and motion) */
static u64 hash_run = FIGHT_FNV_BASIS;
static struct { u64 boma; int entry; volatile long long frame; } fighters[8];
static volatile int fighter_count;
static FightDrops drops;
static FightSteps steps;

/* The game's global xorshift128 (13.0.5 0x71052391c0, the one rollback's handshake seeds: hle_rb_core.c
 * net_seed_global): how often the menus draw from it depends on timing, so two runs set up alike started
 * their fights from different states (the starting sides, the CPU players). SSBU_DETERMINISTIC sets it when
 * the match is set up (the record builder, with SSBU_DEBUG_MATCH) and again at the fight's first frame. */
static void global_rng_fixed(const char *when) {
    static const u32 fixed[4] = {0x5eed0001u, 0x9e3779b9u, 0x7f4a7c15u, 0x94d049bbu};
    for (int k = 0; k < 4; k++) st32(0x71052391c0ull + 4ull * k, fixed[k]);
    fprintf(stderr, "[fight] SSBU_DETERMINISTIC: the game's global generator set to a fixed state (%s)\n", when);
}
/* What a networked match's host sends for the stage besides the rules (hle_rb_core.c, STAGE_SEED and STAGE_HIST): the
 * stage's own seed and the history its variations are picked from. Both came from the menus: two runs of one fight on a
 * stage that changes (Kalos Pokemon League) went apart at its first change, some 16 s in. */
static void stage_seed_fixed(void) {
    fprintf(stderr, "[fight] SSBU_DETERMINISTIC: the stage's seed (%08x from the menus) and history set to a fixed state\n", ld32(0x710530e380ull));
    st32(0x710530e380ull, 0x5eed0001u);
    for (u32 k = 0; k < 0x60; k++) st8(0x71050c6ad0ull + k, 0);
}

/* (each fight of the process: SSBU_SEQ's "fight" mark, raised at the first, stays raised; "fight:<n>" is the n-th's) */
static int fights_seen;
static void first_battle_frame(int entry) {
    u64 rb = rng_base();
    char nth[24];
    snprintf(nth, sizeof nth, "fight:%d", ++fights_seen);
    fprintf(stderr, "[fight] first battle frame (fighter entry %d); input marks \"fight\" and \"%s\" raised; script random generators at %llx\n",
            entry, nth, (unsigned long long)rb);
    if (rb) {
        fprintf(stderr, "[fight] generators before:");
        for (int i = 0; i < FIGHT_RNGS; i++) fprintf(stderr, " %08x.%u", ld32(rb + 0x14ull * i + 12), ld32(rb + 0x14ull * i + 16));
        fprintf(stderr, "\n");
    }
    if (det && !(det_off & DET_OFF_RNG) && rb) {
        u32 w[FIGHT_RNG_WORDS];
        fight_rng_fixed(w);
        for (int i = 0; i < FIGHT_RNG_WORDS; i++) st32(rb + 4ull * i, w[i]);
        fprintf(stderr, "[fight] SSBU_DETERMINISTIC: the 9 script random generators set to a fixed state, counters 0\n");
    }
    if (det && !(det_off & DET_OFF_RNG)) global_rng_fixed("at the fight");
    input_seq_mark("fight");
    input_seq_mark(nth);
}


/* ---- SSBU_DEBUG_FINAL ------------------------------------------------------------------- */
/* SSBU_DEBUG_FINAL=<first>[,<every>]: one fighter at a time, in turn (the first fighter at fight frame <first>, the next
 * <every> frames later - 600 without it - and so on, round again after the last), its
 * FIGHTER_INSTANCE_WORK_ID_FLAG_FINAL turned on (WorkModule::on_flag: what breaking a Smash Ball gives) and its status
 * asked to be FIGHTER_STATUS_KIND_FINAL (StatusModule::change_status_request_from_script): its Final Smash, as
 * ssbu-recomp's SSBU_FIGHTER_DEBUG "final" then "status". The flag alone left the next neutral special a neutral
 * special (measured). For the pipeline sweep (tools/dev/pipeline_sweep.py): every fighter's Final Smash drawn. In turn,
 * not all at once (2026-11-12): forced on every fighter at the same frame (which a normal match never does) the scripts
 * broke - Dark Samus', Mega Man's and Isabelle's at the same frame stopped the game (svcBreak in a Mega Man status
 * script, at the second round), the same match without them played to its end. */
static long long final_first, final_every;
static void give_final(Cpu *c, u64 boma, int entry, long long f) {
    static int state;   /* 0 not asked yet, 1 found, -1 not */
    static u64 flag, kind;
    if (!state) {
        state = lua_const(c, "FIGHTER_INSTANCE_WORK_ID_FLAG_FINAL", &flag) > 0 && lua_const(c, "FIGHTER_STATUS_KIND_FINAL", &kind) > 0 ? 1 : -1;
        fprintf(stderr, "[fight] SSBU_DEBUG_FINAL: FIGHTER_INSTANCE_WORK_ID_FLAG_FINAL %lld, FIGHTER_STATUS_KIND_FINAL %#llx%s\n",
                (long long)flag, (unsigned long long)kind, state > 0 ? "" : " (not found: off)");
    }
    if (state < 0) return;
    getter(c, FD("24WorkModule__on_flag_impl") "i", boma, flag, NULL);
    u64 fn = rt_symbol(FD("52StatusModule__change_status_request_from_script_impl") "ib");
    if (fn) {
        Cpu saved = *c;
        c->x[0] = boma; c->x[1] = kind; c->x[2] = 1;
        rt_call(c, fn);
        *c = saved;
    }
    fprintf(stderr, "[fight] SSBU_DEBUG_FINAL: fighter entry %d has its Final Smash at its fight frame %lld%s\n", entry, f,
            fn ? "" : " (no StatusModule::change_status_request_from_script: the flag alone)");
}

/* At the entry of a fighter's frame line (x0 = the agent; agent + 0x40 = its module accessor,
 * whose word + 8 has the category in its top 4 bits, 0 for a fighter). */
/* (run-ahead, hle_rb_core.c: a predicted frame, thrown away at the load, is no fight frame: neither counted for
 * SSBU_SEQ's steps nor in the hash log, which then reads as a run without run-ahead) */
int rb_ra_predicting(void);
static void frame_line(Cpu *c) {
    if (rb_ra_predicting()) return;
    u64 agent = c->x[0], boma = agent ? ld64(agent + 0x40) : 0;
    if (!boma || ld32(boma + 8) >> 28 != 0) return;
    int k = 0;
    while (k < fighter_count && fighters[k].boma != boma) k++;
    if (k == fighter_count) {
        /* (a fighter added under the lock: two threads' new fighters at once must not take one slot, nor one of them
         * land in the list the other just started again) */
        static SRWLOCK adding = SRWLOCK_INIT;
        AcquireSRWLockExclusive(&adding);
        k = 0;
        while (k < fighter_count && fighters[k].boma != boma) k++;
        int added = k == fighter_count;
        if (added) {
            /* A fighter not seen yet after a fight ended (its ready-go cleared): the next fight - the next match of
             * the process, a sudden death. The list starts again, so that fight has its first battle frame too (the
             * "fight" marks, the fixed generators) and its frames count from 1. (Before, the list kept the first
             * fight's fighters: a second fight never raised "fight", and the ninth fighter of a run had no lines.) */
            if (fight_ended && InterlockedExchange(&fight_ended, 0)) k = fighter_count = 0;
            if (k == 8) { ReleaseSRWLockExclusive(&adding); return; }
            fighters[k].boma = boma;
            fighters[k].frame = 0;
            fighters[k].entry = -1;
            fighter_count = k + 1;
        }
        ReleaseSRWLockExclusive(&adding);
        if (added) {
            u64 id;
            if (entry_work_id(c, &id)) fighters[k].entry = (int)getter(c, FD("24WorkModule__get_int_impl") "i", boma, id, NULL);
            if (k == 0) first_battle_frame(fighters[k].entry);
        }
    }
    FightFrame fr = {++fighters[k].frame, fighters[k].entry};
    if (final_first && fr.f >= final_first) {   /* (one fighter at a time, in turn: SSBU_DEBUG_FINAL above) */
        long long gap = final_every ? final_every : 600, t = fr.f - final_first - (long long)k * gap;
        if (t >= 0 && t % (gap * fighter_count) == 0) give_final(c, boma, fighters[k].entry, fr.f);
    }
    if (!hash_out) return;
    fr.st = (int)getter(c, FD("30StatusModule__status_kind_impl"), boma, 0, NULL);
    fr.mot = getter(c, FD("30MotionModule__motion_kind_impl"), boma, 0, NULL);
    if (k == 0 && fight_lat_status) fight_lat_status(fr.st, fr.mot);   /* (SSBU_LAT_TRACE: ipc_vi.c sets it) */
    getter(c, FD("24MotionModule__frame_impl"), boma, 0, &fr.mf);
    getter(c, FD("25PostureModule__pos_x_impl"), boma, 0, &fr.x);
    getter(c, FD("25PostureModule__pos_y_impl"), boma, 0, &fr.y);
    getter(c, FD("25DamageModule__damage_impl") "i", boma, 0, &fr.dmg);
    u64 rb = rng_base();
    u32 w[FIGHT_RNG_WORDS];
    for (int i = 0; rb && i < FIGHT_RNG_WORDS; i++) w[i] = ld32(rb + 4ull * i);
    fight_rng_sum(rb ? w : NULL, &fr.rngcalls, &fr.rh);
    char line[512];   /* (room to spare: the longest line is FIGHT_LINE_MAX bytes) */
    int n = fight_hash_line(line, sizeof line, &hash_run, &fr);
    fwrite(line, 1, (size_t)n, hash_out);
    /* A file is written out every 64 fight frames; the standard output each line at once. The
     * log's other lines go to the same file there (2>&1), and on Windows the standard output is
     * not line-buffered: a line its buffer kept half of would get another line in its middle,
     * and fight_hash_diff would leave it out. */
    if (hash_out == stdout || (fr.f & 63) == 0) fflush(hash_out);
    if (k == 0 && fr.f % 300 == 0 && rb) {   /* which generators are drawn from */
        fprintf(stderr, "[fight] frame %lld: generator calls", fr.f);
        for (int i = 0; i < FIGHT_RNGS; i++) fprintf(stderr, " %u", w[5 * i + 4]);
        fprintf(stderr, "; polls that saw 0 / 1 / 2 / 3+ new fight frames: %lld %lld %lld %lld; frame ends %lld, of them %lld reported "
                "dropped refreshes (%lld in all)\n", steps.hist[0], steps.hist[1], steps.hist[2], steps.hist[3], drops.frame_ends,
                drops.calls, drops.frames);
    }
}

/* Before the frame line (registered with SSBU_FIGHT_HASH or SSBU_DETERMINISTIC). */
static void frame_line_hook(Cpu *c, const u64 args[8], void *unused) {
    (void)args; (void)unused;
    frame_line(c);
}

/* After the frame end (FRAME_END), which reports "dropped" refreshes through its third argument,
 * result 0xF0044007 / 0xF0044005 through its first (hle_each_frame.c), and the game then runs that
 * many extra logic frames on the same pad sample. When the counting thread ran is wall time, so
 * SSBU_DETERMINISTIC clears the report after the call (ssbu-recomp's reading of the game).
 * (Registered with SSBU_DETERMINISTIC.) */
static void frame_end_hook(Cpu *c, const u64 args[8], void *unused) {
    (void)c; (void)unused;
    u64 result = args[0], count = args[2];
    fight_frame_end(&drops, count ? P(u8, count) : NULL, result ? P(u8, result) : NULL, det_off & DET_OFF_DROPS);
}

/* SSBU_SEQ's ticks at each of player 1's polls: the fight frames of the first fighter since the
 * last poll, so that the sequence's place is a function of the fight frame alone (ssbu-recomp
 * measured the frame line at 510 and 605 calls in two runs over the same 462 polls). */
static int seq_steps(void) {
    if (!fighter_count) return 1;
    return (int)fight_steps(&steps, fighters[0].frame, ready_go());
}

/* The first fighter's fight frame, as SSBU_FIGHT_HASH's lines number it (0: no fight seen). For
 * SSBU_DEBUG_CAM_TRACE (host.c), whose lines join the hash log's on it. */
long long fight_test_frame0(void) { return fighter_count ? fighters[0].frame : 0; }

/* ---- SSBU_FIXED_SEED -------------------------------------------------------------------- */
static int fixed_on;
static u64 fixed_state;
static SRWLOCK fixed_lock = SRWLOCK_INIT;
static long fixed_calls;

/* A clock read the game turns into a random seed: ssbu-recomp found these by their return
 * addresses, each followed by a generator's set-up. The time of day's too (hle_env.c). Each
 * one's first time is logged. */
int test_fixed_clock(u64 lr) {
    static volatile LONG seen;   /* (the game reads the tick on many threads: one of them logs it) */
    if (!fixed_on) return 0;
    const u64 at[4] = {GAME_ADDR(CLOCK_READ_1), GAME_ADDR(CLOCK_READ_2), GAME_ADDR(CLOCK_READ_3), GAME_ADDR(CLOCK_READ_4)};
    for (int i = 0; i < 4; i++)
        if (lr == at[i]) {
            if (!(InterlockedOr(&seen, 1 << i) & (1 << i)))
                fprintf(stderr, "[fight] fixed seed: the clock read at %llx gave the constant\n", (unsigned long long)lr);
            return 1;
        }
    return 0;
}
/* Random bytes from the seed's stream instead; 0 when off. The first 16 calls are logged. */
int test_fixed_random(u64 buffer, u64 size, const char *who, u64 caller) {
    if (!fixed_on) return 0;
    AcquireSRWLockExclusive(&fixed_lock);
    fixed_fill(&fixed_state, P(u8, buffer), size);
    long n = ++fixed_calls;
    ReleaseSRWLockExclusive(&fixed_lock);
    if (n <= 16) fprintf(stderr, "[fight] fixed seed: %s call %ld, %llu bytes, caller %llx\n", who, n, (unsigned long long)size,
                         (unsigned long long)caller);
    return 1;
}

HLE_WRAP_EXPORT(_ZN2nn2os13GetSystemTickEv) {
    if (test_fixed_clock(c->x[30])) { c->x[0] = FIXED_TICK; return; }
    orig(c);
}
HLE_WRAP_EXPORT(nnosGetSystemTick) {
    if (test_fixed_clock(c->x[30])) { c->x[0] = FIXED_TICK; return; }
    orig(c);
}
HLE_WRAP_EXPORT(_ZN2nn2os19GenerateRandomBytesEPvm) {
    if (test_fixed_random(c->x[0], c->x[1], "nn::os::GenerateRandomBytes", c->x[30] - 4)) return;
    orig(c);
}

/* ---- SSBU_DEBUG_MATCH, SSBU_DEBUG_MATCH_LIST --------------------------------------------- */
static DebugMatch match;
static int match_on, match_fight;
static FILE *match_list;
static u8 match_p2[DM_STATE];   /* player 2's state as changed: players 3 and 4 copy it */
static int match_p2_ok;

/* The current stage choice (three entries of 0x20 bytes, the index of the current one apart). */
static u64 stage_choice(void) {
    u32 cur = ld32(GAME_ADDR(STAGE_CHOICE_INDEX));
    return GAME_ADDR(STAGE_CHOICES) + 0x20ull * (cur < 3 ? cur : 0);
}

/* The record builder (PLAYER_RECORD_BUILDER): one player's choice on the select screens (a
 * panel state, x0) into that player's record of the match block (x3); x1 the player. Through its
 * frame hook (hle_each_frame.c holds the wrap: rollback netplay needs the function too),
 * registered while a debug match is on. Called on the game's main thread, one player at a time:
 * what the panel was is kept here between the two halves. */
int input_seq2_on(void);   /* (hle_hid.c) */
int net_match_on(void);    /* (hle_rb_core.c: a networked match is set up or under way) */
static u64 record_was;
static u32 record_type_was;
static void record_before(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    u64 st = args[0];
    int idx = (int)args[1];
    u64 was = ld64(st + 0x88);
    u32 type_was = ld32(st + 0x78);
    if (idx == 0 && dm_next(&match, match_list)) {
        match_fight++;
        fprintf(stderr, "[fight] SSBU_DEBUG_MATCH_LIST: match %d\n", match_fight);
    }
    if (idx == 0 && det && !(det_off & DET_OFF_RNG)) { global_rng_fixed("the match set-up"); if (!net_match_on()) stage_seed_fixed(); }
    u32 tag_was = ld32(st + 0x214);
    DebugMatch m = match;
    /* (a networked match: every game plays each player with the tag agreed in the handshake, hle_rb_core.c's record hook
     * just before this one; a tag of this PC's list set here would be this game's alone - the peers would differ) */
    if (idx >= 0 && idx < 4 && m.tag[idx] >= 0 && net_match_on()) {
        fprintf(stderr, "[fight] debug match: tag%d ignored in a networked match (its tags come from the handshake)\n", idx + 1);
        m.tag[idx] = -1;
    }
    type_was = dm_player(&m, idx, P(u8, st), type_was, match_p2_ok ? match_p2 : NULL);
    if (idx >= 0 && idx < 4 && m.tag[idx] >= 0)   /* (#152: the name tag the screens left, and the one played: + 0x214 its slot + 1) */
        fprintf(stderr, "[fight] debug match: player %d: name tag %u from the screens, %u played (human panel %u)\n", idx, tag_was,
                ld32(st + 0x214), (unsigned)ld8(st + 0x450));
    if (idx == 0) {
        u64 sel = stage_choice(), block = GAME_ADDR(MATCH_BLOCK);
        fprintf(stderr, "[fight] debug match: the screens' stage choice: ui_stage %llx form %u, hazards %u; rule: stock %u, item appear %u\n",
                (unsigned long long)ld64(sel), ld32(sel + 8), ld8(GAME_ADDR(STAGE_HAZARDS)), ld8(block + 0x4c), ld32(block + 0x54));
        dm_stage(&match, P(u8, sel), P(u8, GAME_ADDR(STAGE_HAZARDS)), P(u8, block + 0x54));
        if (match.time > 0) st32(block + 0x48, (u32)match.time * 3600);   /* (the time limit, in frames: 25200 is 7 minutes) */
    }
    /* A human player 2 plays on controller slot 2 when something drives it: SSBU_SEQ2's sequence, else a pad
     * connected there (a remap test's scripted pad, tools/dev/fakexi.c). Set as a controller that joined the
     * panel: + 0x210 the controller slot, + 0x450 a human's panel (hle_rb_core.c) */
    if (idx == 1 && ld32(st + 0x78) == 0) {
        PadState pad;
        const char *by = input_seq2_on() ? "SSBU_SEQ2" : pad_get(1, &pad) ? "the pad connected there" : NULL;
        if (by) {
            st32(st + 0x210, 1); st8(st + 0x450, 1);
            fprintf(stderr, "[fight] debug match: player 2 is human on controller slot 2 (%s)\n", by);
        }
    }
    if (idx == 1) { memcpy(match_p2, P(u8, st), DM_STATE); match_p2_ok = 1; }
    record_was = was;
    record_type_was = type_was;
}
static void record_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    u64 rec = args[3];
    int idx = (int)args[1];
    fprintf(stderr, "[fight] debug match: player %d: screen choice %llx type %u -> record: ui_chara %llx, fighter kind %d, type %u, "
            "colour %u, cpu level %u\n", idx, (unsigned long long)record_was, record_type_was, (unsigned long long)ld64(rec), (int)(i8)ld8(rec + 8),
            ld8(rec + 0xa), ld8(rec + 0x19), ld8(rec + 0x79));
}

/* ---- SSBU_DEBUG_END --------------------------------------------------------------------- */
static long long end_limit, shown;
static int fights;
static DebugEnd end;
static volatile long long end_fired, end_count;

#ifndef _WIN32
void rt_upnp_remove(void);   /* (linux/upnp.c: the netplay relay's port mapping, if it made one) */
#endif
/* As the window's close button ends the game (gpu_d3d11.c, linux/window.c, macos/window.m), the
 * hash log written out first: ExitProcess, which runs no atexit handlers or libraries' destructors
 * under the game's threads, still running mid-fight (on Linux the shim's is fflush and _exit). */
static DWORD WINAPI end_watch(LPVOID unused) {
    (void)unused;
    while (!end_fired) Sleep(5);
    fprintf(stderr, "[fight] SSBU_DEBUG_END: %lld fight frames at frame %lld shown: the run ends\n", end_count, end_fired);
    if (hash_out) fflush(hash_out);
    fflush(NULL);
#ifndef _WIN32
    rt_upnp_remove();
#endif
    ExitProcess(0);
    return 0;
}

/* The vsync thread, at each frame shown (ipc_vi.c): the fight frames SSBU_DEBUG_END counts, and
 * the debug match's line when a fight starts. */
volatile long long test_fight_frame;   /* the current fight's frame (0 outside fights): SSBU_CAPTURE_FROM / _TO */
void test_fight_presented(void) {
    if (!end_limit && !match_on) return;
    shown++;
    int ended;
    long long n = dm_end_frame(&end, ready_go(), &ended);
    test_fight_frame = n;
    if (ended) fprintf(stderr, "[fight] fight off (the game's ready-go cleared) at frame %lld shown, after %lld fight frames\n", shown, end.frames);
    if (n == 1) {
        u64 block = GAME_ADDR(MATCH_BLOCK), sel = stage_choice();
        fprintf(stderr, "[fight] fight %d on (the game's ready-go) at frame %lld shown: p1 kind %d, p2 kind %d type %u cpu power %u | stage id %x, "
                "ui_stage %llx form %u, hazards %u | rule: stock %u, item appear %u\n", ++fights, shown, (int)(i8)ld8(block + 0x588),
                (int)(i8)ld8(block + 0x588 + 0x260), ld8(block + 0x580 + 0x260 + 0xa), ld8(block + 0x580 + 0x260 + 0x79), ld32(block + 0x420),
                (unsigned long long)ld64(sel), ld32(sel + 8), ld8(GAME_ADDR(STAGE_HAZARDS)), ld8(block + 0x4c), ld32(block + 0x54));
    }
    if (end_limit && n >= end_limit && !end_fired) { end_count = n; end_fired = shown; }
}

/* ---- the match's GPU pipelines (gpu_vk.c's warm start groups) ------------------------------------ */
/* As each player's record is built (always, not only in debug matches): its fighter's pipelines, and with the first
 * player's the stage's, are made before every other group the warm start has left (gfx_match_want); at the next frame
 * end, before the match loads, the game waits for them (gfx_match_wait) - on a first start, where the driver compiles each
 * pipeline from nothing, a longer wait on the select screen instead of compiles during the fight. (Not at the fight's first
 * frame line: the stage and the fighters' entrances are drawn before it.) After the debug match's own record hook (an
 * inner order: its fighters and stage are the ones set). The human players' fighters and the stage are also counted for the
 * next starts, whose warm start makes the most played ones first (gfx_warm_hint pick 1: record + 0xa, the type, 0 a human);
 * and outside fights each frame end looks at the stage screen's choice (STAGE_CHOICES' entry in use, 0x69 << 56 | hash40
 * once one is chosen): a new one has its pipelines made next (gfx_warm_hint pick 0), before the match is set up. */
void gfx_match_want(unsigned long long key, int first);   /* gpu_backend.c */
void gfx_match_wait(void);
void gfx_warm_hint(unsigned long long key, int pick);
static volatile LONG shaders_pending;
static u64 shaders_stage_seen;
/* (hle_skyline.c ui_path: the game asks for a fighter's picture) A fighter under a select screen's cursor has its pictures
 * asked in a burst of its own, within a frame; the screen's grid asks for every fighter's at once. So the few fighters of
 * one frame are the ones being looked at: their pipelines are made next, seconds before the match is set up
 * (shaders_end). SSBU_CSS_LOG=1 lists what is asked. Any thread; nothing in a fight. */
#define PICTURE_GRID 6   /* (more fighters than this in a frame: the grid) */
static u64 pictures[PICTURE_GRID];
static volatile LONG pictures_n;
void shaders_picture(unsigned long long chara, unsigned colour, unsigned kind) {
    static int say = -1;
    if (fight_flag && !flag_stale) return;
    if (say < 0) { const char *e = getenv("SSBU_CSS_LOG"); say = e && *e && *e != '0'; }
    if (say) fprintf(stderr, "[css] picture asked: fighter %010llx colour %u kind %u\n", chara, colour, kind);
    if (kind != 1 || !chara) return;
    LONG n = pictures_n;
    for (LONG i = 0; i < n && i < PICTURE_GRID; i++)
        if (pictures[i] == chara) return;
    n = InterlockedIncrement(&pictures_n) - 1;
    if (n < PICTURE_GRID) pictures[n] = chara;
}
static void pictures_hint(void) {   /* (the frame end) */
    LONG n = InterlockedExchange(&pictures_n, 0);
    static int on = -1;
    if (on < 0) {   /* (either 0: not told, as before) */
        const char *e = getenv("SSBU_CSS_HINT"), *b = getenv("SSBU_SHADER_BACKGROUND");
        on = !(e && *e == '0') && !(b && *b == '0');
    }
    for (LONG i = n; on && n <= PICTURE_GRID && i-- > 0;) gfx_warm_hint(pictures[i], 0);   /* (the one asked first last: the newest choice goes first, the one left behind after it) */
}
static void shaders_record(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    int idx = (int)args[1];
    u64 rec = args[3];
    if (idx == 0) {
        u64 stage = ld64(stage_choice()) & 0xFFFFFFFFFFull;
        gfx_match_want(stage, 1);
        gfx_warm_hint(stage, 1);
        shaders_stage_seen = stage;
    }
    if (rec && (i8)ld8(rec + 8) >= 0) {
        gfx_match_want(ld64(rec) & 0xFFFFFFFFFFull, 0);
        if (ld8(rec + 0xa) == 0) gfx_warm_hint(ld64(rec) & 0xFFFFFFFFFFull, 1);
    }
    perf_fight_setup(idx, rec && (i8)ld8(rec + 8) >= 0 ? ld64(rec) & 0xFFFFFFFFFFull : 0, ld64(stage_choice()) & 0xFFFFFFFFFFull);
    InterlockedExchange(&shaders_pending, 1);
}
static void shaders_end(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    if (shaders_pending && InterlockedExchange(&shaders_pending, 0)) { game_fight_next(); gfx_match_wait(); }
    else if (!fight_flag || flag_stale) {
        if (pictures_n) pictures_hint();
        u64 choice = ld64(stage_choice());
        if (choice >> 56 == 0x69 && (choice & 0xFFFFFFFFFFull) != shaders_stage_seen) {
            shaders_stage_seen = choice & 0xFFFFFFFFFFull;
            gfx_warm_hint(shaders_stage_seen, 0);
        }
    }
}

/* ---- start --------------------------------------------------------------------------------- */
/* (main, before the game runs) */
void test_fight_start(void) {
    const char *h = getenv("SSBU_FIGHT_HASH"), *d = getenv("SSBU_DETERMINISTIC"), *o = getenv("SSBU_DET_OFF");
    const char *m = getenv("SSBU_DEBUG_MATCH"), *list = getenv("SSBU_DEBUG_MATCH_LIST");
    u64 n;
    if (m && !*m) m = NULL;   /* (set but empty: unset, as for the others) */
    if (list && !*list) list = NULL;
    det = d && d[0] && d[0] != '0';
    det_off = o ? atoi(o) : 0;
    if (h && h[0] && h[0] != '0') {
        hash_out = !strcmp(h, "1") ? stdout : fopen(h, "w");
        hash_on = hash_out != NULL;
        if (!hash_on) fprintf(stderr, "[fight] SSBU_FIGHT_HASH: cannot write %s\n", h);
    }
    const char *fin = getenv("SSBU_DEBUG_FINAL");
    if (fin && *fin && (final_first = strtoll(fin, NULL, 10)) > 0) {
        const char *comma = strchr(fin, ',');
        final_every = comma ? strtoll(comma + 1, NULL, 10) : 0;
        fprintf(stderr, "[fight] SSBU_DEBUG_FINAL: the fighters' Final Smashes in turn, the first at fight frame %lld, then one every %lld\n", final_first, final_every ? final_every : 600);
    } else final_first = 0;
    /* (SSBU_SEQ: its "fight" mark is raised at the first battle frame, so the line is watched for it too - without the
     * hash or the deterministic mode a sequence's @fight waited for ever) */
    if (hash_on || det || final_first || input_seq_on()) {
        fprintf(stderr, "[fight] SSBU_FIGHT_HASH %s, SSBU_DETERMINISTIC %d (off mask %d)%s: the fighters' frame line is watched\n",
                hash_on ? "on" : "off", det, det_off, input_seq_on() ? ", SSBU_SEQ's fight mark" : "");
        frame_hook_add(FRAME_HOOK_LINE, FRAME_ORDER_FIGHT_TEST, frame_line_hook, NULL, NULL);
    }
    if (det) frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_FIGHT_TEST, NULL, frame_end_hook, NULL);
    frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_FIGHT_TEST, NULL, fight_flag_hook, NULL);   /* (game_fight_on, always) */
    { int results_fighter_key(uint64_t ui_chara, char *out, size_t cap); perf_fight_keys((int (*)(unsigned long long, char *, size_t))results_fighter_key); }   /* (net_results.c) */
    frame_hook_add(FRAME_HOOK_RECORD, FRAME_ORDER_FIGHT_TEST + 50, NULL, shaders_record, NULL);   /* (the match's pipelines, always) */
    frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_FIGHT_TEST + 50, NULL, shaders_end, NULL);
    if (det && !(det_off & DET_OFF_STEPS)) input_seq_set_steps(seq_steps);
    if (fixed_seed_parse(getenv("SSBU_FIXED_SEED"), &n)) {
        fixed_on = 1;
        fixed_state = fixed_stream(n);
        fprintf(stderr, "[fight] SSBU_FIXED_SEED %llu: the clock reads at %llx, %llx, %llx, %llx give a constant; random bytes from the seed\n",
                (unsigned long long)n, (unsigned long long)GAME_ADDR(CLOCK_READ_1), (unsigned long long)GAME_ADDR(CLOCK_READ_2),
                (unsigned long long)GAME_ADDR(CLOCK_READ_3), (unsigned long long)GAME_ADDR(CLOCK_READ_4));
    }
    dm_init(&match);
    if (list && !(match_list = fopen(list, "r"))) fprintf(stderr, "[fight] SSBU_DEBUG_MATCH_LIST: cannot open %s\n", list);
    if (m) dm_parse(&match, m);
    match_on = m || match_list;
    if (match_on) fprintf(stderr, "[fight] debug match: %s%s%s\n", m ? m : "", m && match_list ? ", then " : "", match_list ? list : "");
    if (match_on) frame_hook_add(FRAME_HOOK_RECORD, FRAME_ORDER_FIGHT_TEST, record_before, record_after, NULL);
    if ((end_limit = dm_end_parse(getenv("SSBU_DEBUG_END")))) {
        fprintf(stderr, "[fight] SSBU_DEBUG_END: the run ends after %lld fight frames\n", end_limit);
        CloseHandle(CreateThread(NULL, 0, end_watch, NULL, 0, NULL));
    }
}
