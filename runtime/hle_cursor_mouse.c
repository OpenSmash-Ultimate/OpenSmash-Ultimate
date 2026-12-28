/* The mouse on the character select: player 1's hand is where the pointer is, and the
 * token it holds with it; the left button is A and the right one B, as a controller's - picking a token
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
 * So the mouse: each time the pointer moves the hand goes to its place in the picture (in the layout's units, 1080 the
 * picture's height, 0 its middle), held within the hand's bounds. (Until 2026-12-23 the moves were added up instead: a move
 * the game did not see - another window in front, the pointer outside - left the hand beside the pointer for good. With
 * SSBU_MOUSE_SPEED set to something other than 1 it is still so: a hand of another speed cannot stay on the pointer.)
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
#include "select_screens.h"
#include "tag_controls.h"
#include "ui_sound.h"

#define SEEN_NS 250000000ull     /* (the select screen up: its update this recently) */
#define PRESS_NS 50000000ull     /* (a click's shortest press, for the game to see it) */
#define FIX 64.0                 /* (the pointer's moves kept in 1/64 of the layout's units) */
#define TOKENS 10

static volatile long long m_dx, m_dy;   /* (the pointer's moves since the last update, 1/FIX units; the window's thread adds) */
static volatile u64 m_at;                /* (where the pointer is, in the layout's units, x and y as floats: 0 nothing new) */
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
static volatile u64 stage_at;   /* (the stage select's update, the same) */
/* ---- a panel's own menu (2026-12-24: the colours picked with the mouse) ----
 * A fighter picked, or a panel clicked: the game opens a menu on that panel - its colours, a CPU's level, the handicap,
 * the names - takes the hand that opened it off the screen and gives the menu that hand's controller (main+0x1a036e0).
 * The panels: the screen's +0x250..+0x258, 16-byte entries, +8 the panel. A panel: +0x6bc 0 while a menu of its is open,
 * +0x688 whose it is (+8 the hand's object, as the screen's own entries), and the seven menus, each with the group of
 * buttons or the list of the game's menu library it is made of (main+0x1a03490 closes them by these): PICKS. All seven lie
 * over one another, the closed ones only seen through; the open one's group has +0x15 set (main+0x19e8180 opens the
 * colours so, main+0x1a013d0 closes them).
 * While the menu is player 1's hand's, the mouse is the other menus' (menu_mouse_*, "the pointer over a button"): the
 * pointer drawn, the button under it lit - for a colour that is the fighter shown in it at once, the game's own doing -
 * the left button A, the right B. Only that menu's buttons: another player's, open beside it, are theirs. The menu
 * closed, the hand is put where the pointer is. */
static const struct { u16 menu, group; } PICKS[] = {
    {0x5f8, 0x30}, {0x608, 0x70}, {0x618, 0x40}, {0x628, 0x30}, {0x638, 0x30}, {0x648, 0x30}, {0x658, 0x58}};
#define NPICKS ((int)(sizeof PICKS / sizeof PICKS[0]))
/* The names' menu (+0x608) has a second page, the letters a new name is entered with: its +0x80 what that is, a group of
 * buttons at + 0xd8 (main+0x19f8900 makes its 17: twelve of letters, capitals, accents, delete, and the two at the foot). */
#define PICK_NAMES 1
static volatile u64 pick_letters;
static volatile u64 pick_g[NPICKS];   /* (the open menu's groups and lists, 0 for the panel's closed ones; the colours' first) */
static volatile int pick_on;
static int picking(void) { return pick_on && rt_now_ns() - select_at < SEEN_NS; }
static int picks(u64 g) {   /* (a group or a list is one of the open menu's; not on that screen: any is) */
    if (!picking()) return 1;
    for (int i = 0; i < NPICKS; i++) if (pick_g[i] == g) return 1;
    return g == pick_letters;
}
int cursor_mouse_picking(void) { return on() && picking(); }
int cursor_mouse_wants(void) { return on() && ((rt_now_ns() - select_at < SEEN_NS && !picking()) || rt_now_ns() - stage_at < SEEN_NS); }

/* (gpu_window.c, the window's thread) the pointer moved dx, dy (down the positive y), in the layout's units */
void cursor_mouse_move(double dx, double dy) {
    if (!cursor_mouse_wants()) return;
    long long ix = (long long)llround(dx * speed() * FIX), iy = (long long)llround(dy * speed() * FIX);
    if (ix) __atomic_fetch_add(&m_dx, ix, __ATOMIC_RELAXED);
    if (iy) __atomic_fetch_add(&m_dy, iy, __ATOMIC_RELAXED);
}

/* (gpu_window.c) the hand has a speed of its own: the mouse's moves are asked for, not the pointer's place */
int cursor_mouse_by_moves(void) { return fabs(speed() - 1) > 0.001; }
static void menu_mouse_near(double x, double y);
static void hand_at(double x, double y);
/* (gpu_window.c, the window's thread) the pointer is at x, y: the layout's units from the picture's middle, up the positive y */
void cursor_mouse_at(double x, double y) {
    if (!cursor_mouse_wants()) return;
    menu_mouse_near(x, y);
    hand_at(x, y);
}
static void hand_at(double x, double y) {
    float f[2] = {(float)x, (float)y};
    u64 v;
    if (f[0] == 0 && f[1] == 0) f[0] = 0.01f;   /* (0: nothing) */
    memcpy(&v, f, 8);
    __atomic_store_n(&m_at, v, __ATOMIC_RELAXED);
}

/* (gpu_window.c) which: 0 the left button, 1 the right one */
void cursor_mouse_button(int which, int down) {
    if (which < 0 || which > 1) return;
    if (down) m_down_at[which] = rt_now_ns();
    m_held[which] = down;
}

/* The wheel over a fighter's icon on the character select (2026-12-25): the next skin and the one
 * before, by the game's own buttons for it - a notch up is X, one down Y. (icon_at: when the hand was last over an icon) */
static volatile u64 icon_at;
static volatile int skin_turns;
int cursor_mouse_wheels(void) { return on() && rt_now_ns() - select_at < SEEN_NS && !picking(); }
void cursor_mouse_wheel(int notches) {   /* (gpu_window.c) */
    int v = skin_turns + notches;
    __atomic_store_n(&skin_turns, v < -8 ? -8 : v > 8 ? 8 : v, __ATOMIC_RELAXED);
}
static u64 skin_buttons(u64 now) {   /* (a press for each notch, and a look without it between two) */
    static int down;
    if (!skin_turns) { down = 0; return 0; }
    if (!cursor_mouse_wheels() || now - icon_at > 100000000ull) { skin_turns = 0; down = 0; return 0; }
    if (!(down ^= 1)) return 0;
    int up = skin_turns > 0;
    __atomic_fetch_add(&skin_turns, up ? -1 : 1, __ATOMIC_RELAXED);
    return 1ull << (up ? 2 : 3);   /* (NpadButton 2 X, 3 Y) */
}

/* (hle_hid.c, player 1's buttons) A for the left button, B for the right one, on the select screen alone */
u64 cursor_mouse_buttons(void) {
    if (!cursor_mouse_wants()) return 0;
    u64 now = rt_now_ns(), b = skin_buttons(now);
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
static u64 held_token(u64 mgr, u64 hand) {   /* (mgr: the tokens, the character select's +0xdf0, the stage select's +0x70) */
    if (!guest(mgr)) return 0;
    i32 n = (i32)ld32(mgr + 0xbe0);
    if (n < 0 || n > TOKENS) n = TOKENS;
    for (i32 i = 0; i < n; i++) {
        u64 t = mgr + (u64)i * 0x130, h = ld64(t + 0x110), x;
        if (guest(h) && ld8(t + 0x11f) && guest(x = ld64(h + 8)) && ld64(x + 0x100) == hand) return t;
    }
    return 0;
}

#ifdef _WIN32
void pointer_changed(void);   /* (gpu_window.c: the pointer drawn or hidden now, not at its next move) */
#else
static void pointer_changed(void) {}   /* (Linux: the window tells the game no mouse yet) */
#endif
static void menu_mouse_to_hand(void);
static u64 token_pane(u64 t) {
    u64 a = ld64(t + 0x28);
    if (!guest(a) || !guest(a = ld64(a + 0x18))) return 0;
    return ld64(a);
}

/* (a hand, before its screen's update: put where the mouse has it) */
static int hand_before(u64 hand, int was_up, float *odx, float *ody) {   /* (1: the mouse has the hand) */
    long long ix = __atomic_exchange_n(&m_dx, 0, __ATOMIC_RELAXED), iy = __atomic_exchange_n(&m_dy, 0, __ATOMIC_RELAXED);
    float dx = (float)(ix / FIX), dy = (float)(iy / FIX), at[2];
    u64 v = __atomic_exchange_n(&m_at, 0, __ATOMIC_RELAXED);
    memcpy(at, &v, 8);
    if (v && hand) { dx = at[0] - ldf(hand + 0x60); dy = ldf(hand + 0x64) - at[1]; }   /* (from where it is to where the pointer is) */
    *odx = dx;
    *ody = dy;
    if (!hand || !was_up) engaged = 0;   /* (the screen just come up: the hand stays where the game puts it) */
    if (hand && was_up && (engaged || dx || dy)) {
        float hx = ldf(hand + 0x60), hy = ldf(hand + 0x64);
        float x0 = ldf(hand + 0x90), x1 = ldf(hand + 0x94), y0 = ldf(hand + 0x98), y1 = ldf(hand + 0x9c);
        if (!(x0 < x1 && y0 < y1 && x0 > -4000 && x1 < 4000 && y0 > -4000 && y1 < 4000)) { x0 = -960; x1 = 960; y0 = -540; y1 = 540; }
        if (v || !engaged || fabsf(hx - tgt_x) > 0.5f || fabsf(hy - tgt_y) > 0.5f) { tgt_x = hx; tgt_y = hy; }   /* (from where the game has it) */
        engaged = 1;
        if (dx || dy) {
            tgt_x = clampf(tgt_x + dx, x0, x1);
            tgt_y = clampf(tgt_y - dy, y0, y1);
            place(hand + 0x60, hand + 0x70, ld64(hand + 0x38), tgt_x, tgt_y);
        }
    }
    return hand && engaged;
}
static void hand_after(u64 mgr, u64 hand, float dx, float dy) {
    {
        u64 t = held_token(mgr, hand), tp = t ? token_pane(t) : 0;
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

/* (after the update) whether player 1's hand has a panel's menu open, and that menu's groups */
static void pick_look(u64 scene, u64 hand) {
    u64 b = hand ? ld64(scene + 0x250) : 0, e = hand ? ld64(scene + 0x258) : 0, found = 0;
    if (guest(b) && e >= b && e - b <= 16 * 16)
        for (u64 at = b; at < e && !found; at += 16) {
            u64 p = ld64(at + 8), o;
            if (!guest(p) || ld8(p + 0x6bc) || !guest(o = ld64(p + 0x688)) || !guest(o = ld64(o + 8)) || !guest(o = ld64(o + 0x20))) continue;
            if (ld64(o + 0x100) == hand) found = p;
        }
    int was = pick_on;
    for (int i = 0; i < NPICKS; i++) {
        u64 m = found ? ld64(found + PICKS[i].menu) : 0, g = guest(m) ? ld64(m + PICKS[i].group) : 0;
        pick_g[i] = guest(g) && ld8(g + 0x15) ? g : 0;
        if (i == PICK_NAMES) pick_letters = guest(m) && guest(g = ld64(m + 0x80)) && guest(g = ld64(g + 0xd8)) && ld8(g + 0x15) ? g : 0;
    }
    pick_on = found != 0;
    if (was == pick_on) return;
    static int said;
    if (said++ < 4) fprintf(stderr, "[mouse] a panel's menu %s\n", found ? "open: the pointer has it" : "closed: the hand is back at the pointer");
    if (!found && !cursor_mouse_by_moves()) menu_mouse_to_hand();
    pointer_changed();
}
/* (a point on a fighter's icon: the grid's boxes, +0xdd0 -> its icons, 0xb0 each, left, right, bottom, top at +0x48) */
static int over_icon(u64 scene, float x, float y) {
    u64 g = ld64(scene + 0xdd0), b, e;
    if (!guest(g) || !guest(b = ld64(g)) || (e = ld64(g + 8)) <= b || (e - b) % 0xb0 || (e - b) / 0xb0 > 256) return 0;
    for (u64 at = b + 0x48; at < e; at += 0xb0)
        if (x >= ldf(at) && x <= ldf(at + 4) && y >= ldf(at + 8) && y <= ldf(at + 12)) return 1;
    return 0;
}
/* (the character select's update: the screen in x0) */
/* signature: 16 words, sha256 bb16467d9f1c2142 */
HLE_WRAP(7101a2b570) {
    u64 scene = c->x[0], now = rt_now_ns(), hand = 0;
    int was_up = now - select_at < SEEN_NS;
    float dx, dy;
    select_at = now;
    sel_css_update(scene, 0);   /* (hle_select_screens.c: its icons and hands on a wider picture, or as the player has them) */
    if (on() && guest(scene)) hand = hand_of(scene);
    int mine = hand_before(hand, was_up, &dx, &dy);
    f_7101a2b570_orig(c);
    if (mine) hand_after(ld64(scene + 0xdf0), hand, dx, dy);
    if (hand && over_icon(scene, ldf(hand + 0x60), ldf(hand + 0x64))) icon_at = now;
    pick_look(guest(scene) ? scene : 0, hand);
    tagc_scene(scene);     /* (hle_tag_controls.c: the names' gears) */
    { void sel_css_look(Cpu *, u64); sel_css_look(c, scene); }   /* (hle_select_screens.c: full renders, longer icons' lines, the effect's colours) */
}

/* ==== The mouse on the stage select (2026-12-23) ====
 * The same hand and tokens: the screen's object (main+0x1b29cb0 its update, host.c wraps it) has its tokens at +0x70 and,
 * at +0x60, what moves its one hand - whoever's turn it is - with that hand at +0x100 (main+0x32d2ba0). */
static u64 stage_hand(u64 scene) {
    u64 o, h;
    if (!on() || !guest(scene) || !guest(o = ld64(scene + 0x60)) || !guest(h = ld64(o + 0x100))) return 0;
    float x = ldf(h + 0x60), y = ldf(h + 0x64);
    if (x > -8000 && x < 8000 && y > -8000 && y < 8000 && guest(ld64(h + 0x38))) return h;
    static int said;
    if (!said++) fprintf(stderr, "[mouse] the stage select's hand is not where it was read: the mouse leaves it alone\n");
    return 0;
}
static u64 stage_h;
static float stage_dx, stage_dy;
static int stage_mine;
void stage_mouse_before(u64 scene) {
    u64 now = rt_now_ns();
    int was_up = now - stage_at < SEEN_NS;
    static int said;
    stage_h = stage_hand(scene);
    if (stage_h) stage_at = now;
    if (stage_h && !said++) fprintf(stderr, "[mouse] the stage select: the mouse has its hand\n");
    stage_mine = stage_h && hand_before(stage_h, was_up, &stage_dx, &stage_dy);
}
void stage_mouse_after(u64 scene) {
    if (stage_mine) hand_after(ld64(scene + 0x70), stage_h, stage_dx, stage_dy);
}

/* ==== The mouse in the other menus (2026-12-15) ====
 * The game's menus have no pointer of their own (and no touch screen): each moves its focus between its buttons with the
 * stick or the d-pad, and A presses the one in focus. So the mouse works them as a controller would:
 *   - the pointer is the window's own (shown); its place is turned into the menus' layout units, as the 2D is drawn:
 *     1080 units the window's height, 0 its middle (the 2D at any width, the wide menus' and 16:9's alike);
 *   - the button under it is found from the game's own buttons and their own hit shapes (a button's "hit_00".. points
 *     its outline, else its box);
 *   - the one in focus is known by the game's own focus animations: a button's "SelectOn" switched on (every menu's
 *     buttons have one, looked up by name when the button is made - main+0x37964b0 - and switched on through the
 *     animation's own enable, main+0x3798f70 / 0x379b660 / 0x37a0c60), and on the main menu its centre's "select_melee"
 *     and the like (its tiles have none of their own);
 *   - the pointer is the character select's own hand (gpu_window.c, from dump/menu_hand.bin), pointing over a button;
 *   - in most menus the pointer lights the button it is over at once ("the pointer over a button", below); in the others
 *     a click on a button goes to it: the d-pad pressed towards it, one press every other frame, the game's own way of
 *     moving its focus, until that one is in focus (12 presses at most: a menu that will not get there is left alone),
 *     then A; the right button is B (back) anywhere; the wheel is up and down.
 * Not on the character select (the hand there, above), not in a fight. The Display page's Mouse row turns it off too. */
#define MM_BTNS 1024
typedef struct { u64 key, pane, anim; u32 tile; } MmBtn;   /* key: the button's layout (or a main-menu tile's pane) */
static MmBtn mm_btn[MM_BTNS];
static int mm_n;
static volatile u64 mm_focus, mm_focus_at;
static volatile int mm_px = 1 << 30, mm_py;   /* (the pointer in the layout's units x16; 1<<30: not over the window) */
static volatile u64 mm_moved_at;
static volatile int mm_held[2], mm_click[2];
static volatile int mm_over;   /* (the pointer over a button: the pointing hand) */
int menu_mouse_over(void) { return mm_over; }
static const char *mm_tile_anim[6] = {"select_melee", "select_spirits", "select_online", "select_collection", "select_other", "select_eshop"};
static const char *mm_tile_pane[6] = {"set_parts_btn_melee", "set_parts_btn_spirits", "set_parts_btn_online", "set_parts_btn_colle", "set_parts_btn_other", "set_parts_btn_eshop"};
static u64 mm_tiles[6];   /* (the main menu's tile parts, host.c's pane_place names them) */
int game_fight_on(void);   /* (hle_fight_test.c) */

/* (n bytes of guest memory at g, 0 if they are gone: a menu's memory can go at any time - see menu_mouse_buttons) */
#ifdef _WIN32
extern __declspec(thread) int rt_probing;   /* host.c: the crash handler leaves a fault to us */
static __declspec(noinline) void mm_copy_raw(void *dst, const void *src, size_t n) { memcpy(dst, src, n); }
static int mm_read(void *dst, u64 g, size_t n) {
    if (!guest(g)) return 0;
    volatile int ok = 1;
    int was = rt_probing;   /* (inside menu_mouse_buttons' guard: left on for it) */
    rt_probing = 1;
    __try { mm_copy_raw(dst, G2H(g), n); } __except (EXCEPTION_EXECUTE_HANDLER) { ok = 0; }
    rt_probing = was;
    return ok;
}
#else
static int mm_read(void *dst, u64 g, size_t n) { if (!guest(g)) return 0; memcpy(dst, G2H(g), n); return 1; }
#endif
static int is_pane(u64 p) {
    u64 vt;
    if (!mm_read(&vt, p, 8)) return 0;
    return vt == 0x7104f3f928ull || vt == 0x7104f3f810ull;   /* (nn::ui2d::Parts, Pane) */
}
/* The Controls screen (Options > Controls) has a fight of its own running behind its buttons, for its Test: the mouse is that
 * screen's all the same (2026-12-24; it was off there, a fight being on). The scene's name looked at ten times a second. */
void news_scene_name(char name[32]);   /* (gpu_news.c) */
enum { SCENE_CONTROLS = 1, SCENE_MAIN = 2, SCENE_EDITOR = 3 };
static int menu_scene(void) {
    static volatile u64 at;
    static volatile int is;
    u64 now = rt_now_ns();
    if (now - at > 100000000ull) {
        char name[32] = "";
        at = now;
        news_scene_name(name);
        is = !strcmp(name, "OptionButtonScene") ? SCENE_CONTROLS : !strcmp(name, "MainMenuScene") ? SCENE_MAIN :
             !strcmp(name, "StageMakeEditScene") ? SCENE_EDITOR : 0;
    }
    return is;
}
static int menu_over_fight(void) {   /* (the stage editor's too: it loads one to try the stage in) */
    int s = menu_scene();
    return s == SCENE_CONTROLS || s == SCENE_EDITOR;
}
/* (gpu_aspect.c, at a draw: the stage editor is up. Its arrow is asked for at every logic frame, with or without the mouse) */
static volatile u64 editor_at;
int stage_editor_on(void) { u64 at = editor_at; return at && rt_now_ns() - at < 250000000ull; }
static int ed_live(void);   /* (below: the stage editor's cursor is up) */
int menu_mouse_wants(void) { return on() && !cursor_mouse_wants() && (!game_fight_on() || menu_over_fight() || ed_live()); }
/* (gpu_window.c) the pointer at x, y of a w by h window's client area */
void menu_mouse_at(int x, int y, int w, int h) {
    if (h <= 0) return;
    double k = 1080.0 / h;
    int nx = (int)llround((x - w / 2.0) * k * 16), ny = (int)llround((h / 2.0 - y) * k * 16);
    if (nx != mm_px || ny != mm_py) { mm_px = nx; mm_py = ny; mm_moved_at = rt_now_ns(); }
}
void menu_mouse_away(void) { mm_px = 1 << 30; }
/* (gpu_window.c) the same, the place in the layout's units already: a panel's menu, the picture fitted in the window as the hand's */
void menu_mouse_put(double x, double y) {
    int nx = (int)llround(x * 16), ny = (int)llround(y * 16);
    if (nx != mm_px || ny != mm_py) { mm_px = nx; mm_py = ny; mm_moved_at = rt_now_ns(); }
}
/* (the hand's place: the pointer's too, for the menu that opens under it - which keeps its own button until the mouse moves) */
static void menu_mouse_near(double x, double y) { mm_px = (int)llround(x * 16); mm_py = (int)llround(y * 16); }
static void menu_mouse_to_hand(void) { if (mm_px != 1 << 30) hand_at(mm_px / 16.0, mm_py / 16.0); }
void menu_mouse_button(int which, int down) {
    if (which < 0 || which > 1) return;
    if (down && !mm_held[which]) mm_click[which] = 1;
    mm_held[which] = down;
}
/* (host.c pane_place) a pane laid out: the main menu's tiles are known by name */
void menu_mouse_pane(u64 pane, const char *name) {
    for (int i = 0; i < 6; i++) if (!strcmp(name, mm_tile_pane[i])) mm_tiles[i] = pane;
}
static float mtx(u64 p, int i) { return ldf(p + 0x70 + 4 * i); }   /* (a pane's matrix as laid out: rows of 4) */
static int shown(u64 p) {   /* (it and every pane above it shown, and not see-through) */
    for (int d = 0; p && d < 32; d++, p = ld64(p + 0x18)) {
        if (!guest(p) || !(ld8(p + 0x58) & 1)) return 0;
        if (!ld64(p + 0x18)) return 1;
    }
    return 0;
}
/* ---- buttons drawn out to a wider picture (2026-12-25: past their 16:9 shape they took no notice) ----
 * host.c's menu rules (menu_place) draw what a menu has at the 16:9 picture's edge out to the wider one's, but the panes that say
 * where a button is touched - its hit points, or its "hit" - are left where the game has them. So:
 *   - a main menu tile: its fill is another pane than the tile's part, and which of its six points stand at the picture's edge
 *     is known (the game's main_menu layout: Smash and Spirits at the left, Online, Vault and Games & More at the right - Online's
 *     slanted end beside the eShop's, which is moved whole, points and all): those go out as far;
 *   - any other button: where one of its own pictures is drawn wider than its layout has it, that much more of it counts. */
float menu_dock_shift(void);   /* (host.c: how far out; 0 where the menus are 16:9) */
static const struct { int side; u8 points; } TILE_OUT[6] = {{-1, 1 << 0 | 1 << 5}, {-1, 1 << 0 | 1 << 5}, {1, 1 << 3 | 1 << 4}, {1, 1 << 1 | 1 << 2}, {1, 1 << 1 | 1 << 2}, {0, 0}};
static float hit_out(u64 k) {   /* (a hit point: how far out it goes) */
    float shift = menu_dock_shift();
    u64 p = ld64(k + 0x18);
    if (shift <= 0 || !guest(p)) return 0;
    char nm[25], tile[25];
    for (int i = 0; i < 24; i++) { nm[i] = (char)ld8(k + 0xb0 + (u64)i); tile[i] = (char)ld8(p + 0xb0 + (u64)i); }
    nm[24] = tile[24] = 0;
    if (strncmp(tile, "set_parts_btn_", 14) || nm[5] < '0' || nm[5] > '7') return 0;
    for (int i = 0; i < 6; i++)
        if (!strcmp(tile, mm_tile_pane[i])) {
            if (!(TILE_OUT[i].points >> (nm[5] - '0') & 1)) return 0;
            float x = mtx(k, 3) * (float)TILE_OUT[i].side;   /* (Smash's stands 37 short of the edge: to the edge) */
            return (float)TILE_OUT[i].side * (shift + (x > 850 && x < 970 ? 970 - x : 0));
        }
    return 0;
}
/* the point x, y (layout units) on the pane's button: its hit points' outline, else its box (cx, cy: its middle, a tile's without what is drawn out) */
static int over(u64 pane, float x, float y, float *cx, float *cy) {
    float hx[8], hy[8], out[8];
    int n = 0;
    for (u64 node = ld64(pane + 0x28); node != pane + 0x20 && guest(node) && n < 8; node = ld64(node + 8)) {
        u64 k = node - 8;
        char nm[8];
        for (int i = 0; i < 7; i++) nm[i] = (char)ld8(k + 0xb0 + i);
        nm[7] = 0;
        if (!strncmp(nm, "hit_0", 5)) { out[n] = hit_out(k); hx[n] = mtx(k, 3) + out[n]; hy[n] = mtx(k, 7); n++; }
    }
    float w = ldf(pane + 0x50) * fabsf(mtx(pane, 0)), h = ldf(pane + 0x54) * fabsf(mtx(pane, 5));
    *cx = mtx(pane, 3); *cy = mtx(pane, 7);
    if (n >= 3) {   /* (the outline: a point inside it is on the odd side of its edges) */
        int in = 0;
        float sx = 0, sy = 0;
        for (int i = 0, j = n - 1; i < n; j = i++) {
            if ((hy[i] > y) != (hy[j] > y) && x < (hx[j] - hx[i]) * (y - hy[i]) / (hy[j] - hy[i]) + hx[i]) in = !in;
            sx += hx[i] - out[i]; sy += hy[i];
        }
        *cx = sx / n; *cy = sy / n;
        return in;
    }
    u8 o = ld8(pane + 0x5b);
    float l = (o & 3) == 1 ? *cx : (o & 3) == 2 ? *cx - w : *cx - w / 2;
    float t = (o >> 2 & 3) == 1 ? *cy : (o >> 2 & 3) == 2 ? *cy + h : *cy + h / 2;
    if ((o & 3) == 1) *cx += w / 2; else if ((o & 3) == 2) *cx -= w / 2;
    if ((o >> 2 & 3) == 1) *cy -= h / 2; else if ((o >> 2 & 3) == 2) *cy += h / 2;
    return x >= l && x <= l + w && y <= t && y >= t - h;
}
static int drawn_out(u64 p, float x, float y, int depth, int *left) {   /* (the point is on a picture under p that is drawn wider than its layout has it) */
    for (u64 node = ld64(p + 0x28); node != p + 0x20 && guest(node) && --*left > 0; node = ld64(node + 8)) {
        u64 k = node - 8, vt = ld64(k);
        if (!(ld8(k + 0x58) & 1) || !ld8(k + 0x5a)) continue;
        if (guest(vt) && ld64(vt + 0x20) == 0x710005eb80ull) {   /* (a picture: host.c is_picture) */
            float is = fabsf(mtx(k, 0)), was = fabsf(ldf(k + 0x48) * mtx(p, 0)), w = ldf(k + 0x50) * is, h = ldf(k + 0x54) * fabsf(mtx(k, 5));
            if (was > 0.01f && is > was * 1.02f && fabsf(mtx(k, 4)) < 0.01f) {
                u8 o = ld8(k + 0x5b);
                float l = mtx(k, 3) - ((o & 3) == 1 ? 0 : (o & 3) == 2 ? w : w / 2), b = mtx(k, 7) - ((o >> 2 & 3) == 1 ? h : (o >> 2 & 3) == 2 ? 0 : h / 2);
                if (x >= l && x <= l + w && y >= b && y <= b + h) return 1;
            }
        }
        if (depth < 10 && drawn_out(k, x, y, depth + 1, left)) return 1;
    }
    return 0;
}
/* the same, and on what of the button is drawn out: at's own shape is then asked at the same height, a little inside its edge */
static int over_wide(u64 at, u64 part, float x, float y, float *cx, float *cy) {
    if (over(at, x, y, cx, cy)) return 1;
    int left = 300;
    if (fabsf(x) < 700 || menu_dock_shift() <= 0 || !guest(part)) return 0;
    float mx = *cx, my = *cy, a, b;   /* (its middle) */
    if ((x > 0) != (x > mx) || !over(at, mx, y, &a, &b) || !drawn_out(part, x, y, 0, &left)) return 0;
    for (float q = x; x > 0 ? q > mx : q < mx; q += x > 0 ? -16.0f : 16.0f)
        if (over(at, q, y, cx, cy)) return 1;
    *cx = mx; *cy = my;
    return 0;
}
/* (the animation lookup by name, main+0x37964b0: x0 the layout, x1 the name; returns the animation) */
static GuestFn *mm_lookup_orig;
static void mm_lookup(Cpu *c) {
    u64 layout = c->x[0], name = c->x[1];
    char nm[24] = {0};
    if (guest(name)) for (int i = 0; i < 23 && (nm[i] = (char)ld8(name + i)); i++) {}
    mm_lookup_orig(c);
    u64 anim = c->x[0];
    if (!anim || !guest(layout)) return;
    int tile = -1;
    for (int i = 0; i < 6; i++) if (!strcmp(nm, mm_tile_anim[i])) tile = i;
    if (strcmp(nm, "SelectOn") && tile < 0) return;
    u64 pane = 0;   /* (the button's own part: the first pane its layout holds) */
    for (int o = 0; o < 0x100 && !pane; o += 8) { u64 v; if (mm_read(&v, layout + o, 8) && is_pane(v)) pane = v; }
    char pn[25] = {0};
    if (pane && !mm_read(pn, pane + 0xb0, 24)) pn[0] = 0;
    if (tile >= 0 && strncmp(pn, "set_parts_center", 16)) return;   /* (other menus' "select_melee" and the like: not the main menu's) */
    static int said;
    if (said < 30) { said++; fprintf(stderr, "[mouse] a button's focus animation: %s of %s\n", nm, pane ? pn : "(no pane found)"); }
    for (int i = 0; i < mm_n; i++)
        if (mm_btn[i].anim == anim) { mm_btn[i].key = layout; mm_btn[i].pane = pane; mm_btn[i].tile = (u32)(tile + 1); return; }
    static int at;
    MmBtn *b = mm_n < MM_BTNS ? &mm_btn[mm_n++] : &mm_btn[at++ % MM_BTNS];   /* (the oldest made over when full) */
    b->key = layout; b->pane = pane; b->anim = anim; b->tile = (u32)(tile + 1);
}
/* (an animation switched on or off: x0 it, w1 on) */
static GuestFn *mm_enable_orig[3];
static void mm_enable(Cpu *c, int k) {
    u64 anim = c->x[0];
    if (c->x[1] & 1)
        for (int i = 0; i < mm_n; i++)
            if (mm_btn[i].anim == anim) {
                u64 key = mm_btn[i].tile ? mm_tiles[mm_btn[i].tile - 1] : mm_btn[i].key;
                if (key != mm_focus) {
                    mm_focus = key;
                    static int said;
                    u64 p = mm_btn[i].tile ? key : mm_btn[i].pane;
                    char nm[25] = {0};
                    if (said < 40 && mm_read(nm, p + 0xb0, 24)) {
                        said++;
                        nm[24] = 0;
                        fprintf(stderr, "[mouse] menu focus: %s (%s)\n", nm, mm_btn[i].tile ? "main menu tile" : "SelectOn");
                    }
                }
                mm_focus_at = rt_now_ns();
                break;
            }
    mm_enable_orig[k](c);
}
static void mm_enable0(Cpu *c) { mm_enable(c, 0); }
static void mm_enable1(Cpu *c) { mm_enable(c, 1); }
static void mm_enable2(Cpu *c) { mm_enable(c, 2); }
static void fx_group(Cpu *c);   /* (below) */
static void fx_list(Cpu *c), sl_update(Cpu *c), ed_cursor(Cpu *c), ed_update(Cpu *c);
static GuestFn *fx_group_orig, *fx_list_orig, *sl_orig, *ed_cursor_orig, *ed_orig;
void menu_mouse_install(void) {
    u64 o = rt_hook_function(0x71037964b0ull, rt_native(mm_lookup, "menu mouse: the buttons' focus animations"));
    if (o) mm_lookup_orig = rt_lookup(o);
    static const u64 en[3] = {0x7103798f70ull, 0x710379b660ull, 0x71037a0c60ull};
    GuestFn *fns[3] = {mm_enable0, mm_enable1, mm_enable2};
    int n = 0;
    for (int k = 0; k < 3; k++) {
        u64 e = rt_hook_function(en[k], rt_native(fns[k], "menu mouse: a button's focus"));
        if (e) { mm_enable_orig[k] = rt_lookup(e); n++; }
    }
    fprintf(stderr, "[mouse] the menus' pointer: %s\n", o && n == 3 ? "on" : "NOT hooked");
    if (!o || n < 3) mm_n = -1;
    u64 g = rt_hook_function(0x710376bce0ull, rt_native(fx_group, "menu mouse: a menu's buttons")), l = rt_hook_function(0x710377d840ull, rt_native(fx_list, "menu mouse: a list's rows"));
    if (g) fx_group_orig = rt_lookup(g);
    if (l) fx_list_orig = rt_lookup(l);
    fprintf(stderr, "[mouse] the button under the pointer lit at once: %s\n", g && l ? "on" : "NOT hooked");
    u64 s = rt_hook_function(0x7103786ac0ull, rt_native(sl_update, "menu mouse: a slider"));
    if (s) sl_orig = rt_lookup(s);
    fprintf(stderr, "[mouse] the sliders: %s\n", s ? "on" : "NOT hooked");
    u64 e = rt_hook_function(0x7101eb6e70ull, rt_native(ed_cursor, "menu mouse: the stage editor's cursor")), u = rt_hook_function(0x71023ccd20ull, rt_native(ed_update, "menu mouse: the stage editor"));
    if (e) ed_cursor_orig = rt_lookup(e);
    if (u) ed_orig = rt_lookup(u);
    fprintf(stderr, "[mouse] the stage editor's cursor: %s\n", e && u ? "on" : "NOT hooked");
}

/* (hle_hid.c, player 1's buttons, read in the logic frames) the d-pad towards the button under the pointer, A, B.
 * The buttons kept are the game's panes, read here at every logic frame: a menu that goes (a scene changed - HDR's online
 * match picked, 2026-12-16: a page decommitted 4 ms before, read here, the game crashed) takes their memory with it. So
 * they are read guarded, as gpu_d3d11.c read_guarded reads: a page gone is a fault left to this, and every button kept
 * is forgotten - the next menu's are kept again as it makes them. */
#ifdef _WIN32
#define MM_NOINLINE __declspec(noinline)
#else
#define MM_NOINLINE __attribute__((noinline))
#endif
#define MM_ROOTS 32
static struct { volatile u64 root, at; } mm_root[MM_ROOTS];
static MM_NOINLINE u64 mm_decide(void);
u64 menu_mouse_buttons(void) {
#ifdef _WIN32
    volatile int ok = 1;
    u64 r = 0;
    rt_probing = 1;
    __try { r = mm_decide(); } __except (EXCEPTION_EXECUTE_HANDLER) { ok = 0; }
    rt_probing = 0;
    if (ok) return r;
    static int said;
    if (said++ < 5) fprintf(stderr, "[mouse] a menu's buttons gone with its memory: the buttons kept forgotten\n");
    mm_n = 0;
    memset(mm_tiles, 0, sizeof mm_tiles);
    memset(mm_root, 0, sizeof mm_root);
    mm_focus = 0;
    mm_over = 0;
    return 0;
#else
    return mm_decide();
#endif
}
/* ---- the buttons a menu's own layout says (2026-12-23: every menu) ----
 * Many menus (the rules, options, lists, popups) do not light their buttons one by one: one frame, a part named
 * "..cursor", "..pointer" or "..csr..", goes from button to button, and only it has a "SelectOn". So the buttons are
 * found in the layouts themselves too: every button's part holds a pane named "hit" (or points "hit_00"..), its place
 * and size; and the one in focus is the one that frame stands on. The layouts on the screen are the ones the game laid
 * out just now (host.c pane_calc tells each: menu_mouse_root). Only the layout the focus is in counts - a popup's
 * buttons, not the ones it covers - and, in any, a button back. */
void menu_mouse_root(u64 root) {
    int k = 0, old = 0;
    for (; k < MM_ROOTS && mm_root[k].root != root; k++) if (mm_root[k].at < mm_root[old].at) old = k;
    if (k == MM_ROOTS) { k = old; mm_root[k].root = root; }
    mm_root[k].at = rt_now_ns();
}
static void name_of(u64 p, char nm[25]) {
    for (int i = 0; i < 24; i++) nm[i] = (char)ld8(p + 0xb0 + (u64)i);
    nm[24] = 0;
}
static u64 root_of(u64 p) {
    for (u64 q; (q = ld64(p + 0x18)) != 0 && guest(q);) p = q;
    return p;
}
static int is_frame(const char *nm) { return strstr(nm, "cursor") || strstr(nm, "pointer") || strstr(nm, "csr") || strstr(nm, "crs"); }
/* the part a "hit" is of, and whether the point is on it */
static int on_hit(u64 part, u64 hit, float x, float y, float *cx, float *cy) {
    if (!hit) return over_wide(part, part, x, y, cx, cy);
    float w = ldf(hit + 0x50) * fabsf(mtx(hit, 0)), h = ldf(hit + 0x54) * fabsf(mtx(hit, 5));
    *cx = mtx(hit, 3);
    *cy = mtx(hit, 7);
    if (w <= 4 || h <= 4) return 0;
    return (fabsf(x - *cx) <= w / 2 && fabsf(y - *cy) <= h / 2) || over_wide(hit, part, x, y, cx, cy);
}
typedef struct { u64 part, hit; float cx, cy, d; int back; } Found;
static int mm_budget;
static void hits_under(u64 p, int depth, int back, float x, float y, Found *f) {
    int guard = 400;
    for (u64 node = ld64(p + 0x28); node != p + 0x20 && guest(node) && guard-- > 0 && mm_budget-- > 0; node = ld64(node + 8)) {
        u64 k = node - 8;
        if (!(ld8(k + 0x58) & 1) || !ld8(k + 0x5a)) continue;   /* (hidden, or seen through altogether) */
        char nm[25];
        name_of(k, nm);
        if (!strncmp(nm, "hit", 3) && (!nm[3] || nm[3] == '_')) {
            float cx, cy;
            u64 hit = nm[3] ? 0 : k;
            if (!on_hit(p, hit, x, y, &cx, &cy)) continue;
            float d = (cx - x) * (cx - x) + (cy - y) * (cy - y);
            if (d < f->d) { f->part = p; f->hit = hit; f->cx = cx; f->cy = cy; f->d = d; f->back = back; }
            continue;
        }
        if (depth < 14 && !is_frame(nm)) hits_under(k, depth + 1, back || strstr(nm, "back") || strstr(nm, "return"), x, y, f);
    }
}
/* the button in focus: its pane, its middle, and whether it is a frame that goes from one to the next */
static u64 focus_at(float *fx, float *fy, int *frame) {
    u64 fp = mm_focus;
    for (int i = 0; i < mm_n; i++) if (mm_btn[i].key == mm_focus && !mm_btn[i].tile) fp = mm_btn[i].pane;
    *frame = 0;
    if (!fp || !shown(fp)) return 0;
    u64 q = fp;
    for (int d = 0; q && d < 4; d++, q = ld64(q + 0x18)) {
        char nm[25];
        name_of(q, nm);
        if (strstr(nm, "cursor") || strstr(nm, "pointer") || !strncmp(nm, "set_parts_btn_csr", 17)) { fp = q; *frame = 1; break; }
        if (!strncmp(nm, "csr", 3) || !strncmp(nm, "crs", 3)) { *frame = 1; fp = ld64(q + 0x18); }
    }
    if (!fp || !guest(fp)) return 0;
    if (*frame) { *fx = mtx(fp, 3); *fy = mtx(fp, 7); }
    else { if (!is_pane(fp)) return 0; over(fp, 0, 0, fx, fy); }
    return fp;
}
/* ---- the pointer over a button lights it at once (2026-12-23) ----
 * Most of the game's menus - every one its scripts make, and most of the others - keep their buttons in one of two objects
 * of its menu library (main.reloc.bin read, 2026-12-23), whose update moves the focus as the d-pad says:
 *   - a group of buttons, main+0x376bce0 its update (x0 the group): +0x1b8 the root of a map (a node: +0 / +8 its two sides,
 *     +0x20 a button's number, +0x28 the button), +0x250 the number of the one in focus, +0x258 / +0x25c one to be pressed,
 *     one just pressed (-1: none), +0x280 left with B, +0x282 / +0x283 the focus changed by the script, by the player;
 *     +0x16 it is the group the player is in; +0x3a, +0x3b, +0x3c held still. main+0x376d990 (x0 the group, w1 the number,
 *     w2 1: with no sound) moves the focus: what the update itself calls once it knows which way the d-pad went.
 *   - a list that scrolls, main+0x377d840 its update: +0x168 / +0x170 the rows there are (each: +0x20 -> its pane, +0x28 its
 *     button, +0x30 which of the list's it shows now), +0x210 / +0x214 the list's top and bottom on the screen, +0x288 how
 *     many it has, +0x2a0 the one in focus, +0x2a8 one to go to at the next update (-1: none), +0x49 a list without a focus.
 *   - a button: +0x68 its pane named in its "Hit", +0x98 -> +0x18 its layout's first pane, +0x1c2 it can be chosen.
 * So while the pointer moves, the button under it is given to those: the focus is there within the frame, with the game's
 * own sound and help text, however far it was, and nothing is pressed for it. A click then is only A. A menu not made of
 * these (a few old ones) is walked with the d-pad as before. */
static GuestFn *fx_group_orig, *fx_list_orig;
static volatile u64 fx_over_at;       /* (a group or a list the player is in has a button under the pointer) */
static volatile int fx_there;         /* (and that is the one in focus) */
static volatile u64 fx_want;          /* (a click: until then, though the pointer stands still) */
static int outline(u64 pane) {        /* (its shape is given by points) */
    int n = 0, guard = 64;
    if (!guest(pane)) return 0;
    for (u64 node = ld64(pane + 0x28); node != pane + 0x20 && guest(node) && guard-- > 0; node = ld64(node + 8)) {
        char nm[6];
        for (int i = 0; i < 5; i++) nm[i] = (char)ld8(node - 8 + 0xb0 + (u64)i);
        nm[5] = 0;
        n += !strcmp(nm, "hit_0");
    }
    return n >= 3;
}
/* The main menu's submenus (Vault, Spirits, Online, Games & More) are not laid out over the screen as the first page is:
 * each stands further back, turned, and the menu flies there, seen through a camera. The panes' places are then the
 * places out there, and where a button is on the screen is that through the camera's matrix. The game keeps it in the
 * button itself (the slanted ones, vtable main+0x5240840): +0x1be it is seen that way, +0x370 the matrix by columns
 * (main+0x379f0f0 reads them so for its own test: x' = M0 x + M4 y + M8 z + M12, y' at +4, w' at +0xc; the screen
 * at 960 x' / w', 540 y' / w'), +0x350 how many sides it has, +0x1d0 the sides, 0x30 each, a side's first point's pane
 * at its +0x20. */
static float fx_cam[16];
static u64 fx_cam_at, fx_far_at;   /* (when it was last read; when from a button standing further back) */
static int through(const float *m, const float *p, float *x, float *y) {
    float w = m[3] * p[0] + m[7] * p[1] + m[11] * p[2] + m[15];
    if (fabsf(w) < 1e-6f) return 0;
    *x = 960 * (m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12]) / w;
    *y = 540 * (m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13]) / w;
    return 1;
}
static int inside(const float *hx, const float *hy, int n, float x, float y, float *cx, float *cy) {
    int in = 0;
    *cx = *cy = 0;
    for (int i = 0, j = n - 1; i < n; j = i++) {
        if ((hy[i] > y) != (hy[j] > y) && x < (hx[j] - hx[i]) * (y - hy[i]) / (hy[j] - hy[i]) + hx[i]) in = !in;
        *cx += hx[i] / (float)n; *cy += hy[i] / (float)n;
    }
    return in;
}
/* seen through the camera: 1 the point is on it, 0 not, -1 it is not seen that way */
static int fx_far(u64 b, u64 box, float x, float y, float *cx, float *cy) {
    int slanted = ld64(b) == 0x7105240840ull;
    u64 now = rt_now_ns();
    if (slanted && ld8(b + 0x1be)) {
        for (int i = 0; i < 16; i++) fx_cam[i] = ldf(b + 0x370 + 4 * (u64)i);
        fx_cam_at = now;
    } else if (now - fx_cam_at > 200000000ull || !guest(box) || fabsf(mtx(box, 11)) < 1) return -1;
    float hx[8], hy[8], p[3], mx = 0, my = 0;
    int n = slanted ? (i32)ld32(b + 0x350) : 0;
    if (n >= 3 && n <= 8) {
        for (int i = 0; i < n; i++) {
            u64 k = ld64(b + 0x1d0 + 0x30 * (u64)i + 0x20);
            if (!guest(k)) return 0;
            for (int j = 0; j < 3; j++) p[j] = mtx(k, 4 * j + 3);
            if (fabsf(p[2]) > 1) fx_far_at = now;
            if (!through(fx_cam, p, &hx[i], &hy[i])) return 0;
            mx += hx[i] / (float)n; my += hy[i] / (float)n;
            float out = hit_out(k);
            if (out != 0) { p[0] += out; if (!through(fx_cam, p, &hx[i], &hy[i])) return 0; }   /* (a main menu tile's, drawn out) */
        }
        int in = inside(hx, hy, n, x, y, cx, cy);
        *cx = mx; *cy = my;
        return in;
    } else {   /* (a plain one: its box's corners) */
        if (!guest(box)) return 0;
        u8 o = ld8(box + 0x5b);
        float w = ldf(box + 0x50), h = ldf(box + 0x54);
        float l = (o & 3) == 1 ? 0 : (o & 3) == 2 ? -w : -w / 2, t = (o >> 2 & 3) == 1 ? 0 : (o >> 2 & 3) == 2 ? h : h / 2;
        n = 4;
        for (int i = 0; i < 4; i++) {
            float u = i == 1 || i == 2 ? l + w : l, v = i < 2 ? t : t - h;
            for (int j = 0; j < 3; j++) p[j] = mtx(box, 4 * j) * u + mtx(box, 4 * j + 1) * v + mtx(box, 4 * j + 3);
            if (!through(fx_cam, p, &hx[i], &hy[i])) return 0;
        }
    }
    return inside(hx, hy, n, x, y, cx, cy);
}
static int fx_button(u64 b, float x, float y, float *d) {   /* (the point is on the button; how far from its middle) */
    u64 hit = ld64(b + 0x68), l = ld64(b + 0x98), root = guest(l) ? ld64(l + 0x18) : 0, part = guest(root) ? ld64(root + 0x18) : 0, at;
    float cx, cy;
    if (!ld8(b + 0x1c2)) return 0;
    if (!guest(hit)) hit = 0;
    if (!guest(root)) root = 0;
    at = outline(hit) ? hit : outline(root) ? root : outline(part) ? part : hit ? hit : part;
    if (!guest(at) || !shown(root ? root : at)) return 0;
    int far_on = fx_far(b, at, x, y, &cx, &cy);
    if (!far_on) return 0;
    if (far_on < 0) {
        if (!outline(at) && ldf(at + 0x50) * fabsf(mtx(at, 0)) > 1900 && ldf(at + 0x54) * fabsf(mtx(at, 5)) > 1060) return 0;   /* (a whole screen: no button) */
        if (!over_wide(at, root ? root : part, x, y, &cx, &cy)) return 0;
    }
    *d = (cx - x) * (cx - x) + (cy - y) * (cy - y);
    return 1;
}
static int bar_held(void), sl_held(void);   /* (below) */
static int fx_wants(float *x, float *y) {
    if (!tagc_player()) return 0;   /* (a name's controls over the list: the pointer is theirs) */
    if (bar_held() || sl_held()) return 0;   /* (a scroll bar or a slider held: nothing is lit on the way) */
    if (mm_n < 0 || mm_px == 1 << 30 || !menu_mouse_wants()) return 0;
    *x = mm_px / 16.0f;
    *y = mm_py / 16.0f;
    return 1;
}
static int pal_group(Cpu *c, u64 g);   /* (below) */
static int fx_now(void) { u64 now = rt_now_ns(); return now - mm_moved_at < 120000000ull || now < fx_want; }
static void fx_say(int which) {   /* (each kind of menu a few times: how it was found is what a report needs) */
    static const char *what[3] = {"a menu's button", "a list's row", "a submenu's button, seen through the menu's camera"};
    static int said[3];
    if (said[which]++ < 3) fprintf(stderr, "[mouse] the pointer lights %s\n", what[which]);
}
static void fx_group(Cpu *c) {
    u64 g = c->x[0], in = c->x[1];
    fx_group_orig(c);
    float x, y, best = 1e12f, d;
    if (guest(g) && pal_group(c, g)) return;   /* (the main menu's side bar, open: the pointer is its alone) */
    if (!guest(g) || !fx_wants(&x, &y) || !picks(g) || !ld8(g + 0x16) || ld8(g + 0x3a) || ld8(g + 0x3b) || ld8(g + 0x3c)) return;
    if (guest(in) && guest(in = ld64(in + 8)) && !ld8(in + 0x4aa)) return;   /* (its layout is given no input now: another page has it) */
    if (ld32(g + 0x258) != ~0u || ld32(g + 0x25c) != ~0u || ld8(g + 0x280)) return;   /* (it has just been left, or one pressed) */
    u64 st[40];
    int n = 0, id = -1, guard = 600;
    u64 node = ld64(g + 0x1b8);
    if (guest(node)) st[n++] = node;
    while (n > 0 && guard-- > 0) {
        node = st[--n];
        for (int k = 0; k < 2; k++) { u64 q = ld64(node + 8 * (u64)k); if (guest(q) && n < 40) st[n++] = q; }
        u64 b = ld64(node + 0x28);
        if (guest(b) && fx_button(b, x, y, &d) && d < best) { best = d; id = (int)ld32(node + 0x20); }
    }
    if (id < 0) return;
    if ((int)ld32(g + 0x250) != id && fx_now()) {
        Cpu was = *c;
        c->sp = (c->sp - 0x100) & ~15ull;
        c->x[0] = g; c->x[1] = (u32)id; c->x[2] = 0;
        rt_call(c, 0x710376d990ull);
        *c = was;
        st8(g + 0x282, 0);   /* (as the d-pad leaves them) */
        st8(g + 0x283, 1);
        fx_say(rt_now_ns() - fx_far_at < 1000000 ? 2 : 0);
    }
    fx_there = (int)ld32(g + 0x250) == id;
    fx_over_at = rt_now_ns();
}
/* ---- the scroll bars (2026-12-25) ----
 * A list draws its own: +0x315 it is longer than what is shown of it, +0x198 the knob's pane, +0x1a0 the part of it whose length
 * says how much is shown, +0x300 where the knob stands at the top, +0x304 how far it goes down; +0x218 to +0x21c the bar's left and
 * right. +0x260 how far the list is scrolled, +0x268 least and +0x26c most, +0x264 where to and +0x248 how much of the way each
 * update (main+0x377de98), +0x270 how much is shown, +0x274 a row's height, +0x278 what is over the first, +0x28c how many beside
 * each other.
 * Held with the left button it goes with the pointer; pressed beside its knob, the knob comes there first. As it is let go, the
 * list is left at a whole row, and the focus - it stays where it was while the bar moves - goes to the nearest row still shown:
 * left on one no longer there, the d-pad's next press would have taken the list back to it.
 * The wheel turns it too, wherever in that menu the pointer is (his next request): a notch is a quarter of what is shown, a whole
 * number of rows and one at least; the list glides there with the same sounds, and then the row under the pointer has the focus. */
typedef struct { float x0, x1, y0, y1, top, travel, half; } Bar;   /* (on the screen; top: the knob's middle at the top) */
static struct { volatile u64 list, at; float x0, x1, y0, y1; } bar_seen[4];
static struct { volatile u64 list; volatile int fresh, let_go, wheel, turn; u64 since; float y0, s0; } bar;   /* (the one held; let_go: updates since; wheel: by it, turn: notches not yet gone) */
static int bar_on(float x, float y, u64 *list) {   /* (the pointer on a menu's bar) */
    u64 now = rt_now_ns();
    for (int i = 0; i < 4; i++)
        if (bar_seen[i].list && now - bar_seen[i].at < 100000000ull && x >= bar_seen[i].x0 && x <= bar_seen[i].x1 && y >= bar_seen[i].y0 && y <= bar_seen[i].y1) {
            if (list) *list = bar_seen[i].list;
            return 1;
        }
    return 0;
}
static u64 bar_near(float x, float y) {   /* (the bar the wheel turns: the one under the pointer, else the nearest in this menu) */
    u64 now = rt_now_ns(), l = 0;
    float best = 1e9f;
    if (bar_on(x, y, &l)) return l;
    for (int i = 0; i < 4; i++) {
        float d = fabsf((bar_seen[i].x0 + bar_seen[i].x1) / 2 - x) + (y < bar_seen[i].y0 ? bar_seen[i].y0 - y : y > bar_seen[i].y1 ? y - bar_seen[i].y1 : 0);
        if (bar_seen[i].list && now - bar_seen[i].at < 100000000ull && d < best) { best = d; l = bar_seen[i].list; }
    }
    return l;
}
static int bar_held(void) { return bar.list != 0 && !bar.let_go; }
static int bar_of(u64 l, u64 in, Bar *b) {
    u64 knob, p, len;
    if (!ld8(l + 0x315) || !ld8(l + 0x16) || !guest(in) || !guest(in = ld64(in + 8)) || !ld8(in + 0x4aa)) return 0;
    if (!guest(knob = ld64(l + 0x198)) || !shown(knob) || !guest(p = ld64(knob + 0x18))) return 0;
    float sy = mtx(p, 5), wide = (ldf(l + 0x21c) - ldf(l + 0x218)) / 2 * fabsf(mtx(p, 0));
    b->travel = ldf(l + 0x304) * sy;
    b->top = mtx(knob, 7) + (ldf(l + 0x300) - ldf(knob + 0x34)) * sy;
    b->half = guest(len = ld64(l + 0x1a0)) ? fabsf(ldf(len + 0x50) * ldf(len + 0x48)) * sy / 2 : 20;
    if (!(sy > 0.05f && b->travel > 4 && b->travel < 2000 && b->half >= 0 && b->half < 1000 && ldf(l + 0x26c) - ldf(l + 0x268) > 0.5f)) return 0;
    wide = wide > 60 ? 60 : wide > 18 ? wide : 18;
    b->x0 = mtx(knob, 3) - wide; b->x1 = mtx(knob, 3) + wide;
    b->y0 = b->top - b->travel - b->half - 8; b->y1 = b->top + b->half + 8;
    return 1;
}
static float whole_row(u64 l, float s) {   /* (the scroll nearest to s that has a row at the top, or the end) */
    float lo = ldf(l + 0x268), hi = ldf(l + 0x26c), row = ldf(l + 0x274), first = ldf(l + 0x278);
    if (!(row > 1) || ld8(l + 0x49)) return s;
    float a = clampf(first + floorf((s - first) / row + 0.5f) * row, lo, hi);
    return hi - s < fabsf(a - s) ? hi : a;
}
static int nearest_row(u64 l) {   /* (the focus, or where it goes to be in sight; -1 it is) */
    int at = (i32)ld32(l + 0x2a0), n = (i32)ld32(l + 0x288), side = (i32)ld32(l + 0x28c);
    float row = ldf(l + 0x274), s = ldf(l + 0x260) - ldf(l + 0x278);
    if (ld8(l + 0x49) || at < 0 || n <= 0 || side < 1 || !(row > 1)) return -1;
    int line = at / side, first = (int)ceilf(s / row - 0.1f), last = (int)floorf((s + ldf(l + 0x270)) / row + 0.1f) - 1;
    if (last < first) last = first;
    int to = line < first ? first : line > last ? last : line;
    if (to == line) return -1;
    to = to * side + at % side;
    return to >= n ? n - 1 : to < 0 ? 0 : to;
}
static int row_under(u64 l, float x, float y) {   /* (the list's row at x, y; -1 none) */
    float best = 1e12f, d;
    int id = -1;
    if (!picks(l) || !ld8(l + 0x16) || ld8(l + 0x49) || (i32)ld32(l + 0x288) <= 0 || ld32(l + 0x2a8) != ~0u || ld32(l + 0x2b0) != ~0u ||
        540 - y < ldf(l + 0x210) - 6 || 540 - y > ldf(l + 0x214) + 6) return -1;
    u64 v = ld64(l + 0x168), e = ld64(l + 0x170);
    for (int guard = 200; guest(v) && v < e && guard-- > 0; v += 8) {
        u64 it = ld64(v), b;
        if (!guest(it)) continue;
        int i = (i32)ld32(it + 0x30);
        if (i < 0 || i >= (i32)ld32(l + 0x288) || !guest(b = ld64(it + 0x28))) continue;
        if (fx_button(b, x, y, &d) && d < best) { best = d; id = i; }
    }
    return id;
}
static float wheel_step(u64 l) {
    float row = ldf(l + 0x274), page = ldf(l + 0x270);
    if (!(page > 1)) page = 400;
    if (!(row > 1) || ld8(l + 0x49)) return page / 4;
    float n = floorf(page / 4 / row + 0.5f);
    return row * (n < 1 ? 1 : n);
}
static void bar_turned(u64 l, float lo, float hi, float s) {   /* (the wheel has it, before its update) */
    static float to;
    static int stands;
    int n = __atomic_exchange_n(&bar.turn, 0, __ATOMIC_ACQ_REL);
    if (n) {
        int fresh = bar.fresh;
        if (fresh || (to - s) * (float)n > 0) to = s;   /* (begun, or turned back on the way: from here) */
        to = clampf(whole_row(l, clampf(to - (float)n * wheel_step(l), lo, hi)), lo, hi);
        bar.fresh = 0;
        stands = 0;
        if (fresh && fabsf(to - s) > 0.4f) ui_scroll_start();
    }
    if (fabsf(to - s) > 0.01f) {
        stands = 0;
        stf(l + 0x264, to);
        stf(l + 0x248, 0.35f);
        stf(l + 0x24c, 0);
        st8(l + 0x338, 0);
        if (fabsf(to - s) > 0.4f) ui_scroll_moves(to > s);
    } else if (++stands > 2) {   /* (there, its rows laid out where they are now) */
        int at = mm_px != 1 << 30 ? row_under(l, mm_px / 16.0f, mm_py / 16.0f) : -1;
        if (at < 0) at = nearest_row(l);
        if (at >= 0 && (i32)ld32(l + 0x2a0) != at && ld32(l + 0x2a8) == ~0u) st32(l + 0x2a8, (u32)at);
        bar.wheel = 0;
        bar.list = 0;
    }
}
static void bar_look(u64 l, u64 in) {   /* (before a list's update) */
    Bar b;
    u64 now = rt_now_ns();
    if (!bar_of(l, in, &b)) { if (bar.list == l) bar.list = 0; return; }
    int k = 0;
    for (int i = 0; i < 4; i++) { if (bar_seen[i].list == l) { k = i; break; } if (bar_seen[i].at < bar_seen[k].at) k = i; }
    bar_seen[k].list = 0;
    bar_seen[k].x0 = b.x0; bar_seen[k].x1 = b.x1; bar_seen[k].y0 = b.y0; bar_seen[k].y1 = b.y1;
    bar_seen[k].at = now;
    bar_seen[k].list = l;
    ui_scroll_ready();
    if (bar.list != l) { if (bar.list && now - bar.since > 500000000ull) bar.list = 0; return; }   /* (the menu it was in is gone) */
    bar.since = now;
    float lo = ldf(l + 0x268), hi = ldf(l + 0x26c), s = ldf(l + 0x260);
    if (bar.wheel) { bar_turned(l, lo, hi, s); return; }
    if (bar.let_go) {
        int to = -1;
        if (bar.let_go++ == 1) {
            float w = whole_row(l, s);
            if (fabsf(w - s) > 0.01f) { stf(l + 0x264, w); stf(l + 0x248, 0.5f); }
        } else if (ldf(l + 0x248) == 0 || bar.let_go > 60) {
            to = nearest_row(l);
            if (to >= 0 && ld32(l + 0x2a8) == ~0u) st32(l + 0x2a8, (u32)to);
            bar.list = 0;
        }
        return;
    }
    static float y;
    if (mm_px != 1 << 30) y = mm_py / 16.0f;   /* (past the window's edge: where it was last) */
    if (bar.fresh) {
        float knob = b.top - b.travel * (s - lo) / (hi - lo);
        bar.fresh = 0;
        bar.y0 = y;
        bar.s0 = fabsf(y - knob) <= b.half + 4 ? s : clampf(lo + (b.top - y) / b.travel * (hi - lo), lo, hi);
        ui_scroll_start();
        static int said;
        if (said++ < 4) fprintf(stderr, "[mouse] a scroll bar held: %.0f of %.0f to %.0f, its knob %.0f to %.0f down the screen\n", s, lo, hi, b.top, b.top - b.travel);
    }
    float to = clampf(bar.s0 + (bar.y0 - y) / b.travel * (hi - lo), lo, hi);
    if (fabsf(to - s) > 0.01f) {
        stf(l + 0x264, to);
        stf(l + 0x248, 1);
        stf(l + 0x24c, 0);
        st8(l + 0x338, 0);   /* (not its own sound for that) */
        if (fabsf(to - s) > 0.4f) ui_scroll_moves(to > s);
    }
    if (!mm_held[0]) bar.let_go = 1;
}
static void fx_list(Cpu *c) {
    u64 l = c->x[0];
    float x, y;
    int id = -1;
    if (guest(l)) bar_look(l, c->x[1]);
    if (guest(l) && fx_wants(&x, &y) && !bar_on(x, y, NULL)) {
        id = row_under(l, x, y);
        if (id >= 0 && (int)ld32(l + 0x2a0) != id && fx_now()) { st32(l + 0x2a8, (u32)id); fx_say(1); }
    }
    fx_list_orig(c);
    if (id >= 0) { fx_there = (int)ld32(l + 0x2a0) == id; fx_over_at = rt_now_ns(); }
}
/* ---- the sliders (2026-12-25: the sound screen's volumes) ----
 * The menu library's LayoutRangeSlider, its update main+0x3786ac0: +0x15 it can be set, +0x16 in focus, +0xd8 0 a level one, else an
 * upright one, +0xf8 the bar's pane (slider_bar), +0x100 the knob's (slider_btn), +0x170 and +0x174 the values at its two ends,
 * +0x178 the step, +0x190 the bar's length, +0x17c how far along it the knob is, +0x1b1 the knob is held.
 * The game can already drag it: given a pointer (+0xd0, for each update it is there; at +0x1a0, in a 1920x1080 picture from its
 * top left) that comes down on the knob, the knob goes with it, with the sounds, the numbers and the volume as by the d-pad. No
 * pointer is ever given on a console's pad, so this gives it the mouse's: first the knob's own middle, which is what takes hold
 * of it, then where the knob is to be, at one of its steps. It is worked out from the bar as drawn, not as laid out: the picture
 * may be wider than 16:9, or the menu under a camera.
 * The row it is in gets the focus first, the way it does of being pointed at (the screen's script then gives it to the slider:
 * were the slider to take it by itself, the one before would keep it too, and the d-pad move both). */
typedef struct { u64 bar, knob; int up; float len, lo, k, half, x0, x1, y0, y1; } Slide;   /* (lo: where its start is on the screen; k: a unit of its length there) */
enum { SL_ASKED = 1, SL_TAKEN, SL_GOES, SL_LEFT };
static struct { volatile u64 s, at; float x0, x1, y0, y1; } sl_seen[6];
static struct { volatile u64 s; volatile int state; volatile u64 since, asked; float x, y, off; int mine; } sl;   /* (the one held; off: the pointer from the knob's middle) */
static int sl_held(void) { return sl.s != 0 && sl.state != SL_ASKED; }
static int sl_on(float x, float y, u64 *s) {   /* (the pointer on a menu's slider) */
    u64 now = rt_now_ns();
    for (int i = 0; i < 6; i++)
        if (sl_seen[i].s && now - sl_seen[i].at < 100000000ull && x >= sl_seen[i].x0 && x <= sl_seen[i].x1 && y >= sl_seen[i].y0 && y <= sl_seen[i].y1) {
            *s = sl_seen[i].s;
            return 1;
        }
    return 0;
}
static int sl_of(u64 s, u64 in, Slide *b) {
    if (!ld8(s + 0x15) || !guest(in) || !guest(in = ld64(in + 8)) || !ld8(in + 0x4aa)) return 0;
    if (!guest(b->bar = ld64(s + 0xf8)) || !guest(b->knob = ld64(s + 0x100)) || !shown(b->knob)) return 0;
    b->up = ld32(s + 0xd8) != 0;
    b->len = ldf(s + 0x190);
    float w = fabsf(ldf(b->bar + 0x50) * mtx(b->bar, 0)), h = fabsf(ldf(b->bar + 0x54) * mtx(b->bar, 5)), x = mtx(b->bar, 3), y = mtx(b->bar, 7);
    u8 o = ld8(b->bar + 0x5b);
    if ((o & 3) == 1) x += w / 2; else if ((o & 3) == 2) x -= w / 2;
    if ((o >> 2 & 3) == 1) y -= h / 2; else if ((o >> 2 & 3) == 2) y += h / 2;
    if (!(b->len > 20 && b->len < 4000 && w > 1 && h > 1 && w < 4000 && h < 4000) || ldf(s + 0x170) == ldf(s + 0x174)) return 0;
    b->k = (b->up ? h : w) / b->len;
    b->lo = b->up ? y + h / 2 : x - w / 2;
    b->half = fabsf(b->up ? ldf(b->knob + 0x54) * ldf(b->knob + 0x4c) : ldf(b->knob + 0x50) * ldf(b->knob + 0x48)) / 2;
    b->half = b->half > 40 ? 40 : b->half < 10 ? 10 : b->half;
    float along = b->half * b->k, beside = 48 * b->k, thick = (b->up ? w : h) / 2;
    if (beside < thick) beside = thick;
    b->x0 = x - (b->up ? beside : w / 2 + along); b->x1 = x + (b->up ? beside : w / 2 + along);
    b->y0 = y - (b->up ? h / 2 + along : beside); b->y1 = y + (b->up ? h / 2 + along : beside);
    return 1;
}
static float sl_along(const Slide *b, float x, float y) { return (b->up ? b->lo - y : x - b->lo) / b->k; }
/* (a pane's middle as the slider's update reckons it: the places above it added up, from the picture's top left) */
static void sl_middle(u64 p, float *x, float *y) {
    float w = fabsf(ldf(p + 0x50) * ldf(p + 0x48)), h = fabsf(ldf(p + 0x54) * ldf(p + 0x4c)), a = ldf(p + 0x30), b = ldf(p + 0x34);
    u8 o = ld8(p + 0x5b);
    if ((o & 3) == 1) a += w / 2; else if ((o & 3) == 2) a -= w / 2;
    if ((o >> 2 & 3) == 1) b -= h / 2; else if ((o >> 2 & 3) == 2) b += h / 2;
    for (int guard = 40; guest(p = ld64(p + 0x18)) && guard-- > 0; ) { a += ldf(p + 0x30); b += ldf(p + 0x34); }
    *x = a + 960; *y = 540 - b;
}
static float sl_step(u64 s, float at, float len) {   /* (the nearest of its steps; a hair past it, as the game rounds a value down) */
    float a = ldf(s + 0x170), b = ldf(s + 0x174), n = fabsf(b - a) / ldf(s + 0x178);
    at = clampf(at, 0, len);
    if (!(n >= 1 && n <= 1000)) return at;
    float hair = 0.1f * len / n;
    if (hair > 0.05f) hair = 0.05f;
    return floorf(at / len * n + 0.5f) / n * len + (a > b ? -hair : hair);
}
static void sl_update(Cpu *c) {
    u64 s = c->x[0], now = rt_now_ns();
    Slide b;
    if (!guest(s) || !sl_of(s, c->x[1], &b)) {
        if (guest(s) && sl.s == s) { if (sl.state == SL_GOES) st16(s + 0x1b0, 0); sl.s = 0; }   /* (its page is not the one in use now: let go) */
        sl_orig(c);
        return;
    }
    int k = 0;
    for (int i = 0; i < 6; i++) { if (sl_seen[i].s == s) { k = i; break; } if (sl_seen[i].at < sl_seen[k].at) k = i; }
    sl_seen[k].s = 0;
    sl_seen[k].x0 = b.x0; sl_seen[k].x1 = b.x1; sl_seen[k].y0 = b.y0; sl_seen[k].y1 = b.y1;
    sl_seen[k].at = now;
    sl_seen[k].s = s;
    if (sl.s != s) { sl_orig(c); return; }
    sl.since = now;
    if (sl.state == SL_ASKED && !ld8(s + 0x16) && now - sl.asked < 250000000ull) { fx_want = now + 100000000ull; sl_orig(c); return; }
    float x, y;
    if (sl.state == SL_ASKED) {   /* (on the knob: held where it was taken; beside it, the knob comes to the pointer) */
        float at = ldf(s + 0x17c);
        sl.off = sl_along(&b, sl.x, sl.y) - at;
        if (fabsf(sl.off) > b.half) sl.off = 0;
        sl.mine = !ld8(s + 0x16);
        static int said;
        if (said++ < 6) fprintf(stderr, "[mouse] a slider held: %.0f of %.0f along, values %g to %g by %g%s\n", at, b.len, ldf(s + 0x170), ldf(s + 0x174), ldf(s + 0x178), sl.mine ? ", without the focus" : "");
        sl_middle(b.knob, &x, &y);
        st16(s + 0x1b0, 0);
        st32(s + 0xd4, 0);
        sl.state = SL_TAKEN;
    } else if (sl.state == SL_TAKEN || sl.state == SL_GOES) {
        if (mm_held[0] && mm_px != 1 << 30) { sl.x = mm_px / 16.0f; sl.y = mm_py / 16.0f; }   /* (past the window's edge: where it was last) */
        float to = sl_step(s, sl_along(&b, sl.x, sl.y) - sl.off, b.len);
        sl_middle(b.bar, &x, &y);
        if (b.up) y += to - b.len / 2; else x += to - b.len / 2;
        sl.state = mm_held[0] ? SL_GOES : SL_LEFT;
    } else {   /* (no pointer any more: the game lets go of the knob by itself) */
        sl_orig(c);
        if (sl.mine && ld8(s + 0x16)) {
            Cpu was = *c;
            c->sp = (c->sp - 0x100) & ~15ull;
            c->x[0] = s; c->x[1] = 0;
            rt_call(c, 0x7103788710ull);
            *c = was;
        }
        sl.s = 0;
        return;
    }
    stf(s + 0x1a0, x);
    stf(s + 0x1a4, y);
    st8(s + 0xd0, 1);
    sl_orig(c);
    if (!ld8(s + 0x1b1)) {
        static int said;
        if (said++ < 3) fprintf(stderr, "[mouse] a slider's knob could not be taken hold of (at %.0f %.0f)\n", x, y);
        sl.s = 0;
    }
}
/* ---- the stage editor's cursor (2026-12-25) ----
 * With a controller the editor has an arrow of its own (its update main+0x1eb6e70), and everything in it - the tools, their lists,
 * drawing, dragging - is asked where that arrow is and whether A is held; the touch screen's finger is handed on in the same
 * words. So the mouse has the arrow: it stands where the pointer is, and the left button is A.
 * C = [x0+0x80]: +0x134 it is up, +0x18 what moves it, M; +0x90 where it is held, +0xc0 for how many frames, +0xa0 where it came
 * down, +0xf0/+0x100 come down now, +0x110/+0x120 let go now, +0xd0/+0xe0 a short press (all from the picture's top left).
 * M: +0x60 where it stands (from the middle, y up), +0x70 where it is going (M's own update, main+0x3786140, takes it there by
 * three tenths of the way each logic frame: left at the middle, it took the arrow off a mouse at rest, and the next press was
 * somewhere else, 2026-12-25), +0x90 to +0x9c how far it may go (960 and 540), +0x38 its pane.
 * On a wider picture its groups of buttons are out at the edges (host.c edit_pane_side): the arrow may go there, and they are put
 * there for the editor's own test too (ed_update). Beside them, out there, the stage is asked at the 16:9 picture's edge, as far
 * as the arrow goes on the console: what is begun on the stage stays on it. */
float edit_side_shift(void);   /* (host.c) */
int edit_pane_side(const char *name);
static struct {
    volatile u64 at, pane;       /* (the arrow was up; its pane) */
    u64 m;                       /* (M, and what was last left in it) */
    float x, y, mx, my, lim;     /* (where the arrow stands; lim: how far it may go) */
    volatile int down, wait;     /* (1 pressed, not yet seen by the game; 2 held; 3 let go, not yet seen) */
    volatile int mouse, px, py;  /* (the mouse had it last, there) */
    int press;                   /* (the button has just come down: the arrow to the pointer first, whatever moved it) */
    int stage, out;              /* (what is held was begun on the stage; the groups are put out) */
} ed;
static void ed_put(u64 m, float x, float y) { stf(m + 0x60, x); stf(m + 0x64, y); stf(m + 0x70, x); stf(m + 0x74, y); }
static int ed_live(void) { return ed.at && rt_now_ns() - ed.at < 100000000ull; }
int edit_mouse_live(void) { return on() && ed_live(); }   /* (gpu_window.c: Windows' own pointer is not shown over it) */
int edit_groups_out(void) { return ed.out; }
static float ed_clamp(float v, float by) { return clampf(v, -by, by); }
int edit_cursor_place(u64 pane, float *x, float *y) {   /* (at every picture: the pointer's place now, not the last logic frame's) */
    if (!ed.mouse || pane != ed.pane || !ed_live() || ed.down == 1 || ed.down == 3 || mm_px == 1 << 30) return 0;
    *x = ed_clamp(mm_px / 16.0f, ed.lim); *y = ed_clamp(mm_py / 16.0f, 540);
    return 1;
}
static int ed_on(u64 p, float x, float y, int depth, int *left) {   /* (a part of p there) */
    float cx, cy;
    if (!(ld8(p + 0x58) & 1) || --*left < 0) return 0;
    if (ldf(p + 0x50) > 45 && over(p, x, y, &cx, &cy)) return 1;
    if (depth < 3)
        for (u64 node = ld64(p + 0x28); node != p + 0x20 && guest(node) && *left > 0; node = ld64(node + 8))
            if (ed_on(node - 8, x, y, depth + 1, left)) return 1;
    return 0;
}
static int ed_group(u64 root, float x, float y) {   /* (one of the groups at the picture's edges there) */
    int guard = 48;
    for (u64 node = ld64(root + 0x28); node != root + 0x20 && guest(node) && guard-- > 0; node = ld64(node + 8)) {
        char nm[25];
        /* (so many panes looked at in EACH group: 400 for all of them ran out in the 411 before the side bar's, whose
         * buttons took no click, 2026-12-25) */
        int left = 400;
        name_of(node - 8, nm);
        if (edit_pane_side(nm) && ed_on(node - 8, x, y, 0, &left)) return 1;
    }
    return 0;
}
static void ed_cursor(Cpu *c) {
    u64 k = c->x[0], m, pane;
    if (!guest(k) || !guest(k = ld64(k + 0x80)) || !guest(m = ld64(k + 0x18)) || !guest(pane = ld64(m + 0x38))) { ed.at = 0; ed_cursor_orig(c); return; }
    if (!ld8(k + 0x134)) {   /* (put away: a window over it, the stage played or tried) */
        if (ed.m == m) { stf(m + 0x90, -960); stf(m + 0x94, 960); }
        ed.at = 0; ed.m = 0; ed.down = 0;
        ed_cursor_orig(c);
        return;
    }
    u64 now = rt_now_ns();
    float x = ldf(m + 0x60), y = ldf(m + 0x64);
    if (ed.m != m || x != ed.mx || y != ed.my) { ed.x = x; ed.y = y; ed.mouse = 0; }   /* (new, or put elsewhere by the game: drawn there) */
    if (ed.m != m) { ed.down = 0; ed.mouse = 0; ed.stage = 1; ed.px = mm_px; ed.py = mm_py; }
    if (!on()) { ed.m = 0; ed.at = 0; ed_cursor_orig(c); return; }
    ed.m = m;
    ed.pane = pane;
    ed.lim = 960 + edit_side_shift();
    stf(m + 0x90, -ed.lim); stf(m + 0x94, ed.lim);
    if (mm_px != 1 << 30 && (ed.press || (ed.down != 1 && ed.down != 3)) && (ed.press || mm_px != ed.px || mm_py != ed.py || ed.down == 2)) {
        ed.px = mm_px; ed.py = mm_py;
        ed.x = ed_clamp(mm_px / 16.0f, ed.lim); ed.y = ed_clamp(mm_py / 16.0f, 540);
        ed.mouse = 1;
    }
    ed.press = 0;
    ed_put(m, ed.x, ed.y);
    ed.at = now;
    ed_cursor_orig(c);
    if (ldf(m + 0x60) != ed.x || ldf(m + 0x64) != ed.y) { ed.x = ldf(m + 0x60); ed.y = ldf(m + 0x64); ed.mouse = 0; }   /* (the stick has moved it) */
    stf(pane + 0x30, ed.x); stf(pane + 0x34, ed.y);
    st8(pane + 0x58, ld8(pane + 0x58) | 0x10);
    int came = ld8(k + 0x100), held = came || (i32)ld32(k + 0xc0) > 0, went = ld8(k + 0x120);
    if (came || (!held && !went)) ed.stage = fabsf(ed.x) <= 960 || !ed_group(root_of(pane), ed.x, ed.y);
    ed.mx = ed.stage ? ed_clamp(ed.x, 960) : ed.x;
    ed.my = ed.y;
    ed_put(m, ed.mx, ed.my);
    if (ed.stage && ed.mx != ed.x) {
        static const u16 at[4] = {0x90, 0xd0, 0xf0, 0x110};
        int is[4] = {(i32)ld32(k + 0xc0) > 0, ld8(k + 0xe0), came, went};
        for (int i = 0; i < 4; i++) if (is[i]) stf(k + at[i], clampf(ldf(k + at[i]), 0, 1920));
        if (came) for (int o = 0x50; o <= 0xa0; o += 0x10) stf(k + (u64)o, clampf(ldf(k + (u64)o), 0, 1920));
        if (is[0]) stf(k + 0xb0, ldf(k + 0x90) - ldf(k + 0x50));
    }
    if (ed.down == 1) { if (held) { ed.down = 2; ed.wait = 0; } else if (++ed.wait > 20) ed.down = 0; }
    else if (ed.down == 2) { if (!mm_held[0]) { ed.down = 3; ed.wait = 0; } }
    else if (ed.down == 3 && (!held || ++ed.wait > 20)) ed.down = 0;
}
static void ed_update(Cpu *c) {   /* (the editor's own update: its presses tested, its groups where they are drawn) */
    struct { u64 pane; float was, now; } g[24];
    u64 e = c->x[0], k, m, pane, root = 0;
    int n = 0;
    float by = edit_side_shift();
    editor_at = rt_now_ns();
    if (by > 0 && on() && guest(e) && guest(k = ld64(e + 0x5c8)) && guest(k = ld64(k + 0x80)) && guest(m = ld64(k + 0x18)) && guest(pane = ld64(m + 0x38))) {
        root = root_of(pane);
        int guard = 48;
        for (u64 node = ld64(root + 0x28); node != root + 0x20 && guest(node) && guard-- > 0 && n < 24; node = ld64(node + 8)) {
            char nm[25];
            name_of(node - 8, nm);
            int side = edit_pane_side(nm);
            if (!side) continue;
            g[n].pane = node - 8;
            g[n].was = ldf(node - 8 + 0x30);
            g[n].now = g[n].was + (float)side * by;
            stf(node - 8 + 0x30, g[n].now);
            n++;
        }
        ed.out = n > 0;
    }
    ed_orig(c);
    if (n) {   /* (back, those still there and not put elsewhere by the update itself) */
        int guard = 48;
        for (u64 node = ld64(root + 0x28); node != root + 0x20 && guest(node) && guard-- > 0; node = ld64(node + 8))
            for (int i = 0; i < n; i++) if (g[i].pane == node - 8 && ldf(node - 8 + 0x30) == g[i].now) stf(node - 8 + 0x30, g[i].was);
        ed.out = 0;
    }
}
static volatile int mm_wheel;   /* (notches turned, up the positive) */
void menu_mouse_wheel(int notches) { __atomic_fetch_add(&mm_wheel, notches, __ATOMIC_RELAXED); }

enum { PAD_A = 0, PAD_B = 1, PAD_ZR = 9, PAD_LEFT = 12, PAD_UP = 13, PAD_RIGHT = 14, PAD_DOWN = 15 };   /* (NpadButton) */
/* ---- the main menu's side bar (2026-12-24) ----
 * Its layout (the game's pallet_menu; build/menu_panes.txt): RootPane > anim_R_00 > all_anim > mask > set_parts_00 to _05, its six
 * rows, each with its "hit" and its sel_csr, the blue band, as wide as the bar in the one in focus and of no width in the others.
 * all_anim stands at x 960 while the bar is shut, only its icons to be seen, and slides in as ZR opens it.
 * Shut, a click on what can be seen of it is ZR. Open, it has the pointer to itself: the row under it is given the focus and a
 * click is A there; the menu's tiles behind it are left alone. (2026-12-25: open, it took no notice of the pointer in the
 * game, by the way of all the other menus, though its rows are a group as theirs; the wheel, which is the d-pad, moved it. So
 * the rows are read from the layout itself - by where each is laid out, and how far the picture's edge is from the 16:9 one,
 * host.c menu_dock_shift - and where the group's own call has not moved the focus, the d-pad does.) */
#define PAL_ROWS 6
enum { PAL_NONE, PAL_SHUT, PAL_MOVES, PAL_OPEN };
static struct { volatile u64 at, part[PAL_ROWS], group, group_at; volatile int state, row, px, py; } pal;   /* (row: under the pointer when it was at px, py, -1 none) */
static u64 child(u64 p, const char *name) {
    int guard = 64;
    for (u64 node = ld64(p + 0x28); node != p + 0x20 && guest(node) && guard-- > 0; node = ld64(node + 8)) {
        char nm[25];
        name_of(node - 8, nm);
        if (!strcmp(nm, name)) return node - 8;
    }
    return 0;
}
static int pal_up(int state) { return pal.state == state && rt_now_ns() - pal.at < 100000000ull; }
static void pal_look(float x, float y) {   /* (x: 1e9 the pointer is not over the window) */
    u64 now = rt_now_ns(), r = 0, bar = 0, mask = 0;
    int state = PAL_NONE, row = -1;
    if (menu_scene() == SCENE_MAIN)
        for (int k = 0; k < MM_ROOTS && !mask; k++) {
            r = mm_root[k].root;
            if (!r || now - mm_root[k].at > 200000000ull || !guest(r) || !child(r, "hit_area") || !(bar = child(r, "anim_R_00")) || !(bar = child(bar, "all_anim"))) continue;
            mask = child(bar, "mask");
        }
    if (mask && shown(mask)) {
        float shift = menu_dock_shift(), at = ldf(bar + 0x30), left = shift + at + ldf(mask + 0x30), ym = ldf(bar + 0x34) + ldf(mask + 0x34);
        static float was;
        state = at > 950 ? PAL_SHUT : fabsf(at - was) > 0.5f ? PAL_MOVES : PAL_OPEN;
        was = at;
        for (int i = 0; i < PAL_ROWS; i++) {
            char nm[16];
            snprintf(nm, sizeof nm, "set_parts_%02d", i);
            u64 part = child(mask, nm), hit = part ? child(part, "hit") : 0;
            pal.part[i] = part;
            if (hit && x >= left && fabsf(y - (ym + ldf(part + 0x34) + ldf(hit + 0x34))) <= ldf(hit + 0x54) / 2 + 10) row = i;   /* (128 high, 148 from one to the next) */
        }
        if (state == PAL_SHUT) row = x >= left && fabsf(y) <= 540 ? 0 : -1;   /* (all of the strip) */
    }
    pal.px = mm_px; pal.py = mm_py;
    pal.row = row;
    pal.state = state;
    pal.at = now;
}
static int part_is(u64 p, u64 part) { for (int d = 0; guest(p) && d < 5; d++, p = ld64(p + 0x18)) if (p == part) return 1; return 0; }
static u64 group_button(u64 g, int id) {
    int guard = 40;
    for (u64 q = ld64(g + 0x1b8); guest(q) && guard-- > 0; q = ld64(q + (id > (i32)ld32(q + 0x20) ? 8 : 0))) if ((i32)ld32(q + 0x20) == id) return ld64(q + 0x28);
    return 0;
}
/* (a group's update, the bar open) 0: the bar is not open; else this group is seen to here */
static int pal_group(Cpu *c, u64 g) {
    if (!pal_up(PAL_OPEN) && !pal_up(PAL_MOVES)) return 0;
    if (g != pal.group || !pal.group_at) {   /* (its first row's button: number 1, as main+0x32ec140 makes them, 1 to 6) */
        u64 b = group_button(g, 1), l, root;
        if (!guest(b)) return 1;
        root = guest(l = ld64(b + 0x98)) ? ld64(l + 0x18) : 0;
        if (!part_is(ld64(b + 0x68), pal.part[0]) && !part_is(root, pal.part[0])) return 1;   /* (the menu behind it) */
        if (!pal.group_at) fprintf(stderr, "[mouse] the main menu's side bar: its rows found\n");
        pal.group = g;
    }
    pal.group_at = rt_now_ns();
    int id = pal.row + 1;
    if (pal.px != mm_px || pal.py != mm_py) return 1;   /* (moved since: the next look says) */
    if (pal.state != PAL_OPEN || id < 1 || !fx_now() || (i32)ld32(g + 0x250) == id || !ld8(g + 0x16)) return 1;
    Cpu was = *c;
    c->sp = (c->sp - 0x100) & ~15ull;
    c->x[0] = g; c->x[1] = (u32)id; c->x[2] = 0;
    rt_call(c, 0x710376d990ull);
    *c = was;
    st8(g + 0x282, 0);
    st8(g + 0x283, 1);
    return 1;
}
static int pal_focus(void) {   /* (the row in focus, -1 not known) */
    if (rt_now_ns() - pal.group_at < 100000000ull) return (i32)ld32(pal.group + 0x250) - 1;
    float most = 0.5f;
    int at = -1;
    for (int i = 0; i < PAL_ROWS; i++) {
        u64 band = pal.part[i] ? child(pal.part[i], "btn") : 0;
        if (!band || !(band = child(band, "sel_csr"))) continue;
        float w = fabsf(ldf(band + 0x48));
        if (w > most) { most = w; at = i; }
    }
    return at;
}
/* the bar open: the buttons for it */
static u64 pal_decide(int click, int moved) {
    static int to = -1, steps, wait;
    static u64 since, until;   /* (since when that row is wanted; a click: until when) */
    u64 now = rt_now_ns();
    if (click) { until = pal.row >= 0 && pal.state == PAL_OPEN ? now + 1500000000ull : 0; }
    if (pal.row >= 0 && (click || (moved && pal.row != to))) { if (pal.row != to || now - since > 1000000000ull) { since = now; steps = 0; } to = pal.row; }
    int at = pal_focus();
    if (now > until) until = 0;
    fx_want = until;   /* (pal_group: though the pointer stands still) */
    if (pal.state != PAL_OPEN || to < 0 || at < 0) return 0;
    if (at == to) {
        since = 0;
        if (!until) return 0;
        until = fx_want = 0;
        return 1ull << PAD_A;
    }
    if (wait > 0) { wait--; return 0; }
    if (!until && (!since || now - since > 700000000ull)) return 0;   /* (moved on by the d-pad or the wheel since: theirs) */
    if (steps >= 8 || now - since < 60000000ull) return 0;            /* (the group's own call first; then the d-pad, a press at a time) */
    steps++;
    wait = 5;
    return 1ull << (to < at ? PAD_UP : PAD_DOWN);
}
static MM_NOINLINE u64 mm_decide(void) {
    static u64 hover_key, looked;                /* the button under the pointer (its pane, or a tile) */
    static Found hf;
    static struct { u64 key; Found f; int tries, still, wait, other, frame; float lx, ly; } go;   /* the click under way */
    static int phase, a_left, b_left, zr_left, wheel_phase;
    u64 b = 0, now = rt_now_ns();
    if (mm_n < 0 || !menu_mouse_wants()) { go.key = 0; hover_key = 0; mm_over = 0; mm_click[0] = mm_click[1] = 0; mm_wheel = 0; a_left = b_left = 0; return 0; }
    static u64 press;   /* (a click on a button the pointer lights: A once it is in focus) */
    if (bar.list && bar.wheel) {   /* (the wheel has a scroll bar: until the list stands; a click meanwhile waits for that, one on the bar takes it) */
        u64 l;
        if (now - bar.since > 500000000ull) bar.list = 0;
        else {
            __atomic_fetch_add(&bar.turn, __atomic_exchange_n(&mm_wheel, 0, __ATOMIC_ACQ_REL), __ATOMIC_ACQ_REL);
            hover_key = go.key = press = fx_want = 0;
            a_left = 0;
            if (mm_click[0] && mm_px != 1 << 30 && bar_on(mm_px / 16.0f, mm_py / 16.0f, &l)) { mm_click[0] = 0; bar.wheel = 0; bar.let_go = 0; bar.fresh = 1; bar.since = now; bar.list = l; }
            return 0;
        }
    }
    if (bar_held()) {   /* (a scroll bar held: until it is let go, or its menu is gone) */
        if (now - bar.since > 500000000ull) bar.list = 0;
        else { mm_click[0] = 0; mm_wheel = 0; hover_key = go.key = press = fx_want = 0; a_left = 0; mm_over = 1; return 0; }
    }
    if (ed_live()) {   /* (the stage editor: its arrow is where the pointer is, ed_cursor) */
        static int zoom, zoom_way;
        hover_key = go.key = press = fx_want = 0; a_left = 0;
        mm_over = 1;
        if (mm_px == 1 << 30) mm_click[0] = 0;
        if (mm_click[0] && !ed.down) { mm_click[0] = 0; ed.wait = 0; ed.down = 1; ed.press = 1; }
        if (mm_click[1]) { mm_click[1] = 0; b_left = 3; }
        if (b_left > 0 || mm_held[1]) { if (b_left > 0) b_left--; b |= 1ull << PAD_B; }
        if (!zoom && mm_wheel) { zoom_way = mm_wheel > 0; __atomic_fetch_add(&mm_wheel, zoom_way ? -1 : 1, __ATOMIC_RELAXED); zoom = 6; }
        if (zoom > 0 && --zoom) b |= 1ull << (zoom_way ? PAD_UP : PAD_DOWN);   /* (a notch: the d-pad for five frames; up is closer) */
        return ed.down == 1 || ed.down == 2 ? b | 1ull << PAD_A : b;
    }
    if (sl.s) {   /* (a slider, the same) */
        if (now - sl.since > 500000000ull) sl.s = 0;
        else { mm_click[0] = 0; mm_wheel = 0; hover_key = go.key = press = 0; a_left = 0; mm_over = 1; return 0; }
    }
    if (picking() && mm_px != 1 << 30) {   /* (a gear beside a name, or that name's controls) */
        int t = tagc_mouse(mm_px / 16.0f, mm_py / 16.0f, now - mm_moved_at < 120000000ull, mm_click[0], mm_click[1]);
        if (t) { mm_click[0] = mm_click[1] = 0; mm_wheel = 0; press = fx_want = 0; go.key = 0; a_left = b_left = 0; mm_over = t == 2; return 0; }
    }
    pal_look(mm_px != 1 << 30 ? mm_px / 16.0f : 1e9f, mm_py / 16.0f);
    if (mm_px == 1 << 30) pal.row = -1;
    if (zr_left > 0) { zr_left--; return 1ull << PAD_ZR; }
    if (pal.state == PAL_SHUT && pal.row >= 0) {
        mm_over = 1;
        hover_key = go.key = press = 0;
        if (mm_click[0]) { mm_click[0] = 0; zr_left = 3; return 1ull << PAD_ZR; }
        if (!mm_click[1] && !mm_held[1] && !b_left && !mm_wheel) return 0;
    }
    if (mm_px != 1 << 30 && pal.state < PAL_MOVES && tagc_player()) {
        u64 l;
        if (mm_wheel && !(picking() && pick_g[0]) && (l = bar_near(mm_px / 16.0f, mm_py / 16.0f))) {
            if (bar.list) return 0;   /* (just let go of: as soon as it stands) */
            bar.turn = __atomic_exchange_n(&mm_wheel, 0, __ATOMIC_ACQ_REL);
            bar.let_go = 0; bar.fresh = 1; bar.wheel = 1; bar.since = now;
            bar.list = l;
            hover_key = go.key = press = fx_want = 0;
            return 0;
        }
        if (bar_on(mm_px / 16.0f, mm_py / 16.0f, &l)) {
            mm_over = 1;
            hover_key = go.key = press = fx_want = 0;
            if (mm_click[0]) { mm_click[0] = 0; bar.wheel = 0; bar.let_go = 0; bar.fresh = 1; bar.since = now; bar.list = l; return 0; }
            if (!mm_click[1] && !mm_held[1] && !b_left && !mm_wheel) return 0;
        } else if (mm_click[0] && sl_on(mm_px / 16.0f, mm_py / 16.0f, &l)) {
            mm_click[0] = 0;
            mm_over = 1;
            hover_key = go.key = press = 0;
            sl.x = mm_px / 16.0f; sl.y = mm_py / 16.0f;
            sl.since = sl.asked = now;
            sl.state = SL_ASKED;
            sl.s = l;
            return 0;
        }
    }
    if (mm_click[1]) { mm_click[1] = 0; go.key = 0; press = 0; b_left = 3; }
    if (b_left > 0 || mm_held[1]) { if (b_left > 0) b_left--; b |= 1ull << PAD_B; }
    if (a_left > 0) { a_left--; return b | 1ull << PAD_A; }
    if (mm_wheel) {   /* (a notch: one press up or down) */
        int up = mm_wheel > 0, row = picking() && pick_g[0];   /* (the colours: a row) */
        if (wheel_phase ^= 1) { __atomic_fetch_add(&mm_wheel, up ? -1 : 1, __ATOMIC_RELAXED); return b | 1ull << (row ? (up ? PAD_LEFT : PAD_RIGHT) : up ? PAD_UP : PAD_DOWN); }
        return b;
    }
    if (pal.state >= PAL_MOVES) {   /* (the side bar open: the pointer is its) */
        int click = mm_click[0];
        mm_click[0] = 0;
        hover_key = go.key = press = fx_want = 0;
        mm_over = pal.row >= 0;
        u64 k = pal_decide(click, now - mm_moved_at < 120000000ull);
        if (k == 1ull << PAD_A) a_left = 2;
        return b | k;
    }
    if (now - fx_over_at < 100000000ull && mm_px != 1 << 30) {
        mm_over = 1;
        hover_key = 0;
        go.key = 0;
        if (mm_click[0]) { mm_click[0] = 0; press = fx_want = now + 500000000ull; fx_there = 0; }   /* (the one under the pointer now: as the menu's next update says) */
        if (press && now > press) press = 0;
        if (press && fx_there) { press = fx_want = 0; a_left = 2; return b | 1ull << PAD_A; }
        return b;
    }
    if (picking()) {   /* (a panel's menu, the pointer beside its buttons: a click takes the one lit, as A) */
        mm_over = 0;
        hover_key = 0;
        go.key = 0;
        if (mm_click[0] || press) { mm_click[0] = 0; press = fx_want = 0; a_left = 2; return b | 1ull << PAD_A; }   /* (or one made as the pointer left them) */
        return b;
    }
    if (now > press) press = 0;
    float x = mm_px / 16.0f, y = mm_py / 16.0f, fx = 0, fy = 0;
    int frame = 0;
    u64 fp = focus_at(&fx, &fy, &frame);
    if (mm_px == 1 << 30) hover_key = 0;
    else if (mm_click[0] || now - looked > 40000000ull) {   /* (what is under it: at a click, and 25 times a second) */
        looked = now;
        hover_key = 0;
        Found f = {0};
        f.d = 1e12f;
        for (int i = 0; i < mm_n; i++) {   /* (the ones that light up themselves) */
            u64 key = mm_btn[i].tile ? mm_tiles[mm_btn[i].tile - 1] : mm_btn[i].key;
            u64 p = mm_btn[i].tile ? key : mm_btn[i].pane;
            float cx, cy;
            char nm[25];
            if (!is_pane(p) || !shown(p)) continue;
            name_of(p, nm);
            if (is_frame(nm) || !over(p, x, y, &cx, &cy)) continue;
            float d = (cx - x) * (cx - x) + (cy - y) * (cy - y);   /* (several: the nearest middle) */
            if (d < f.d) { hover_key = key; f = (Found){p, 0, cx, cy, d, 0}; }
        }
        u64 fr = fp ? root_of(fp) : 0;
        mm_budget = 9000;
        for (int k = 0; k < MM_ROOTS; k++) {
            u64 r = mm_root[k].root;
            if (!r || now - mm_root[k].at > 400000000ull || !guest(r)) continue;
            Found h = {0};
            h.d = hover_key ? f.d - 1 : 1e12f;
            hits_under(r, 0, 0, x, y, &h);
            if (h.part && (h.back || !fr || r == fr)) { f = h; hover_key = h.part; }
        }
        hf = f;
    }
    mm_over = hover_key != 0;
    if (mm_click[0]) {   /* (a click: to that button, then A; on a button back: B) */
        mm_click[0] = 0;
        go.key = 0;
        if (hover_key && !hf.back && now - fx_far_at < 200000000ull) hover_key = 0;   /* (a submenu: what is laid out there is not where it is seen) */
        if (hover_key && hf.back) { b_left = 2; return b | 1ull << PAD_B; }
        if (hover_key) { memset(&go, 0, sizeof go); go.key = hover_key; go.f = hf; go.lx = 1e9f; go.wait = 0; }
    }
    if (!go.key) return b;
    if (!fp) {   /* (the focus not known on this screen: nothing pressed, given up after a second) */
        if (++go.tries > 60) go.key = 0;
        return b;
    }
    float tx = go.f.cx, ty = go.f.cy, cx, cy;
    int there = go.key == mm_focus || go.f.part == fp;
    if (!there && go.f.part && shown(go.f.part)) {
        there = on_hit(go.f.part, go.f.hit, fx, fy, &cx, &cy) && (frame || fabsf(cx - fx) + fabsf(cy - fy) < 4);
        tx = cx; ty = cy;   /* (a list that scrolled: where it is now) */
    }
    if (frame) {   /* (the frame slides to the next button: looked at once it stands) */
        int stands = fabsf(fx - go.lx) < 0.5f && fabsf(fy - go.ly) < 0.5f;
        go.lx = fx; go.ly = fy;
        go.still = stands ? go.still + 1 : 0;
        if (go.wait > 0) go.wait--;
        if (go.still < 3 || go.wait > 0) return b;
    } else if (!(phase ^= 1)) return b;
    if (there) { go.key = 0; a_left = 2; return b | 1ull << PAD_A; }
    if (go.tries++ >= (frame ? 30 : 12)) { go.key = 0; return b; }   /* (a menu that will not get there is left alone) */
    static float from_x, from_y;
    go.other = go.tries > 1 && fabsf(fx - from_x) < 0.5f && fabsf(fy - from_y) < 0.5f ? go.other + 1 : 0;   /* (it did not move: the other way round) */
    from_x = fx; from_y = fy;
    if (go.other > 3) { go.key = 0; return b; }
    float dx = tx - fx, dy = ty - fy;
    int side = fabsf(dx) >= fabsf(dy);
    if (frame && fabsf(dy) > 20) side = 0;   /* (lists: to its row first) */
    if (go.other & 1) side = !side;
    if (side && fabsf(dx) < 2) side = 0;
    if (!side && fabsf(dy) < 2) side = 1;
    go.wait = 4;
    go.still = 0;
    return b | 1ull << (side ? (dx > 0 ? PAD_RIGHT : PAD_LEFT) : (dy > 0 ? PAD_UP : PAD_DOWN));
}
