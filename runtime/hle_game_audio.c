/* The game's own sound settings from this menu (Esc > Audio): music, sound effects and voices each from 0 to 100, and the
 * equalization - what the game's Options > Sound sets (2026-12-23).
 *
 * Where the game keeps them (13.0.5; its code read, 2026-12-23): main+0x3315cc0 puts the saved ones in force. The saved
 * options, *(*(*(main+0x5314510)) + 0x78), hold three sets - +0x8 the handheld's (main+0x593b534 not 0), +0x10 the TV's,
 * +0x18 the headphones' (main+0x240e4e0 says they are in) - each a pointer to its four bytes: the equalization (0 more
 * bass, 1 normal, 2 more treble), music, sound effects, voices. A volume is put in force with main+0x37375f0 (s0 0 to 1,
 * w0 the channel: 2 Sound_Option_Se, 3 Sound_Option_Voice, 4 Sound_Option_Bgm), the music's also kept as a part of 0.7 at
 * the sound system's +0x178; the equalization with main+0x3312b00 (w0 the set: 0 handheld, 1 TV, 2 headphones; w1 it).
 *
 * Changed here, a value goes into those bytes - the game's own Sound page shows it, and its next save has it - and into
 * display.ini (music_volume, effects_volume, voice_volume, equalization), which counts from then on: the game writes its
 * save when it likes, and one closed right after a change would have lost it. Changed on the game's own page it is taken
 * from there. Never set here: the game's own, left alone. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "frame_hooks.h"
#include "game_audio.h"
#include "settings.h"

const char *display_ini_path(void);
void news_scene_name(char name[32]);   /* (gpu_news.c: the game's scene now; below off Windows, where that file's reader is not) */
int rb_ra_predicting(void);            /* (hle_rb_core.c: a pass of a copy, thrown away) */
#ifndef _WIN32
void news_scene_name(char name[32]) {   /* (the same record, read as hle_fight_test.c scene_name does) */
    u64 q, x, p, w[4] = {0, 0, 0, 0};
    name[0] = 0;
    if (!kernel_read64(0x710523cd78ull, &q) || !q || !kernel_read64(q + 0x20, &x) || !x || !kernel_read64(x + 0x60, &p) || !p) return;
    for (int i = 0; i < 4; i++)
        if (!kernel_read64(p + 0x10 + 8ull * (u64)i, &w[i])) return;
    memcpy(name, w, 31);
    name[31] = 0;
    for (int i = 0; i < 31 && name[i]; i++)
        if (name[i] < 32 || name[i] > 126) { name[i] = 0; break; }
}
#endif
extern volatile LONG rb_fast;

static const char *const KEYS[GAME_AUDIO_N] = {"equalization", "music_volume", "effects_volume", "voice_volume"};
static volatile LONG mine[GAME_AUDIO_N] = {-1, -1, -1, -1};   /* (display.ini's; -1: not set) */
static volatile LONG now_[GAME_AUDIO_N] = {-1, -1, -1, -1};   /* (the game's, as last seen; -1: not there yet) */
static volatile LONG asked;                                   /* (changed in the menu: put in force at the next frame) */
static int most(int what) { return what == GAME_AUDIO_EQ ? 2 : 100; }

int game_audio_get(int what) {
    LONG v = mine[what] >= 0 ? mine[what] : now_[what];
    return v >= 0 ? (int)v : what == GAME_AUDIO_EQ ? 1 : 100;
}
int game_audio_known(void) { return now_[GAME_AUDIO_MUSIC] >= 0; }
static void keep(int what, int v) {
    char t[8];
    InterlockedExchange(&mine[what], v);
    snprintf(t, sizeof t, "%d", v);
    settings_ini_set(display_ini_path(), NULL, KEYS[what], t);
}
void game_audio_set(int what, int v) {
    v = v < 0 ? 0 : v > most(what) ? most(what) : v;
    if (v == mine[what]) return;
    keep(what, v);
    InterlockedExchange(&asked, 1);
}

static int guest(u64 v) { return (v >= ALIAS_BASE && v < ALIAS_BASE + ALIAS_SIZE) || (v >= HEAP_BASE && v < HEAP_BASE + HEAP_LIMIT); }
static u32 call(Cpu *c, u64 fn, u32 a, u32 b, float s) {   /* (from the frame end: every register as it was after) */
    Cpu was = *c;
    c->sp = (c->sp - 0x100) & ~15ull;
    c->x[0] = a; c->x[1] = b;
    memset(&c->v[0], 0, sizeof c->v[0]); c->v[0].f[0] = s;
    rt_call(c, fn);
    u32 r = (u32)c->x[0];
    *c = was;
    return r;
}
/* the bytes of the set in use (0 handheld, 1 TV, 2 headphones), 0 when the game has none yet; all three in sets */
static u64 options(Cpu *c, u32 *which, u64 sets[3]) {
    u64 p = ld64(0x7105314510ull);
    if (!guest(p) || !guest(p = ld64(p)) || !guest(p = ld64(p + 0x78)) || !guest(p = ld64(p))) return 0;
    for (int i = 0; i < 3; i++) {
        u64 s = ld64(p + 8 + 8 * (u64)i);
        if (!guest(s) || !guest(sets[i] = ld64(s))) return 0;
    }
    *which = ld32(0x710593b534ull) ? 0 : 1;
    if (ld64(0x7105329f50ull) && (call(c, 0x710240e4e0ull, 0, 0, 0) & 1)) *which = 2;
    return sets[*which];
}
static void in_force(Cpu *c, int what, int v, u32 which) {
    if (what == GAME_AUDIO_EQ) { call(c, 0x7103312b00ull, which, (u32)v, 0); return; }
    u64 sys = ld64(0x710593b438ull);
    if (!guest(sys)) return;
    float f = (float)v / 100;
    call(c, 0x71037375f0ull, what == GAME_AUDIO_MUSIC ? 4 : what == GAME_AUDIO_EFFECTS ? 2 : 3, 0, f);
    if (what == GAME_AUDIO_MUSIC && guest(sys = ld64(sys))) { float g = f / 0.7f; u32 b; memcpy(&b, &g, 4); st32(sys + 0x178, b); }
}

static void audio_frame(Cpu *c, const u64 args[8], void *ctx) {
    (void)args; (void)ctx;
    static u32 n;
    static u64 options_at;   /* (when one of the game's Options screens was last up) */
    if (!asked && ++n % 16) return;
    if (rb_fast > 0 || rb_ra_predicting()) return;   /* (a frame run again or ahead: not shown, or thrown away) */
    u64 now = rt_now_ns();
    char scene[32] = "";
    news_scene_name(scene);
    if (!strncmp(scene, "Option", 6)) options_at = now;
    int theirs = options_at && now - options_at < 2000000000ull;
    u64 sets[3]; u32 which = 0, was = (u32)InterlockedExchange(&asked, 0);
    u64 at = options(c, &which, sets);
    if (!at) { if (was) InterlockedExchange(&asked, 1); return; }
    for (int i = 0; i < GAME_AUDIO_N; i++) {
        int have = ld8(at + (u64)i), want = mine[i];
        if (have > most(i)) continue;   /* (not what it should be: left alone) */
        if (want >= 0 && have != want) {
            if (theirs && !was) {       /* (changed on the game's own Sound page) */
                keep(i, have);
            } else {
                for (int k = 0; k < 3; k++) st8(sets[k] + (u64)i, (u8)want);
                in_force(c, i, want, which);
                have = want;
                static int said;
                if (said++ < 8) fprintf(stderr, "[audio] the game's own %s: %d (display.ini)\n", KEYS[i], want);
            }
        }
        InterlockedExchange(&now_[i], have);
    }
}

void game_audio_start(void) {
    for (int i = 0; i < GAME_AUDIO_N; i++) {
        char v[16] = "";
        if (settings_ini_get(display_ini_path(), NULL, KEYS[i], v, sizeof v) && v[0] >= '0' && v[0] <= '9') {
            int k = atoi(v);
            mine[i] = k > most(i) ? most(i) : k;
        }
    }
    frame_hook_add(FRAME_HOOK_END, 420, NULL, audio_frame, NULL);
}
