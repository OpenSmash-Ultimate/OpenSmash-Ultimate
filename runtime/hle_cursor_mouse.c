/* The mouse on the character select (zigzagulouszagger's request): the mouse moves player 1's hand at the mouse's own
 * speed, and the token it holds with it; the left button is A and the right one B, as a controller's - picking a token
 * up, putting it down, the fighter under the hand: all the game's own. The Display page's Mouse row (display.ini
 * mouse_cursor) turns it off, as does SSBU_MOUSE_CURSOR=0.
 *
 * What the game has (13.0.5; main.reloc.bin read, 2026-12-15):
 *   - The character select's update, main+0x1a2b570, has the screen in x0; its +0x238..+0x240 a vector of 16-byte
 *     entries, a player's each; an entry's +8 an object (+0x28 its player, 0 for player 1) whose +0x20 -> +0x100 is
 *     the hand. The hand: +0x60 its place (x, y, up the positive y; the update tests it), +0x70 the place again,
 *     +0x90 / +0x94 / +0x98 / +0x9c the least x, most x, least y, most y it may go, +0x38 the picture drawn (a layout
 *     pane: +0x30 / +0x34 its place, +0x58 bit 0x10 "moved"). The game puts the hand somewhere by holding the place
 *     within those bounds and writing +0x70, +0x60 and the pane (main+0x1a31600, main+0x1a40480 and others).
 *   - The tokens: the screen's +0xdf0 -> 10 at most (count at +0xbe0), 0x130 bytes each. A token: +0xe0 its place,
 *     +0xf0 where it goes, +0xd0 / +0xd4 / +0xd8 / +0xdc its bounds, +0x110 the hand's holder while one holds it (holder +8 -> +0x100 the hand) with +0x11f set,
 *     +0x28 -> +0x18 -> [0] its picture (a layout pane as the hand's). Each update (main+0x32cdd90, from the select's
 *     update) a held token goes to its hand's +0x70 - at once, or 0.4 of the way a frame when far.
 *
 * So the mouse: each pointer move adds to where the hand should go (the window's own pixels scaled to the layout's
 * 1080 high, times SSBU_MOUSE_SPEED, default 1: the hand under the pointer's own speed), held within the hand's bounds.
 * Before the update the hand is put there as the game puts it (+0x70, +0x60, its picture); after the update a token
 * the game has the hand holding is put with it the same way (+0xe0, +0xf0, its picture), so it never trails behind.
 * A stick or the game moving the hand (a fighter picked, the screen's layout) is followed: the mouse goes on from there.
 * The buttons are player 1's A and B on that screen alone (its update seen in the last quarter second); a press lasts
 * at least 50 ms. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"

#define SEEN_NS 250000000ull     /* (the select screen up: its update this recently) */
#define PRESS_NS 50000000ull     /* (a click's shortest press, for the game to see it) */
#define FIX 64.0                 /* (the pointer's moves kept in 1/64 of the layout's units) */
#define TOKENS 10

static volatile long long m_dx, m_dy;   /* (the pointer's moves since the last update, 1/FIX units; the window's thread adds) */
static volatile int m_held[2];
static volatile u64 m_down_at[2];
static volatile u64 select_at;
static float tgt_x, tgt_y;         /* (where the mouse put the hand) */
static int engaged;                /* (the mouse has moved the hand since the screen came up) */

int display_mouse_cursor(void);   /* (gpu_display.c: display.ini mouse_cursor, the Display page's Mouse row) */
static int on(void) {
    static int env = -1;
    if (env < 0) { const char *e = getenv("SSBU_MOUSE_CURSOR"); env = !(e && *e == '0'); }
    return env && display_mouse_cursor();
}

static double speed(void) {
    static double v = -1;
    if (v < 0) { const char *e = getenv("SSBU_MOUSE_SPEED"); v = e && atof(e) > 0 ? atof(e) : 1.0; }
    return v;
}

/* (host.c, the menus' wide 2D: the character select keeps 16:9) the select screen's update seen in the last quarter second */
int select_screen_up(void) { return rt_now_ns() - select_at < SEEN_NS; }

/* The select screen is up: the pointer and its clicks are the hand's (gpu_window.c). */
int cursor_mouse_wants(void) { return on() && rt_now_ns() - select_at < SEEN_NS; }

/* (gpu_window.c, the window's thread) the pointer moved dx, dy (down the positive y), in the layout's units */
void cursor_mouse_move(double dx, double dy) {
    if (!cursor_mouse_wants()) return;
    long long ix = (long long)llround(dx * speed() * FIX), iy = (long long)llround(dy * speed() * FIX);
    if (ix) __atomic_fetch_add(&m_dx, ix, __ATOMIC_RELAXED);
    if (iy) __atomic_fetch_add(&m_dy, iy, __ATOMIC_RELAXED);
}

/* (gpu_window.c) which: 0 the left button, 1 the right one */
void cursor_mouse_button(int which, int down) {
    if (which < 0 || which > 1) return;
    if (down) m_down_at[which] = rt_now_ns();
    m_held[which] = down;
}

/* (hle_hid.c, player 1's buttons) A for the left button, B for the right one, on the select screen alone */
u64 cursor_mouse_buttons(void) {
    if (!cursor_mouse_wants()) return 0;
    u64 now = rt_now_ns(), b = 0;
    for (int i = 0; i < 2; i++)
        if (m_held[i] || now - m_down_at[i] < PRESS_NS) b |= 1ull << i;   /* (NpadButton 0 A, 1 B) */
    return b;
}

static float ldf(u64 a) { u32 v = ld32(a); float f; memcpy(&f, &v, 4); return f; }
static void stf(u64 a, float f) { u32 v; memcpy(&v, &f, 4); st32(a, v); }
static int guest(u64 v) { return (v >= ALIAS_BASE && v < ALIAS_BASE + ALIAS_SIZE) || (v >= HEAP_BASE && v < HEAP_BASE + HEAP_LIMIT); }
static float clampf(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }

/* (as the game puts a hand or a token: its place, where it goes, its picture's place, the picture marked moved) */
static void place(u64 at, u64 to, u64 pane, float x, float y) {
    stf(at, x);
    stf(at + 4, y);
    stf(to, x);
    stf(to + 4, y);
    if (guest(pane)) {
        stf(pane + 0x30, x);
        stf(pane + 0x34, y);
        st8(pane + 0x58, ld8(pane + 0x58) | 0x10);
    }
}

/* player 1's hand on the screen, or 0 */
static u64 hand_of(u64 scene) {
    u64 b = ld64(scene + 0x238), e = ld64(scene + 0x240);
    if (!guest(b) || e < b || e - b > 16 * 16) return 0;
    u64 first = 0;
    for (u64 at = b; at < e; at += 16) {
        u64 o = ld64(at + 8), p;
        if (!guest(o) || !guest(p = ld64(o + 0x20)) || !guest(p = ld64(p + 0x100))) continue;
        if ((i32)ld32(o + 0x28) == 0) return p;
        if (!first) first = p;
    }
    return first;   /* (no hand marked player 1's: the first, as before) */
}

/* the token the game has this hand holding, or 0 */
static u64 held_token(u64 scene, u64 hand) {
    u64 mgr = ld64(scene + 0xdf0);
    if (!guest(mgr)) return 0;
    i32 n = (i32)ld32(mgr + 0xbe0);
    if (n < 0 || n > TOKENS) n = TOKENS;
    for (i32 i = 0; i < n; i++) {
        u64 t = mgr + (u64)i * 0x130, h = ld64(t + 0x110), x;
        if (guest(h) && ld8(t + 0x11f) && guest(x = ld64(h + 8)) && ld64(x + 0x100) == hand) return t;
    }
    return 0;
}

static u64 token_pane(u64 t) {
    u64 a = ld64(t + 0x28);
    if (!guest(a) || !guest(a = ld64(a + 0x18))) return 0;
    return ld64(a);
}

/* (the character select's update: the screen in x0) */
/* signature: 16 words, sha256 bb16467d9f1c2142 */
HLE_WRAP(7101a2b570) {
    u64 scene = c->x[0], now = rt_now_ns(), hand = 0;
    int was_up = now - select_at < SEEN_NS;
    select_at = now;
    long long ix = __atomic_exchange_n(&m_dx, 0, __ATOMIC_RELAXED), iy = __atomic_exchange_n(&m_dy, 0, __ATOMIC_RELAXED);
    float dx = (float)(ix / FIX), dy = (float)(iy / FIX);
    if (on() && guest(scene)) hand = hand_of(scene);
    if (!hand || !was_up) engaged = 0;   /* (the screen just come up: the hand stays where the game puts it) */
    if (hand && was_up && (engaged || dx || dy)) {
        float hx = ldf(hand + 0x60), hy = ldf(hand + 0x64);
        float x0 = ldf(hand + 0x90), x1 = ldf(hand + 0x94), y0 = ldf(hand + 0x98), y1 = ldf(hand + 0x9c);
        if (!(x0 < x1 && y0 < y1 && x0 > -4000 && x1 < 4000 && y0 > -4000 && y1 < 4000)) { x0 = -960; x1 = 960; y0 = -540; y1 = 540; }
        if (!engaged || fabsf(hx - tgt_x) > 0.5f || fabsf(hy - tgt_y) > 0.5f) { tgt_x = hx; tgt_y = hy; }   /* (from where the game has it) */
        engaged = 1;
        if (dx || dy) {
            tgt_x = clampf(tgt_x + dx, x0, x1);
            tgt_y = clampf(tgt_y - dy, y0, y1);
            place(hand + 0x60, hand + 0x70, ld64(hand + 0x38), tgt_x, tgt_y);
        }
    }
    f_7101a2b570_orig(c);
    if (hand && engaged) {
        u64 t = held_token(scene, hand), tp = t ? token_pane(t) : 0;
        float hx = ldf(hand + 0x70), hy = ldf(hand + 0x74);
        static int said;
        if ((dx || dy) && said < 6) {   /* (the first moves: what the game made of them) */
            said++;
            fprintf(stderr, "[mouse] the hand put at %.1f, %.1f; after the update %.1f, %.1f%s", tgt_x, tgt_y, ldf(hand + 0x60), ldf(hand + 0x64),
                    t ? "" : ", holding no token\n");
            if (t) fprintf(stderr, ", its token %.1f, %.1f (picture %.1f, %.1f)\n", ldf(t + 0xe0), ldf(t + 0xe4),
                           guest(tp) ? ldf(tp + 0x30) : 0.f, guest(tp) ? ldf(tp + 0x34) : 0.f);
        }
        if (t) {   /* (the held token with the hand at once, not drawn behind it; within its own bounds, as the game holds it) */
            float x0 = ldf(t + 0xd0), x1 = ldf(t + 0xd4), y0 = ldf(t + 0xd8), y1 = ldf(t + 0xdc);
            if (x0 < x1 && y0 < y1) { hx = clampf(hx, x0, x1); hy = clampf(hy, y0, y1); }
            if (fabsf(ldf(t + 0xe0) - hx) > 0.01f || fabsf(ldf(t + 0xe4) - hy) > 0.01f) place(t + 0xe0, t + 0xf0, tp, hx, hy);
        }
    }
}
