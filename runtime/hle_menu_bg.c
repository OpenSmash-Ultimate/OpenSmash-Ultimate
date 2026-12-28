/* The menus' moving backgrounds at their own speed (2026-12-23): Settings > Theme, "Menu background
 * speed" (display.ini menu_background_speed, in percent of the console's): only the backgrounds, only in menus - never in
 * a fight. (The animations' speed no longer goes with the frame rate, 2026-12-26: hle_ui_speed.c.)
 *
 * What moves them (13.0.5; main.reloc.bin and the menus' own scripts read, 2026-12-23) - two things:
 *   - the script "menu/common/com_bg_anim", one for all the menus: each menu's script loads it (UiScriptPlayer.require,
 *     main+0x3374fe0: x0 the Lua state, x1 the scripts' folder, the name on its stack; the module's table left there) and
 *     calls its update once a logic frame, 60 a second. Here that update is put behind one of ours, which lets it run only as
 *     often as the percentage says. What is shown goes on evenly at every picture, a little behind the runs: the panes it moved
 *     are laid out between the places the last four runs gave them (host.c pane_calc asks menu_bg_pane), so slow is smooth
 *     and not in steps. (Until 2026-12-26 the script was taken to run once a picture: at 240 what is shown stood still from
 *     one logic frame to the next, and one picture in four was not laid out between at all - below 95% it jittered.)
 *   - animations of the layouts themselves (the character select's drifting art, the streaks of light on both selects,
 *     the Spirits background): main+0x3797460 moves one on, s0 by how many of its frames. Its name is in the layout's
 *     file, in the block before its keys (x0 +0x18 -> "pai1", before it "pat1": +0xc where its name is).
 * The panes the script moves are not known by name: they are those that change when it ran and never when it did not. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "settings.h"

int game_fight_on(void);   /* (hle_fight_test.c) */
const char *display_ini_path(void);
enum { BG_LEAST = 5 };
static int bg_held(int p) { return p < BG_LEAST ? BG_LEAST : p > 100 ? 100 : p; }

static volatile int bg_pct = -1;
int menu_bg_speed(void) {
    if (bg_pct < 0) {
        char v[16] = "";
        int p = 100;
        if (settings_ini_get(display_ini_path(), NULL, "menu_background_speed", v, sizeof v) && *v) p = atoi(v);
        bg_pct = bg_held(p);
    }
    return bg_pct;
}
void menu_bg_speed_set(int p) { bg_pct = bg_held(p); }

extern volatile float rt_ui_step;   /* (hle_frame_rate.c: the part of a logic frame a picture stands for) */
enum { BG_GONE = 30 };   /* (pictures without a call: no menu with the script is up. A logic frame is 6 at most, at 360) */
static u32 bg_pass = 1, bg_called, bg_runs, bg_calls;   /* (pictures; the one the script was last called in; how often it ran, and was called) */
static int bg_run;                                      /* (it runs in this picture) */
static float bg_behind;                                 /* (how many runs behind the last one what is shown is: 0 to 2.3) */
static int bg_up(void) { return bg_pass - bg_called < BG_GONE; }
void menu_bg_frame(void) {                              /* (host.c, each picture's end) */
    bg_pass++;
    bg_behind -= (float)menu_bg_speed() / 100 * rt_ui_step;
    if (bg_behind < 0 || !bg_up()) bg_behind = 0;
}
/* the script is called: does it run in this picture (every call of one picture the same). It runs when what is shown would
 * get to its last run before the next call - and a third of a frame more, for a late picture */
static int bg_due(void) {
    if (bg_called == bg_pass) return bg_run;
    float p = (float)menu_bg_speed() / 100;
    if (p >= 1 || !bg_up()) { bg_behind = 0; bg_run = 1; }   /* (a menu just opened: drawn as it starts) */
    else {
        bg_run = bg_behind < p + 0.3f;
        if (bg_run) bg_behind += 1;
    }
    bg_called = bg_pass;
    bg_calls++;
    if (bg_run) bg_runs++;
    return bg_run;
}

/* ---- the script ---- (the game's Lua is 5.3 with values of 16 bytes: +0 the value, +8 its type) */
#define L_TOP 0x10
#define L_GLOBAL 0x18
#define L_CI 0x20
enum { T_TABLE = 0x45, T_LUA = 0x46, T_CFUNC = 0x16 };
#define OURS "opensmash_update"
static u64 bg_update_at;
static GuestFn *require_orig, *anim_orig;
/* a call from inside one: every register as it was after. b: a short text or two values, on the game's own stack */
static void lua(Cpu *c, u64 fn, u64 L, u64 a, const void *b, size_t n, int b_first) {
    Cpu was = *c;
    c->sp = (c->sp - 0x100) & ~15ull;
    u64 at = c->sp + 0x20;
    for (size_t i = 0; i < n; i++) st8(at + i, ((const u8 *)b)[i]);
    c->x[0] = L; c->x[1] = b_first ? at : a; c->x[2] = b_first ? 0 : at;
    rt_call(c, fn);
    *c = was;
}
static u64 ltop(u64 L) { return ld64(L + L_TOP); }
static void get(Cpu *c, u64 L, u64 table, const char *key) { lua(c, 0x71038f4d40ull, L, table, key, strlen(key) + 1, 0); }   /* (its value pushed) */
static void put(Cpu *c, u64 L, u64 table, const char *key) { lua(c, 0x71038f5390ull, L, table, key, strlen(key) + 1, 0); }   /* (the top one taken off into it) */
static void copy(u64 L, u64 from) {
    u64 t = ltop(L);
    st64(t, ld64(from)); st64(t + 8, ld64(from + 8));
    st64(L + L_TOP, t + 16);
}
/* the module's update, as the menus' scripts now call it */
static void bg_update(Cpu *c) {
    u64 L = c->x[0], ci = ld64(L + L_CI), base = ld64(ci) + 16;
    int n = (int)((ltop(L) - base) / 16);
    if (n < 0 || n > 8 || !bg_due()) { c->x[0] = 0; return; }
    if (n > 0 && (ld32(base + 8) & 0xff) == T_TABLE) get(c, L, base, OURS);
    else copy(L, 0x7104862960ull);   /* (nil) */
    if ((ld32(ltop(L) - 8) & 0xff) != T_LUA) {   /* (not called with the module: the one loaded last) */
        st64(L + L_TOP, ltop(L) - 16);
        get(c, L, ld64(L + L_GLOBAL) + 0x40, OURS);
    }
    u64 fn = ltop(L) - 16;
    if ((ld32(fn + 8) & 0xff) == T_LUA) {
        for (int i = 0; i < n; i++) copy(L, base + 16 * (u64)i);
        struct { u64 fn; i32 results, pad; } call = {fn, 0, 0};   /* (what main+0x38f5f30 reads: the function's place, how many results) */
        lua(c, 0x71038f5f30ull, L, 0, &call, sizeof call, 1);
    }
    c->x[0] = 0;
}
static int text_is(u64 v, const char *want) {   /* (a value of the script's that is this text) */
    if ((ld32(v + 8) & 0xf) != 4) return 0;
    u64 s = ld64(v) + 0x18;
    for (;; s++, want++) {
        if (ld8(s) != (u8)*want) return 0;
        if (!*want) return 1;
    }
}
static void bg_require(Cpu *c) {
    u64 L = c->x[0], t = ltop(L);
    int ours = t > ld64(ld64(L + L_CI)) + 16 && text_is(t - 16, "menu/common/com_bg_anim");
    require_orig(c);
    if (!ours || (u32)c->x[0] != 1) return;
    u64 ret = c->x[0];
    int done = 0;
    if ((ld32(ltop(L) - 8) & 0xff) == T_TABLE) {
        get(c, L, ltop(L) - 16, "update");
        if ((ld32(ltop(L) - 8) & 0xff) == T_LUA) {
            copy(L, ltop(L) - 16);
            put(c, L, ld64(L + L_GLOBAL) + 0x40, OURS);
            put(c, L, ltop(L) - 32, OURS);
            t = ltop(L);
            st64(t, bg_update_at); st64(t + 8, T_CFUNC);
            st64(L + L_TOP, t + 16);
            put(c, L, ltop(L) - 32, "update");
            done = 1;
        } else st64(L + L_TOP, ltop(L) - 16);
    }
    static int said;
    if (said++ < 2) fprintf(stderr, "[menu] the backgrounds' script: %s (speed %d%%)\n", done ? "at the speed set" : "not as known, left alone", menu_bg_speed());
    c->x[0] = ret;
}

/* ---- the layouts' own animations ---- */
static int bg_name(const char *s) {
    static const char *const names[] = {"bg_anime", "anim_bg", "map_anim", "black_base_def", "black_base_vip", "black_base_all_battle"};
    for (size_t i = 0; i < sizeof names / sizeof *names; i++) if (!strcmp(s, names[i])) return 1;
    return !strncmp(s, "locus_", 6) && strstr(s, "_speed_");
}
static int bg_anim(u64 a) {   /* (this one moves a background) */
    u64 key = ld64(a + 0x18);
    if (!key || ld32(key) != 0x31696170) return 0;   /* "pai1" */
    for (u64 p = key - 0x1c; p > key - 0x200; p -= 4) {
        u32 m = ld32(p);
        if (m == 0x4e414c46) return 0;   /* "FLAN": the file's start */
        if (m != 0x31746170 || p + ld32(p + 4) != key) continue;   /* "pat1" */
        char nm[32];
        u64 s = p + ld32(p + 12);
        if (s >= key) return 0;
        for (int i = 0; i < 31; i++) if (!(nm[i] = (char)ld8(s + (u64)i))) break;
        nm[31] = 0;
        if (!nm[0]) return ld16(key + 8) == 100 && ld32(a + 0x40) == 1;   /* (the Spirits background: the one without a name that long) */
        return bg_name(nm);
    }
    return 0;
}
static void bg_step(Cpu *c) {
    int p = menu_bg_speed();
    if (p < 100 && c->v[0].f[0] != 0 && !game_fight_on() && bg_anim(c->x[0])) c->v[0].f[0] *= (float)p / 100;
    anim_orig(c);
}

/* ---- the panes the script moves ---- host.c pane_calc: a pane about to be laid out with these values of its own (n of
 * them). 1: `v` has where it is now instead, between the last two. */
enum { BG_N = 4096, BG_F = 11 };
/* (at: its places after the last runs, the last one first; on[k]: it went on from at[k + 1] to at[k], and did not jump) */
enum { BG_PLACES = 4 };
typedef struct { u64 pane; u32 seen, runs, calls; u8 good, quiet, other, moved, on[BG_PLACES - 1]; float at[BG_PLACES][BG_F]; } BgPane;
static BgPane bg_panes[BG_N];
int menu_bg_active(void) { return menu_bg_speed() < 100 && bg_up() && !game_fight_on(); }
static float way(const float *a, const float *b, int i) {   /* (from a to b) */
    float d = b[i] - a[i];
    return i >= 3 && i < 6 ? d - 360 * floorf((d + 180) / 360) : d;   /* (a turn: the short way round) */
}
int menu_bg_pane(u64 pane, const float *own, float *v, int jump(const float *, const float *), int *moved_back) {
    u32 h = (u32)((pane >> 4) * 2654435761u) >> 20;
    BgPane *e = NULL;
    *moved_back = 0;
    for (u32 k = 0; k < 8; k++) {
        BgPane *s = &bg_panes[(h + k) & (BG_N - 1)];
        if (s->pane == pane) { e = s; break; }
        if (!e && (!s->pane || bg_pass - s->seen > 600)) e = s;
    }
    if (!e) return 0;
    if (e->pane != pane || bg_pass - e->seen > BG_GONE) {
        memset(e, 0, sizeof *e);
        e->pane = pane;
        memcpy(e->at[0], own, sizeof e->at[0]);
    } else {
        u32 ran = bg_runs - e->runs;
        int changed = memcmp(e->at[0], own, sizeof e->at[0]) != 0;
        if (changed && !ran) {   /* (moved by something else: not the script's, or it takes longer to believe) */
            e->good = e->quiet = 0;
            memset(e->on, 0, sizeof e->on);
            if (e->other < 6) e->other++;
            memcpy(e->at[0], own, sizeof e->at[0]);
        } else if (ran) {
            if (changed && e->good < 9) e->good++;
            if (ran > 1) memset(e->on, 0, sizeof e->on);
            memmove(&e->on[1], &e->on[0], sizeof e->on - 1);
            e->on[0] = ran == 1 && !jump(e->at[0], own);
            memmove(e->at[1], e->at[0], sizeof e->at - sizeof e->at[0]);
            memcpy(e->at[0], own, sizeof e->at[0]);
        } else if (e->calls != bg_calls && e->quiet < 255) e->quiet++;   /* (the script called and not run: it stood still) */
    }
    e->seen = bg_pass;
    e->runs = bg_runs;
    e->calls = bg_calls;
    if (e->good < 2 || e->quiet < 1u << (e->other + 1)) { *moved_back = e->moved; e->moved = 0; return 0; }
    /* (behind 0: the last run's place; 1: the one before...) Where it jumped - art that goes round starts again - it is
     * shown to go on as it did beside the jump */
    int last = bg_behind < BG_PLACES - 1 ? (int)bg_behind : BG_PLACES - 2, by = -1;
    float b = bg_behind - (float)last;
    for (int d = 0; d < BG_PLACES - 1 && by < 0; d++) {
        if (last + d < BG_PLACES - 1 && e->on[last + d]) by = last + d;
        else if (last >= d && e->on[last - d]) by = last - d;
    }
    if (by < 0) { *moved_back = e->moved; e->moved = 0; return -1; }
    for (int i = 0; i < BG_F; i++) v[i] = e->at[last][i] - way(e->at[by + 1], e->at[by], i) * b;
    e->moved = 1;
    return 1;
}

void menu_bg_install(void) {
    bg_update_at = rt_native(bg_update, "menu backgrounds: their script's update");
    u64 r = rt_hook_function(0x7103374fe0ull, rt_native(bg_require, "menu backgrounds: their script"));
    if (r) require_orig = rt_lookup(r);
    u64 a = rt_hook_function(0x7103797460ull, rt_native(bg_step, "menu backgrounds: their animations"));
    if (a) anim_orig = rt_lookup(a);
    fprintf(stderr, "[menu] the backgrounds' own speed: script %s, animations %s\n", require_orig ? "hooked" : "NOT hooked", anim_orig ? "hooked" : "NOT hooked");
}
