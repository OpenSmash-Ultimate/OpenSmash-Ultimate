"""The mouse in the game's menus (runtime/hle_cursor_mouse.c, mm_decide): a click goes to the button under the pointer the
way the d-pad does and presses A, in a menu whose buttons light up and in one where a frame slides from one to the next.
The real code, on a menu made in memory that answers the d-pad. Linux: the guest's addresses are mapped at their own."""
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tests'))
from test_select_screens import WINDOWS  # noqa: E402

CLANG = shutil.which('clang')
HOST = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
SIDES = re.search(r'int edit_pane_side\(.*?\n}\n', HOST, re.S).group(0)   # (the stage editor's groups of buttons, by name)
SIM = r'''
#include <stdio.h>
#include <sys/mman.h>
#include "hle_cursor_mouse.c"
static u64 at, now_ = 1000000000ull;
u64 rt_now_ns(void) { return now_; }
int display_mouse_cursor(void) { return 1; }
static int fight_, gear_;
static char scene_[32];
int game_fight_on(void) { return fight_; }
void news_scene_name(char n[32]) { strcpy(n, scene_); }
void tagc_scene(uint64_t s) {}   /* (hle_tag_controls.c: tests/test_tag_controls.py) */
static float shift_;
static int snd_ready, snd_starts, snd_moves;   /* (hle_ui_sound.c: tests/test_ui_sound.py) */
void ui_scroll_ready(void) { snd_ready = 1; }
void ui_scroll_start(void) { snd_starts++; }
void ui_scroll_moves(int down) { snd_moves++; }
float menu_dock_shift(void) { return shift_; }
float edit_side_shift(void) { return shift_; }
@SIDES@
int tagc_player(void) { return gear_ == 2 ? 0 : -1; }
int tagc_mouse(float x, float y, int moved, int click, int back) { if (gear_ == 2) return 1; return gear_ && x > 0 ? 2 : 0; }
void sel_css_update(uint64_t s, int a) {}
void sel_css_look(Cpu *c, uint64_t s) {}
void f_7101a2b570_orig(Cpu *c) {}
u64 rt_hook_function(u64 a, u64 b) { return 0; }
u64 rt_native(GuestFn *f, const char *n) { return 0; }
GuestFn *rt_lookup(u64 a) { return 0; }
static void (*calls)(Cpu *c, u64 fn);
void rt_call(Cpu *c, u64 fn) { if (calls) calls(c, fn); }
static void pf(u64 a, float v) { memcpy((void *)a, &v, 4); }
static u64 pane(u64 parent, const char *name, float x, float y, float w, float h) {   /* (x, y: in the screen) */
    u64 p = at; at += 0x140;
    *(u64 *)p = 0x7104f3f810ull;
    *(u64 *)(p + 0x18) = parent; *(u64 *)(p + 0x20) = *(u64 *)(p + 0x28) = p + 0x20;
    pf(p + 0x50, w); pf(p + 0x54, h); pf(p + 0x70, 1); pf(p + 0x70 + 20, 1); pf(p + 0x70 + 12, x); pf(p + 0x70 + 28, y);
    *(u8 *)(p + 0x58) = 1; *(u8 *)(p + 0x5a) = 255;
    snprintf((char *)p + 0xb0, 25, "%s", name);
    if (parent) { u64 e = parent + 0x20, l = *(u64 *)e, n = p + 8; *(u64 *)n = l; *(u64 *)(n + 8) = e; *(u64 *)(l + 8) = n; *(u64 *)e = n; }
    return p;
}
int main(int argc, char **argv) {
    /* cols x rows of buttons; slide: one frame that takes 6 looks to get to the next button, else each lights itself */
    int cols = atoi(argv[1]), rows = atoi(argv[2]), slide = atoi(argv[3]), from = atoi(argv[4]), to = atoi(argv[5]), popup = atoi(argv[6]);
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080), b[200], under = pane(0, "RootPane", 0, 0, 1920, 1080), cur;
    float bx[200], by[200], cx, cy;
    for (int i = 0; i < cols * rows; i++) {
        char n[24];
        bx[i] = ((float)(i % cols) - (float)(cols - 1) / 2) * 300; by[i] = 300 - (float)(i / cols) * 90;
        snprintf(n, sizeof n, "set_parts_%02d", i);
        b[i] = pane(root, n, bx[i], by[i], 280, 80);
        pane(b[i], "hit", bx[i], by[i], 280, 80);
        if (!slide) { mm_btn[mm_n].key = b[i] + 1; mm_btn[mm_n].pane = b[i]; mm_btn[mm_n].anim = b[i]; mm_n++; }
    }
    u64 back = pane(root, "set_btn_01_back", -900, 500, 100, 60);
    pane(back, "hit", -900, 500, 100, 60);
    pane(pane(under, "set_parts_covered", 700, -400, 100, 60), "hit", 700, -400, 100, 60);
    if (slide) {
        cur = pane(root, "btn_cursor", bx[from], by[from], 280, 80);
        mm_btn[mm_n].key = 5; mm_btn[mm_n].pane = pane(cur, "csr_t", bx[from], by[from] + 40, 280, 4); mm_btn[mm_n].anim = 5; mm_n++;
        mm_focus = 5;
    } else mm_focus = b[from] + 1;
    int f = from, was = 0, pressed = 0, stop = 0, went = 0;
    cx = bx[from]; cy = by[from];
    float px = to >= 0 ? bx[to] : to == -1 ? -900 : 700, py = to >= 0 ? by[to] + 11 : to == -1 ? 500 : -400;
    menu_mouse_root(root); menu_mouse_root(under);
    menu_mouse_at((int)((px + 960)), (int)(540 - py), 1920, 1080);
    menu_mouse_button(0, 1); menu_mouse_button(0, 0);
    for (int t = 0; t < 900 && !stop; t++) {
        now_ += 16666667;
        menu_mouse_root(root); menu_mouse_root(under);
        u64 k = menu_mouse_buttons(), n = k & ~(u64)was;
        was = (int)k;
        if (n & 1) { printf("A on %d after %d presses\n", f, went); stop = 1; }
        if (n & 2) { printf("B\n"); stop = 1; }
        int c = f % cols, r = f / cols;
        if (n >> 12 & 15) went++;
        if (n >> PAD_LEFT & 1 && c > 0) f--;
        if (n >> PAD_RIGHT & 1 && c < cols - 1) f++;
        if (n >> PAD_UP & 1 && r > 0) f -= cols;
        if (n >> PAD_DOWN & 1 && r < rows - 1) f += cols;
        if (slide) {
            cx += (bx[f] - cx) * 0.4f; cy += (by[f] - cy) * 0.4f;
            if (fabsf(cx - bx[f]) + fabsf(cy - by[f]) < 1) { cx = bx[f]; cy = by[f]; }
            pf(cur + 0x7c, cx); pf(cur + 0x8c, cy);
        } else mm_focus = b[f] + 1;
    }
    if (!stop) printf("nothing, at %d after %d presses\n", f, went);
    return 0;
}
'''
SIM = SIM.replace('@SIDES@', SIDES)

# the character select's hand: lines "at x y" (the pointer there), "away n" (n updates, the pointer unseen), "stick x y" (the game puts it there)
HAND = SIM[:SIM.index('int main(')] + r'''
int main(void) {
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    u64 s = ALIAS_BASE + 0x1000, v = s + 0x2000, o = v + 0x100, q = o + 0x100, h = q + 0x200, d = h + 0x200;
    at = d + 0x200;
    *(u64 *)(s + 0x238) = v; *(u64 *)(s + 0x240) = v + 16; *(u64 *)(v + 8) = o; *(u64 *)(o + 0x20) = q; *(u64 *)(q + 0x100) = h;
    *(u64 *)(h + 0x38) = pane(0, "hand", 100, 50, 200, 200);
    u64 gr = s + 0x4000, ic = gr + 0x20;   /* (two icons: 200..300 x 0..100, 900..1000 x 400..500) */
    *(u64 *)(s + 0xdd0) = gr; *(u64 *)gr = ic; *(u64 *)(gr + 8) = ic + 2 * 0xb0;
    pf(ic + 0x48, 200); pf(ic + 0x4c, 300); pf(ic + 0x50, 0); pf(ic + 0x54, 100);
    pf(ic + 0xf8, 900); pf(ic + 0xfc, 1000); pf(ic + 0x100, 400); pf(ic + 0x104, 500);
    pf(h + 0x60, 100); pf(h + 0x64, 50); pf(h + 0x90, -935); pf(h + 0x94, 929); pf(h + 0x98, -490); pf(h + 0x9c, 520);
    Cpu c = {0};
    char line[80];
    float x, y;
    int n;
    #define UPDATE() (now_ += 16666667, c.x[0] = s, hle_wrap_7101a2b570(&c))
    UPDATE(); UPDATE();
    while (fgets(line, sizeof line, stdin)) {
        if (sscanf(line, "at %f %f", &x, &y) == 2) { cursor_mouse_at(x, y); UPDATE(); }
        else if (sscanf(line, "away %d", &n) == 1) while (n--) UPDATE();
        else if (sscanf(line, "wheel %d", &n) == 1) {   /* (what is pressed, look by look) */
            cursor_mouse_wheel(n);
            for (int i = 0; i < 8; i++) { UPDATE(); u64 k = cursor_mouse_buttons(); putchar(k & 4 ? 'X' : k & 8 ? 'Y' : k ? '?' : '.'); }
            putchar('\n');
            continue;
        }
        else if (sscanf(line, "stick %f %f", &x, &y) == 2) { pf(h + 0x60, x); pf(h + 0x64, y); UPDATE(); }
        printf("%.0f %.0f %.0f\n", ldf(h + 0x60), ldf(h + 0x64), ldf(ld64(h + 0x38) + 0x30));
    }
    return 0;
}
'''

# a group of buttons and a list, as the game's menu library has them (fx_group, fx_list): lines "at x y", "press" (a click),
# "still" (a second), "pad n" (the d-pad put the focus on n), "hold 0/1" (another group has the player); each says the focus, the buttons
NATIVE = SIM[:SIM.index('int main(')] + r'''
enum { N = 24 };
static u64 g, l, st;
static int focus_calls, shown_rows = 6, top;
static u64 btns[N], rows_[8];
static void game(Cpu *c, u64 fn) {
    if (fn != 0x710376d990ull || c->x[0] != g || c->x[2]) { printf("called %llx\n", (unsigned long long)fn); exit(3); }
    *(u32 *)(g + 0x250) = *(u32 *)(g + 0x254) = (u32)c->x[1];
    focus_calls++;
}
static void group_update(Cpu *c) { *(u16 *)(g + 0x282) = 0; }
static void list_update(Cpu *c) { int t = *(int *)(l + 0x2a8); if (t >= 0) { *(int *)(l + 0x2a0) = t; *(int *)(l + 0x2a8) = -1; focus_calls++; } }
static u64 button(u64 root, const char *n, float x, float y, float w, float h, int points) {
    u64 b = at; at += 0x400;
    u64 part = pane(root, n, x, y, w, h), r = pane(part, "RootPane", x, y, 1920, 1080), lay = at; at += 0x40;
    *(u64 *)(lay + 0x18) = r; *(u64 *)(b + 0x98) = lay;
    if (points) {   /* (slanted: 60 further right at the top) */
        float px[4] = {-w / 2 + 60, w / 2 + 60, w / 2, -w / 2}, py[4] = {h / 2, h / 2, -h / 2, -h / 2};
        for (int i = 0; i < 4; i++) { char m[8]; snprintf(m, 8, "hit_%02d", i); pane(r, m, x + px[i], y + py[i], 1, 1); }
    } else *(u64 *)(b + 0x68) = pane(r, "hit", x, y, w, h);
    *(u8 *)(b + 0x1c2) = 1;
    if (points == 2) {   /* (a submenu's: the panes stand elsewhere, turned a quarter and 1200 further off; the button's camera brings them here) */
        float D = 2000, s = (D + 1200) / D;   /* (seen from 2000 before the screen) */
        int i = 0;
        for (u64 e = *(u64 *)(r + 0x28); e != r + 0x20; e = *(u64 *)(e + 8), i++) {
            u64 k = e - 8;
            float X = *(float *)(k + 0x7c), Y = *(float *)(k + 0x8c);
            pf(k + 0x7c, -Y * s + 5000); pf(k + 0x8c, X * s - 3000); pf(k + 0x9c, -1200);
            *(u64 *)(b + 0x1d0 + 0x30 * (u64)i + 0x20) = k;
        }
        *(u64 *)b = 0x7105240840ull; *(u8 *)(b + 0x1be) = 1; *(int *)(b + 0x350) = i;
        /* x' = (Y + 3000) D / 960, y' = -(X - 5000) D / 540, w' = D - Z */
        float m[16] = {0, -D / 540, 0, 0, D / 960, 0, 0, 0, 0, 0, 0, -1, 3000 * D / 960, 5000 * D / 540, 0, D};
        memcpy((void *)(b + 0x370), m, 64);
    }
    return b;
}
static u64 tree(int lo, int hi) {   /* (the map: numbers 10, 11, ..) */
    if (lo > hi) return 0;
    int m = (lo + hi) / 2;
    u64 n = at; at += 0x40;
    *(u64 *)n = tree(lo, m - 1); *(u64 *)(n + 8) = tree(m + 1, hi);
    *(int *)(n + 0x20) = 10 + m; *(u64 *)(n + 0x28) = btns[m];
    return n;
}
int main(int argc, char **argv) {
    int slanted = atoi(argv[1]);
    mmap((void *)ALIAS_BASE, 1 << 23, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080);
    for (int i = 0; i < N; i++) btns[i] = button(root, "set_parts", ((float)(i % 6) - 2.5f) * 250 - 200, 300 - (float)(i / 6) * 90, 230, 80, slanted);
    *(u8 *)(btns[7] + 0x1c2) = 0;
    g = at; at += 0x400;
    *(u64 *)(g + 0x1b8) = tree(0, N - 1);
    *(int *)(g + 0x250) = 10; *(int *)(g + 0x258) = *(int *)(g + 0x25c) = -1; *(u8 *)(g + 0x16) = 1;
    l = at; at += 0x400;
    u64 v = at; at += 0x80;
    for (int i = 0; i < 8; i++) {   /* (rows 3.. of a list of 40; the last two under the list's end) */
        u64 it = at; at += 0x40;
        *(u64 *)(v + 8 * (u64)i) = it; *(u64 *)(it + 0x28) = button(root, "row", 800, -150 - (float)i * 50, 300, 48, 0); *(int *)(it + 0x30) = 3 + i;
    }
    *(u64 *)(l + 0x168) = v; *(u64 *)(l + 0x170) = v + 64;
    pf(l + 0x210, 540 + 125); pf(l + 0x214, 540 + 430);
    *(int *)(l + 0x288) = 40; *(int *)(l + 0x2a0) = 3; *(int *)(l + 0x2a8) = *(int *)(l + 0x2b0) = -1; *(u8 *)(l + 0x16) = 1;
    calls = game; fx_group_orig = group_update; fx_list_orig = list_update;
    static Cpu c;
    c.sp = ALIAS_BASE + (1 << 23) - 64;
    menu_mouse_buttons();
    char line[80];
    u64 in = 0;
    while (fgets(line, 80, stdin)) {
        int x, y, n = 1;
        u64 k = 0;
        if (sscanf(line, "at %d %d", &x, &y) == 2) menu_mouse_at(x + 960, 540 - y, 1920, 1080);
        else if (!strncmp(line, "press", 5)) { menu_mouse_button(0, 1); menu_mouse_button(0, 0); n = 8; }
        else if (!strncmp(line, "still", 5)) n = 60;
        else if (sscanf(line, "pad %d", &x) == 1) { *(int *)(g + 0x250) = x; }
        else if (sscanf(line, "hold %d", &x) == 1) { *(u8 *)(g + 0x16) = !x; *(u8 *)(l + 0x16) = !x; }
        else if (sscanf(line, "input %d", &x) == 1) { in = at; at += 0x20; *(u64 *)(in + 8) = at; *(u8 *)(at + 0x4aa) = (u8)x; at += 0x800; }
        else if (sscanf(line, "fight %d %31s", &x, scene_) >= 1) fight_ = x;
        focus_calls = 0;
        while (n--) {
            now_ += 16666667;
            menu_mouse_root(root);
            c.x[0] = g; c.x[1] = in; fx_group(&c);
            c.x[0] = l; fx_list(&c);
            k |= menu_mouse_buttons();
        }
        printf("%d %d %d %llx %d\n", *(int *)(g + 0x250), *(int *)(l + 0x2a0), focus_calls, (unsigned long long)k, menu_mouse_over());
        if (*(int *)(g + 0x258) != -1 || c.sp != ALIAS_BASE + (1 << 23) - 64) return 4;
    }
    return 0;
}
'''

# a list with its scroll bar, its update as the game's (main+0x377d840: the way to where it goes, the knob, a row gone to): lines "at x y",
# "down", "up", "away", "still"; each says the scroll, the knob's place, the focus, what was pressed, the pointing hand, the sound's starts, whether it moved
BAR = SIM[:SIM.index('int main(')] + r'''
static u64 l, knob;
static int rows = 40, side = 1, plain;
static void see(int i) {   /* (a row gone to: brought in sight) */
    float y = (float)(i / side) * 50, s = ldf(l + 0x260);
    float t = y < s ? y : y + 50 > s + 400 ? y - 350 : s;
    pf(l + 0x264, t); if (fabsf(t - s) > 0.01f) pf(l + 0x248, 0.5f);
}
static void list_update(Cpu *c) {
    int t = *(int *)(l + 0x2a8);
    if (t >= 0) { *(int *)(l + 0x2a8) = -1; pf(l + 0x248, 0); pf(l + 0x264, ldf(l + 0x260)); if (t != *(int *)(l + 0x2a0)) { *(int *)(l + 0x2a0) = t; see(t); } }
    float r = ldf(l + 0x248), s = ldf(l + 0x260), to = ldf(l + 0x264);
    if (r != 0) {
        float d = r * (to - s);
        if (fabsf(d) < 2) { s = to; pf(l + 0x248, 0); } else s += d;
        pf(l + 0x260, s);
        if (ld8(l + 0x338)) exit(5);   /* (its own ticks) */
        float ky = ldf(l + 0x300) - ldf(l + 0x304) * (s - ldf(l + 0x268)) / (ldf(l + 0x26c) - ldf(l + 0x268));
        pf(knob + 0x34, ky); pf(knob + 0x8c, 20 + 0.5f * ky);   /* (its parent at y 20, half as large) */
    }
}
int main(int argc, char **argv) {
    side = atoi(argv[1]); plain = atoi(argv[2]);
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080), p = pane(root, "body", 0, 20, 100, 100), len, in, st;
    pf(p + 0x70, 0.5f); pf(p + 0x70 + 20, 0.5f);
    knob = pane(p, "scr_knob", 1500, 20 + 0.5f * 300, 70, 148);
    pf(knob + 0x34, 300);
    len = pane(knob, "knob", 0, 0, 160, 20); pf(len + 0x48, 1);
    l = at; at += 0x400; in = at; at += 0x20; st = at; at += 0x800;
    *(u64 *)(in + 8) = st; *(u8 *)(st + 0x4aa) = 1;
    int lines = (rows + side - 1) / side;
    *(u8 *)(l + 0x16) = 1; *(u8 *)(l + 0x315) = 1; *(u8 *)(l + 0x49) = (u8)plain; *(u64 *)(l + 0x198) = knob; *(u64 *)(l + 0x1a0) = len;
    pf(l + 0x218, 400); pf(l + 0x21c, 470); pf(l + 0x300, 300); pf(l + 0x304, 600);
    pf(l + 0x26c, (float)lines * 50 - 400); pf(l + 0x270, 400); pf(l + 0x274, 50);
    *(int *)(l + 0x288) = rows; *(int *)(l + 0x28c) = side; *(int *)(l + 0x2a0) = plain ? -1 : side; *(int *)(l + 0x2a8) = *(int *)(l + 0x2b0) = -1;
    fx_list_orig = list_update;
    static Cpu c;
    char line[80];
    while (fgets(line, 80, stdin)) {
        int x, y, n = 1;
        u64 k = 0;
        if (sscanf(line, "at %d %d", &x, &y) == 2) menu_mouse_at(x + 1920, 540 - y, 3840, 1080);
        else if (!strncmp(line, "down", 4)) menu_mouse_button(0, 1);
        else if (!strncmp(line, "up", 2)) { menu_mouse_button(0, 0); n = 40; }
        else if (!strncmp(line, "away", 4)) menu_mouse_away();
        else if (sscanf(line, "input %d", &x) == 1) *(u8 *)(st + 0x4aa) = (u8)x;
        else if (sscanf(line, "wheel %d", &x) == 1) menu_mouse_wheel(x);
        else if (sscanf(line, "for %d", &x) == 1) n = x;
        else if (!strncmp(line, "right", 5)) { menu_mouse_button(1, 1); menu_mouse_button(1, 0); }
        else if (!strncmp(line, "still", 5)) n = 60;
        snd_starts = snd_moves = 0;
        while (n--) {
            now_ += 16666667;
            menu_mouse_root(root);
            k |= menu_mouse_buttons();
            c.x[0] = l; c.x[1] = in; fx_list(&c);
        }
        printf("%.0f %.0f %d %llx %d %d %d\n", ldf(l + 0x260), ldf(knob + 0x8c), *(int *)(l + 0x2a0), (unsigned long long)k, menu_mouse_over(), snd_starts, snd_moves > 0);
    }
    return 0;
}
'''

# a slider as the game's own update (main+0x3786ac0) takes a pointer: down on the knob it is held, and goes with it while there is one
SLIDE = SIM[:SIM.index('int main(')] + r'''
static u64 bar_, knob_;
static float mid(u64 p, float *y) {
    float x = ldf(p + 0x30); *y = ldf(p + 0x34);
    for (u64 q = p; (q = *(u64 *)(q + 0x18)); ) { x += ldf(q + 0x30); *y += ldf(q + 0x34); }
    *y = 540 - *y;
    return x + 960;
}
static void lost(Cpu *c, u64 fn) { if (fn != 0x7103788710ull) exit(6); *(u8 *)(c->x[0] + 0x16) = (u8)c->x[1]; }
static void slider_update(Cpu *c) {
    u64 s = c->x[0];
    int n = *(int *)(s + 0xd4), was = ld8(s + 0x1b1);
    if (ld8(s + 0xd0)) { if (n < 2) n++; } else { n = 0; pf(s + 0x1a0, 0); pf(s + 0x1a4, 0); }
    *(int *)(s + 0xd4) = n; *(u8 *)(s + 0xd0) = 0;
    if (!n) *(u8 *)(s + 0x1b1) = 0;
    float y, x = mid(knob_, &y), px = ldf(s + 0x1a0), py = ldf(s + 0x1a4), len = ldf(s + 0x190);
    if (n == 1 && !was && fabsf(px - x) <= 35 && fabsf(py - y) <= 74) { *(u8 *)(s + 0x1b1) = 1; *(u8 *)(s + 0x16) = 1; pf(s + 0x18c, x - px); }
    float at = ldf(s + 0x17c);
    if (ld8(s + 0x1b1)) { at = px - (mid(bar_, &y) - len / 2) + ldf(s + 0x18c); at = at < 0 ? 0 : at > len ? len : at; }
    pf(s + 0x17c, at); pf(knob_ + 0x30, at - len / 2);
}
int main(int argc, char **argv) {
    float k = (float)atof(argv[1]);   /* (the picture so much wider than it is laid out) */
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080), p = pane(root, "slider_00", 90 * k, 306, 30, 40), s, in, st;
    pf(p + 0x30, 90); pf(p + 0x34, 306);
    bar_ = pane(p, "slider_bar_00", 90 * k, 306, 648, 27); knob_ = pane(p, "slider_btn_00", 0, 306, 70, 148);
    pf(bar_ + 0x70, k); pf(bar_ + 0x48, 1); pf(bar_ + 0x4c, 1); pf(knob_ + 0x48, 1); pf(knob_ + 0x4c, 1);
    s = at; at += 0x200; in = at; at += 0x20; st = at; at += 0x800;
    *(u64 *)(in + 8) = st; *(u8 *)(st + 0x4aa) = 1;
    *(u8 *)(s + 0x15) = *(u8 *)(s + 0x16) = 1; *(u64 *)(s + 0xf8) = bar_; *(u64 *)(s + 0x100) = knob_;
    pf(s + 0x174, 100); pf(s + 0x178, 1); pf(s + 0x190, 648); pf(s + 0x17c, 324); pf(knob_ + 0x30, 0);
    sl_orig = slider_update; calls = lost;
    static Cpu c;
    char line[80];
    while (fgets(line, 80, stdin)) {
        int x, y, n = 3, foc = -1;
        u64 b = 0;
        if (sscanf(line, "at %d %d", &x, &y) == 2) menu_mouse_at(x + 1920, 540 - y, 3840, 1080);
        else if (!strncmp(line, "down", 4)) menu_mouse_button(0, 1);
        else if (!strncmp(line, "up", 2)) menu_mouse_button(0, 0);
        else if (!strncmp(line, "click", 5)) { menu_mouse_button(0, 1); menu_mouse_button(0, 0); n = 6; }
        else if (!strncmp(line, "away", 4)) menu_mouse_away();
        else if (sscanf(line, "input %d", &x) == 1) *(u8 *)(st + 0x4aa) = (u8)x;
        else if (sscanf(line, "focus %d", &x) == 1) *(u8 *)(s + 0x16) = (u8)x;
        else if (!strncmp(line, "still", 5)) n = 30;
        while (n--) {
            now_ += 16666667;
            menu_mouse_root(root);
            b |= menu_mouse_buttons();
            c.x[0] = s; c.x[1] = in; sl_update(&c);
        }
        printf("%d %d %d %llx %d\n", (int)floorf(ldf(s + 0x17c) / 6.48f + 0.0001f), ld8(s + 0x1b1), ld8(s + 0x16), (unsigned long long)b, menu_mouse_over());
    }
    return 0;
}
'''

# the stage editor's arrow as the game's own update (main+0x1eb6e70) has it: the stick moves it, A where it stands is a press; and its update, which
# says where it finds its groups of buttons
EDIT = SIM[:SIM.index('int main(')] + r'''
static u64 K, M, cur, tool, save, undo;
static float stick; static int a_now, a_was, found[3];
static void arrow_update(Cpu *c) {
    if (!ld8(K + 0x134)) return;
    if (stick) { pf(M + 0x60, clampf(ldf(M + 0x60) + stick, ldf(M + 0x90), ldf(M + 0x94))); pf(cur + 0x30, ldf(M + 0x60)); }
    float x = ldf(M + 0x60) + 960, y = 540 - ldf(M + 0x64);
    *(u8 *)(K + 0x100) = a_now && !a_was; *(u8 *)(K + 0x120) = !a_now && a_was;
    if (a_now && !a_was) for (int o = 0x50; o <= 0xa0; o += 0x10) { pf(K + o, x); pf(K + o + 4, y); }
    if (a_now) { pf(K + 0x90, x); pf(K + 0x94, y); ++*(int *)(K + 0xc0); } else *(int *)(K + 0xc0) = 0;
    if (!a_now && a_was) pf(K + 0x110, x);
}
/* (M's own update, main+0x3786140: three tenths of the way to where it is going, or there when close) */
static void glide(void) {
    for (int o = 0; o < 8; o += 4) {
        float p = ldf(M + 0x60 + o), t = ldf(M + 0x70 + o);
        pf(M + 0x60 + o, fabsf(t - p) < 0.1f ? t : p + 0.3f * (t - p));
    }
}
static void editor_update(Cpu *c) { found[0] = (int)ldf(tool + 0x30); found[1] = (int)ldf(save + 0x30); found[2] = (int)ldf(undo + 0x30); }
int main(int argc, char **argv) {
    shift_ = (float)atof(argv[1]); fight_ = 1;   /* (whatever the fight flag says) */
    mmap((void *)ALIAS_BASE, 1 << 22, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080), x, e, h;
    /* (what the game's own layout has shown before the side bar: 411 panes in eight groups, out of the pointer's way) */
    static const struct { const char *n; int kids; } before[] = {{"set_parts_keyhelp_00", 20}, {"pos_help_btn", 7}, {"pos_function", 24}, {"nul_property", 101},
        {"pos_btn_save", 4}, {"pos_submenu_material", 137}, {"pos_submenu_draw", 32}, {"pos_submenu_accesory", 82}};
    for (int i = 0; i < 8; i++) {
        u64 g = pane(root, before[i].n, 0, 3000, 30, 40), sub = 0;
        for (int j = 0; j < before[i].kids; j++) { if (j % 12 == 0) sub = pane(g, "row", 0, 3000, 30, 40); pane(sub, "btn", 0, 3000, 200, 90); }
    }
    tool = pane(root, "pos_btn_maintool", -960 - shift_, 0, 30, 40); pf(tool + 0x30, -960); pane(tool, "set_01_draw", -851 - shift_, 359, 198, 108);
    save = pane(root, "pos_btn_decide", 900 + shift_, -450, 30, 40); pf(save + 0x30, 900);
    undo = pane(root, "pos_undo_redo", -555, 500, 360, 64); pf(undo + 0x30, -555);
    cur = pane(root, "set_pointer_cursor", 0, 0, 165, 199);
    x = at; at += 0x100; K = at; at += 0x140; M = at; at += 0x100; e = at; at += 0xe00; h = at; at += 0x100;
    *(u64 *)(x + 0x80) = *(u64 *)(h + 0x80) = K; *(u64 *)(e + 0x5c8) = h; *(u64 *)(K + 0x18) = M; *(u64 *)(M + 0x38) = cur; *(u8 *)(K + 0x134) = 1;
    pf(M + 0x90, -960); pf(M + 0x94, 960); pf(M + 0x98, -540); pf(M + 0x9c, 540);
    ed_cursor_orig = arrow_update; ed_orig = editor_update;
    static Cpu c;
    char line[80];
    while (fgets(line, 80, stdin)) {
        int px, py, n = 1, came = 0;
        u64 b = 0;
        if (sscanf(line, "at %d %d", &px, &py) == 2) menu_mouse_at(px + 3000, 540 - py, 6000, 1080);
        else if (!strncmp(line, "down", 4)) { menu_mouse_button(0, 1); n = 2; }
        else if (!strncmp(line, "up", 2)) { menu_mouse_button(0, 0); n = 4; }
        else if (!strncmp(line, "click", 5)) { menu_mouse_button(0, 1); menu_mouse_button(0, 0); n = 8; }
        else if (sscanf(line, "rest %d", &px) == 1) n = px;
        else if (!strncmp(line, "right", 5)) { menu_mouse_button(1, 1); menu_mouse_button(1, 0); }
        else if (sscanf(line, "stick %d", &px) == 1) { stick = (float)px; n = 10; }
        else if (sscanf(line, "wheel %d", &px) == 1) { menu_mouse_wheel(px); n = 8; }
        else if (sscanf(line, "shown %d", &px) == 1) *(u8 *)(K + 0x134) = (u8)px;
        float held = 0;
        while (n--) {
            now_ += 16666667;
            menu_mouse_root(root);
            u64 k = menu_mouse_buttons();
            b |= k; a_was = a_now; a_now = k & 1;
            c.x[0] = x; ed_cursor(&c); glide();
            came += ld8(K + 0x100);
            if (*(int *)(K + 0xc0) > 0) held = ldf(K + 0x90) - 960;
            c.x[0] = e; ed_update(&c);
        }
        stick = 0;
        printf("%.0f %.0f %.0f %d %llx %d %d %d %d %d %d\n", ldf(cur + 0x30), ldf(M + 0x60), held, came, (unsigned long long)b, found[0], found[1], found[2], (int)ldf(tool + 0x30), (int)ldf(M + 0x94), edit_mouse_live());
    }
    return 0;
}
'''

# the main menu's six tiles, their points as the game's layout has them, on a wider picture (host.c moves the eShop's whole), and a button of another
# menu whose picture is drawn out to the right: a line "x y" a point; said: the tiles there are at it (9 the button), - none
TILES = SIM[:SIM.index('int main(')] + r'''
static const struct { float x, y; short p[6][2]; } T[6] = {
    {-513, 178, {{-410, 241}, {467, 241}, {467, 90}, {268, -60}, {261, -244}, {-410, -244}}},
    {-562, -265, {{-395, 166}, {323, 166}, {365, 106}, {424, 59}, {424, -165}, {-395, -165}}},
    {311, -274, {{-404, 46}, {-200, 49}, {-63, 160}, {401, 160}, {264, -149}, {-404, -149}}},
    {608, 47, {{-358, 125}, {355, 125}, {355, -127}, {-341, -127}, {-321, -63}, {-333, 70}}},
    {484, 386, {{-494, 151}, {481, 151}, {481, -175}, {-256, -175}, {-358, -99}, {-495, -75}}},
    {779, -363, {{-13, 252}, {190, 252}, {190, 0}, {190, -60}, {0, -60}, {-160, -60}}}};
int main(int argc, char **argv) {
    shift_ = (float)atof(argv[1]);
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080), t[6], b, r, pic;
    for (int i = 0; i < 6; i++) {
        float dx = i == 5 ? shift_ : 0;
        t[i] = pane(root, mm_tile_pane[i], T[i].x + dx, T[i].y, 900, 500);
        for (int k = 0; k < 6; k++) { char m[8]; snprintf(m, 8, "hit_%02d", k); pane(t[i], m, T[i].x + dx + T[i].p[k][0], T[i].y + T[i].p[k][1], 10, 10); }
    }
    b = pane(root, "set_parts_00", 700, 0, 520, 90); r = pane(b, "RootPane", 700, 0, 520, 90);
    pane(r, "hit", 700, 0, 500, 80);
    pic = pane(r, "bg", 700 + shift_ / 2, 0, 520, 90);
    u64 v = at; at += 0x80;
    *(u64 *)(v + 0x20) = 0x710005eb80ull; *(u64 *)pic = v;
    pf(pic + 0x48, 1); pf(pic + 0x70, (520 + shift_) / 520);   /* (as menu_place leaves it: the scale put back, the matrix drawn out) */
    int x, y;
    while (scanf("%d %d", &x, &y) == 2) {
        float cx, cy;
        int n = 0;
        for (int i = 0; i < 6; i++) if (over(t[i], (float)x, (float)y, &cx, &cy)) { putchar('0' + i); n++; }
        if (over_wide(child(r, "hit"), r, (float)x, (float)y, &cx, &cy)) { putchar(cx == 700 ? '9' : '?'); n++; }
        if (!n) putchar('-');
        putchar(' ');
    }
    return 0;
}
'''

# the main menu's side bar (pallet_menu, as build/menu_panes.txt has it) before a group of the menu's own: lines "at x y", "click", "right", "wheel n",
# "still"; each says whether it is open, the row in focus, the menu's own focus, what was pressed (z ZR, a / b with the row), the pointing hand
SIDE = NATIVE[:NATIVE.index('int main(')].replace('if (fn != 0x710376d990ull || c->x[0] != g || c->x[2]) {', 'if (fn != 0x710376d990ull || c->x[2]) {').replace(
    '*(u32 *)(g + 0x250) = *(u32 *)(g + 0x254)', '*(u32 *)(c->x[0] + 0x250) = *(u32 *)(c->x[0] + 0x254)') + r'''
int main(int argc, char **argv) {
    int wide = atoi(argv[1]), dead = atoi(argv[2]);
    mmap((void *)ALIAS_BASE, 1 << 23, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x100;
    shift_ = wide ? 960 : 0;
    strcpy(scene_, "MainMenuScene");
    u64 root = pane(0, "RootPane", 0, 0, 1920, 1080), side = pane(0, "RootPane", 0, 0, 1920, 1080);
    for (int i = 0; i < N; i++) btns[i] = button(root, "set_parts", ((float)(i % 6) - 2.5f) * 620, 300 - (float)(i / 6) * 180, 600, 170, 0);
    g = at; at += 0x400;
    *(u64 *)(g + 0x1b8) = tree(0, N - 1);
    *(int *)(g + 0x250) = 10; *(int *)(g + 0x258) = *(int *)(g + 0x25c) = -1; *(u8 *)(g + 0x16) = 1;
    pane(side, "template", 0, 0, 3940, 2260); pane(side, "hit_area", 857, 0, 206, 1480);
    u64 anim = pane(pane(side, "anim_R_00", 0, 0, 1920, 1080), "all_anim", 960, 0, 205, 1080), mask = pane(anim, "mask", -209, 0, 704, 1080), band[6], bar = at;
    at += 0x400;
    static const float Y[6] = {360, 212, 66, -82, -228, -376};
    for (int i = 0; i < 6; i++) {   /* (local places, as the game keeps them; the matrices of no use: not looked at) */
        char n[16];
        snprintf(n, 16, "set_parts_%02d", i);
        u64 part = pane(mask, n, 127, Y[i], 1154, 143), hit = pane(part, "hit", -64, 0, 641, 128), b = at; at += 0x400;
        pf(part + 0x30, 127); pf(part + 0x34, Y[i]); pf(hit + 0x30, -64); pf(hit + 0x34, 0); pf(part + 0x7c, 9e6f); pf(hit + 0x7c, 9e6f);
        band[i] = pane(pane(part, "btn", 0, 0, 108, 108), "sel_csr", 577, 0, 704, 143);
        u64 lay = at; at += 0x40;
        *(u64 *)(lay + 0x18) = part; *(u64 *)(b + 0x98) = lay; *(u64 *)(b + 0x68) = hit; *(u8 *)(b + 0x1c2) = 1;
        btns[i] = b;
    }
    pf(mask + 0x30, -209); pf(mask + 0x34, 0); pf(anim + 0x34, 0);
    u64 t = tree(0, 5);
    /* (numbered 1 to 6) */
    u64 st[16]; int n_ = 0; st[n_++] = t;
    while (n_) { u64 q = st[--n_]; *(int *)(q + 0x20) -= 9; for (int k = 0; k < 2; k++) if (*(u64 *)(q + 8 * (u64)k)) st[n_++] = *(u64 *)(q + 8 * (u64)k); }
    *(u64 *)(bar + 0x1b8) = t; *(int *)(bar + 0x250) = 5; *(int *)(bar + 0x258) = *(int *)(bar + 0x25c) = -1;
    calls = game; fx_group_orig = group_update;
    static Cpu c;
    c.sp = ALIAS_BASE + (1 << 23) - 64;
    char line[80];
    float x_ = 960;
    int open = 0;
    u64 was = 0;
    while (fgets(line, 80, stdin)) {
        int x, y, n = 40;
        char did[40] = "";
        if (sscanf(line, "at %d %d", &x, &y) == 2) menu_mouse_at(x + 1920, 540 - y, 3840, 1080);
        else if (!strncmp(line, "click", 5)) { menu_mouse_button(0, 1); menu_mouse_button(0, 0); }
        else if (!strncmp(line, "right", 5)) { menu_mouse_button(1, 1); menu_mouse_button(1, 0); }
        else if (sscanf(line, "wheel %d", &x) == 1) menu_mouse_wheel(x);
        else if (!strncmp(line, "still", 5)) n = 90;
        while (n--) {
            now_ += 16666667;
            x_ += ((open ? 461 : 960) - x_) * 0.4f;
            if (fabsf(x_ - (open ? 461 : 960)) < 0.6f) x_ = open ? 461 : 960;
            pf(anim + 0x30, x_);
            int f = *(int *)(bar + 0x250) - 1;
            for (int i = 0; i < 6; i++) pf(band[i] + 0x48, i == f ? 1 : 0);
            *(u8 *)(bar + 0x16) = (u8)open;
            menu_mouse_root(root); menu_mouse_root(side);
            c.x[0] = g; c.x[1] = 0; fx_group(&c);
            if (!dead) { c.x[0] = bar; c.x[1] = 0; fx_group(&c); }
            u64 k = menu_mouse_buttons(), d = k & ~was;
            was = k;
            f = *(int *)(bar + 0x250) - 1;
            char *e = did + strlen(did);
            if (d >> PAD_ZR & 1) { strcpy(e, "z"); open = !open; }
            else if (open && (d & 1)) sprintf(e, "a%d", f);
            else if (open && (d & 2)) { sprintf(e, "b%d", f); open = 0; }
            else if (open && (d >> PAD_UP & 1) && f > 0) *(int *)(bar + 0x250) = f;
            else if (open && (d >> PAD_DOWN & 1) && f < 5) *(int *)(bar + 0x250) = f + 2;
        }
        printf("%d %d %d %s %d\n", open, *(int *)(bar + 0x250) - 1, *(int *)(g + 0x250), *did ? did : "-", menu_mouse_over());
    }
    return 0;
}
'''

# a panel's colours on the character select (pick_look): two players' panels with their colours open or not, a closed list
# over the first's. Lines: "at x y" (the window tells the pointer to whoever wants it), "press"/"right" (a click), "open p" /
# "close p" (panel p's colours; 1: another player's), "pad n", "wheel n"; each says player 1's focus, player 2's, the list's,
# the buttons, whether the pointer is drawn and pointing, the hand's place
PICK = NATIVE[:NATIVE.index('int main(')].replace('c->x[0] != g || c->x[2]', 'c->x[2]').replace('*(u32 *)(g + 0x250) = *(u32 *)(g + 0x254)', '*(u32 *)(c->x[0] + 0x250) = *(u32 *)(c->x[0] + 0x254)') + r'''
static u64 zero(int n) { u64 a = at; at += (u64)n; return a; }
int main(void) {
    mmap((void *)ALIAS_BASE, 1 << 23, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    at = ALIAS_BASE + 0x1000;
    u64 s = zero(0x1000), v = zero(0x100), pv = zero(0x100), root = pane(0, "RootPane", 0, 0, 1920, 1080), hand[2], obj[2], panel[2], grp[2];
    *(u64 *)(s + 0x238) = v; *(u64 *)(s + 0x240) = v + 32; *(u64 *)(s + 0x250) = pv; *(u64 *)(s + 0x258) = pv + 32;
    for (int p = 0; p < 2; p++) {
        obj[p] = zero(0x100); hand[p] = zero(0x200);
        u64 q = zero(0x200), m = zero(0x100), big;
        *(u64 *)(v + 16 * (u64)p + 8) = obj[p]; *(u32 *)(obj[p] + 0x28) = (u32)p; *(u64 *)(obj[p] + 0x20) = q; *(u64 *)(q + 0x100) = hand[p];
        *(u64 *)(hand[p] + 0x38) = pane(0, "hand", 100, 50, 200, 200);
        pf(hand[p] + 0x60, 100); pf(hand[p] + 0x64, 50); pf(hand[p] + 0x90, -935); pf(hand[p] + 0x94, 929); pf(hand[p] + 0x98, -490); pf(hand[p] + 0x9c, 520);
        panel[p] = zero(0x800); *(u64 *)(pv + 16 * (u64)p + 8) = panel[p]; *(u8 *)(panel[p] + 0x6bc) = 1;
        for (int i = 0; i < 8; i++) btns[i] = button(root, "set_rep_face", (p ? 400 : -500) - 189 + 54 * (float)i, -300, 54, 54, 0);
        grp[p] = zero(0x400); *(u64 *)(grp[p] + 0x1b8) = tree(0, 7);
        *(int *)(grp[p] + 0x250) = 10; *(int *)(grp[p] + 0x258) = *(int *)(grp[p] + 0x25c) = -1; *(u8 *)(grp[p] + 0x16) = 1;
        *(u64 *)(panel[p] + 0x5f8) = m; *(u64 *)(m + 0x30) = grp[p];
        big = zero(0x400); *(u64 *)(m + 0x38) = big;   /* (the picture above: a button the game takes no focus on) */
    }
    l = zero(0x400);   /* (the first panel's list, closed: over its colours, "shown", its flags as the game leaves them) */
    { u64 m = zero(0x100), rv = zero(0x80), it = zero(0x40); *(u64 *)(panel[0] + 0x628) = m; *(u64 *)(m + 0x30) = l; *(u64 *)(rv) = it;
      *(u64 *)(it + 0x28) = button(root, "row", -500, -300, 400, 60, 0); *(int *)(it + 0x30) = 5; *(u64 *)(l + 0x168) = rv; *(u64 *)(l + 0x170) = rv + 8;
      pf(l + 0x210, 0); pf(l + 0x214, 1080); *(int *)(l + 0x288) = 40; *(int *)(l + 0x2a0) = 3; *(int *)(l + 0x2a8) = *(int *)(l + 0x2b0) = -1; *(u8 *)(l + 0x16) = 1; }
    /* (the first panel's names: a new one's letters, a group of their own at the menu's +0x80 -> +0xd8) */
    u64 letters = zero(0x400), nm = zero(0x100), pad_ = zero(0x400);
    for (int i = 0; i < 17; i++) btns[i] = button(root, "set_btn_0", -634 + 134 * (float)(i % 3), -200 - 56 * (float)(i / 3), 126, 48, 0);
    *(u64 *)(letters + 0x1b8) = tree(0, 16); *(int *)(letters + 0x250) = 10; *(int *)(letters + 0x258) = *(int *)(letters + 0x25c) = -1; *(u8 *)(letters + 0x16) = 1;
    *(u64 *)(panel[0] + 0x608) = nm; *(u64 *)(nm + 0x80) = pad_; *(u64 *)(pad_ + 0xd8) = letters;
    g = zero(0x400);
    calls = game; fx_group_orig = group_update; fx_list_orig = list_update;
    static Cpu c;
    c.sp = ALIAS_BASE + (1 << 23) - 64;
    char line[80];
    #define UPDATE() (now_ += 16666667, c.x[0] = s, hle_wrap_7101a2b570(&c))
    #define THE_REST() (c.x[1] = 0, c.x[0] = grp[0], fx_group(&c), c.x[0] = grp[1], fx_group(&c), c.x[0] = letters, fx_group(&c), c.x[0] = l, fx_list(&c), k |= cursor_mouse_buttons() | menu_mouse_buttons())
    u64 k = 0;
    UPDATE(); UPDATE(); THE_REST();
    while (fgets(line, 80, stdin)) {
        float x, y;
        int n = 2, i;
        k = 0;
        if (sscanf(line, "at %f %f", &x, &y) == 2) { if (cursor_mouse_wants()) cursor_mouse_at(x, y); else if (cursor_mouse_picking()) menu_mouse_put(x, y); }
        else if (!strncmp(line, "press", 5) || !strncmp(line, "right", 5)) {
            int w = line[0] == 'r'; n = 8;
            if (cursor_mouse_wants()) cursor_mouse_button(w, 1); else menu_mouse_button(w, 1);
            cursor_mouse_button(w, 0); menu_mouse_button(w, 0);
        } else if (sscanf(line, "open %d", &i) == 1) { *(u8 *)(panel[i] + 0x6bc) = 0; u64 h = zero(16); *(u64 *)(h + 8) = obj[i]; *(u64 *)(panel[i] + 0x688) = h; *(u8 *)(grp[i] + 0x15) = 1; }
        else if (sscanf(line, "cpu %d", &i) == 1) { *(u8 *)(panel[1] + 0x6bc) = 0; u64 h = zero(16); *(u64 *)(h + 8) = obj[0]; *(u64 *)(panel[1] + 0x688) = h; *(u8 *)(grp[1] + 0x15) = 1; }
        else if (sscanf(line, "close %d", &i) == 1) { *(u8 *)(panel[i] + 0x6bc) = 1; *(u64 *)(panel[i] + 0x688) = 0; *(u8 *)(grp[i] + 0x15) = 0; }
        else if (sscanf(line, "letters %d", &i) == 1) { *(u8 *)(letters + 0x15) = (u8)i; *(u8 *)(grp[0] + 0x15) = !i; }
        else if (sscanf(line, "gear %d", &i) == 1) gear_ = i;
        else if (!strncmp(line, "which", 5)) { printf("letter %d\n", *(int *)(letters + 0x250)); continue; }
        else if (sscanf(line, "pad %d", &i) == 1) *(int *)(grp[0] + 0x250) = i;
        else if (sscanf(line, "wheel %d", &i) == 1) { menu_mouse_wheel(i); n = 4; }
        else if (!strncmp(line, "still", 5)) n = 60;
        while (n--) { UPDATE(); THE_REST(); }
        printf("%d %d %d %llx %d%d %.0f %.0f\n", *(int *)(grp[0] + 0x250), *(int *)(grp[1] + 0x250), *(int *)(l + 0x2a0), (unsigned long long)k,
               menu_mouse_wants(), menu_mouse_over(), ldf(hand[0] + 0x60), ldf(hand[0] + 0x64));
    }
    return 0;
}
'''


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class MenuMouse(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        d = Path(cls.dir.name)
        (d / 'windows.h').write_text(WINDOWS)
        (d / 'sim.c').write_text(SIM)
        (d / 'native.c').write_text(NATIVE)
        (d / 'pick.c').write_text(PICK)
        (d / 'side.c').write_text(SIDE)
        (d / 'bar.c').write_text(BAR)
        (d / 'tiles.c').write_text(TILES)
        (d / 'slide.c').write_text(SLIDE)
        (d / 'edit.c').write_text(EDIT)
        for f in ('sim', 'native', 'pick', 'side', 'bar', 'tiles', 'slide', 'edit'): cls.build(d, f)

    @classmethod
    def build(cls, d, f):
        r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', str(d), '-I', str(ROOT / 'runtime'), str(d / f'{f}.c'), '-lm', '-o', str(d / f)], capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stderr[-1500:])

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def click(self, cols, rows, slide, start, to):
        r = subprocess.run([str(Path(self.dir.name) / 'sim'), *map(str, (cols, rows, slide, start, to, 0))], capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout.strip()

    def test_to_the_button_and_a(self):
        for slide in (0, 1):
            for cols, rows in ((1, 8), (3, 4), (5, 1), (4, 6)):
                for start, to in ((0, cols * rows - 1), (cols * rows - 1, 0), (0, 0), (1, cols * rows // 2)):
                    steps = abs(start % cols - to % cols) + abs(start // cols - to // cols)
                    with self.subTest(slide=slide, cols=cols, rows=rows, start=start, to=to):
                        self.assertEqual(self.click(cols, rows, slide, start, to), f'A on {to} after {steps} presses')

    def test_back_is_b(self):
        for slide in (0, 1):
            self.assertEqual(self.click(3, 3, slide, 4, -1), 'B')

    def test_what_a_popup_covers_is_not_pressed(self):
        self.assertEqual(self.click(3, 3, 1, 4, -2), 'nothing, at 4 after 0 presses')

    def native(self, *lines, slanted=0):
        r = subprocess.run([str(Path(self.dir.name) / 'native'), str(slanted)], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return [tuple(l.split()) for l in r.stdout.split('\n') if l]

    def side(self, *lines, wide=0, dead=0):
        r = subprocess.run([str(Path(self.dir.name) / 'side'), str(wide), str(dead)], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return [tuple(l.split()) for l in r.stdout.split('\n') if l]

    def test_side_bar(self):
        """The main menu's side bar, 16:9 and 32:9, its rows' group reached by the game's own call and (dead) not at all: shut, a click
        on it opens it (ZR, once, no A); open, the row under the pointer gets the focus and a click is A on it; the menu behind it keeps its own."""
        for wide in (0, 1):
            X = 960 if wide else 0
            for dead in (0, 1):
                with self.subTest(wide=wide, dead=dead):
                    out = self.side(f'at {X + 700} 0', 'click', f'at {X + 850} -300', 'click', 'still', f'at {X + 800} -228', f'at {X + 300} 212', f'at {X + 301} 212',
                                    'click', 'still', f'at {X + 700} -376', 'click', 'wheel 1', 'still', f'at {X - 200} 0', 'click', 'right', 'still', wide=wide, dead=dead)
                    # each line: open, the row in focus, the tiles' focus, what was pressed (z ZR, a A, b B with the row), the pointing hand
                    self.assertEqual(out[1][0], '0')                       # (beside it, shut: the menu's)
                    self.assertNotIn('z', out[1][3])
                    self.assertEqual((out[2][4], out[3][3]), ('1', 'z'))   # (on it: opened, only that)
                    self.assertEqual(out[4][0], '1')
                    tiles = out[4][2]
                    self.assertEqual(out[5][1], '4')                       # (hover: -228 is the fifth)
                    self.assertEqual(out[7][1], '1')
                    self.assertEqual(out[8][3], 'a1')
                    self.assertEqual(out[11][3], 'a5')
                    self.assertEqual((out[12][1], out[13][1]), ('4', '4'))   # (the wheel's step up is kept, the pointer lying on the sixth)
                    self.assertEqual((out[15][3], out[16][3]), ('-', 'b4'))  # (beside it, open: nothing; the right button closes it)
                    self.assertEqual({o[2] for o in out[4:16]}, {tiles})
                    self.assertEqual(out[17][0], '0')

    def test_side_bar_click_at_once(self):
        """A click on a row the pointer has only just come to, or lay on as the bar opened: that row, however far."""
        for dead in (0, 1):
            for row, y in enumerate((360, 212, 66, -82, -228, -376)):
                out = self.side(f'at 850 {y}', 'click', 'still', 'click', 'still', wide=0, dead=dead)
                self.assertEqual(''.join(o[3].replace('-', '') for o in out), f'za{row}', (dead, row))

    def test_the_controls_screen_over_its_fight(self):
        """A fight has no menu mouse; the Controls screen, its fight only behind it, has."""
        out = self.native('fight 1 MeleeScene', 'at 425 30', 'press', 'fight 1 OptionButtonScene', 'still', 'at 430 32', 'press')
        self.assertEqual([o[0] for o in out[:3]] + [out[2][3]], ['10', '10', '10', '0'])
        self.assertEqual((out[5][0], out[6][3]), ('33', '1'))

    def test_the_pointer_lights_a_button_at_once(self):
        """in the frame it gets there, by the game's own call, once; nothing pressed until the click, which is only A"""
        for slanted in (0, 1):
            out = self.native('at -825 210', 'at 425 30', 'at 430 32', 'press', 'still', slanted=slanted)
            self.assertEqual(out, [('16', '3', '1', '0', '1'), ('33', '3', '1', '0', '1'), ('33', '3', '0', '0', '1'), ('33', '3', '0', '1', '1'), ('33', '3', '0', '0', '1')])
        # (a slanted button by its points: at its top its left end is the one beside it's)
        self.assertEqual([self.native('at 325 65', slanted=k)[0][0] for k in (0, 1)], ['33', '32'])

    def test_a_submenu_seen_through_the_camera(self):
        """its buttons are where the camera shows them, not where they are laid out"""
        out = self.native('at -825 210', 'at 425 30', 'press', slanted=2)
        self.assertEqual([o[0] for o in out], ['16', '33', '33'])
        self.assertEqual(out[2][3], '1')
        self.assertEqual(self.native('at 325 65', slanted=2)[0][0], '32')

    def test_a_page_without_input_is_left(self):
        self.assertEqual(self.native('input 0', 'at 425 30')[1][0], '10')
        self.assertEqual(self.native('input 1', 'at 425 30')[1][0], '33')

    def test_the_pad_keeps_the_focus_while_the_pointer_stands(self):
        out = self.native('at 425 30', 'still', 'pad 10', 'still', 'press')
        self.assertEqual([o[0] for o in out], ['33', '33', '10', '10', '33'])
        self.assertEqual(out[4][3], '1')

    def test_a_list(self):
        out = self.native('at 800 -250', 'press', 'at 800 -500')
        self.assertEqual(out[0][1:4], ('5', '1', '0'))
        self.assertEqual(out[1][1:4], ('5', '0', '1'))
        self.assertEqual(out[2][1], '5')   # (under the list's end: not a row of it)

    def bar(self, *lines, side=1, plain=0):
        r = subprocess.run([str(Path(self.dir.name) / 'bar'), str(side), str(plain)], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return [tuple(map(int, l.split()[:3])) + (l.split()[3],) + tuple(map(int, l.split()[4:])) for l in r.stdout.split('\n') if l]

    def test_a_scroll_bar_goes_with_the_pointer(self):
        """40 rows of 50, 8 shown: the bar's knob goes from y 170 down to -130 while the list goes from 0 to 1600"""
        out = self.bar('at 1510 160', 'down', 'at 1500 85', 'at 1300 10', 'still', 'at 1500 -400', 'at 1500 85', 'up', 'still')
        self.assertEqual([o[:3] for o in out], [(0, 170, 1), (0, 170, 1), (400, 95, 1), (800, 20, 1), (800, 20, 1), (1600, -130, 1), (400, 95, 1), (400, 95, 8), (400, 95, 8)])
        self.assertEqual({o[3] for o in out}, {'0'})                         # (nothing is pressed)
        self.assertEqual([o[4] for o in out[1:7]], [1] * 6)                  # (the pointing hand)
        self.assertEqual([o[5] for o in out], [0, 1] + [0] * 7)              # (its sound's start, once)
        self.assertEqual([o[6] for o in out], [0, 0, 1, 1, 0, 1, 1, 0, 0])   # (and what goes on: as it moves)

    def test_a_scroll_bar_pressed_beside_its_knob(self):
        out = self.bar('at 1500 10', 'down', 'at 1500 0', 'up')
        self.assertEqual(out[1][:2], (853, 10))
        self.assertEqual(out[2][:2], (907, 0))
        self.assertEqual(out[3][0], 900)   # (left at a whole row, and the focus in sight)
        self.assertEqual(out[3][2], 18)

    def test_a_scroll_bar_to_the_end_and_past_the_window(self):
        out = self.bar('at 1500 160', 'down', 'at 1500 -300', 'away', 'up')
        self.assertEqual([o[0] for o in out[2:]], [1600] * 3)
        self.assertEqual(out[4][2], 32)

    def test_a_scroll_bar_of_a_list_without_a_focus_and_of_several_beside_each_other(self):
        out = self.bar('at 1500 165', 'down', 'at 1500 90', 'up', plain=1)
        self.assertEqual((out[2][0], out[3][0], out[3][2]), (400, 400, -1))
        out = self.bar('at 1500 165', 'down', 'at 1500 -300', 'up', side=3)   # (14 lines of 3: 300 to go)
        self.assertEqual((out[3][0], out[3][2]), (300, 18))

    def test_a_scroll_bar_of_a_page_without_input_is_left(self):
        out = self.bar('input 0', 'still', 'at 1500 165', 'down', 'at 1500 90')
        self.assertEqual([o[0] for o in out], [0] * 5)
        self.assertEqual(out[4][5], 0)

    def test_the_wheel_scrolls_a_menu_with_a_bar(self):
        """a notch: two of its eight rows, gliding there with the bar's sounds; the focus left in sight, nothing pressed"""
        out = self.bar('at 300 0', 'wheel -1', 'for 4', 'still', 'wheel 1', 'still', 'wheel 5', 'still')
        self.assertEqual((out[3][0], out[5][0], out[7][0]), (100, 0, 0))
        self.assertTrue(0 < out[1][0] < out[2][0] < 100, out)              # (on the way)
        self.assertEqual([o[5] for o in out], [0, 1, 0, 0, 1, 0, 0, 0])   # (its start; at the end already: none)
        self.assertEqual([o[6] for o in out], [0, 1, 1, 1, 1, 1, 0, 0])
        self.assertEqual(out[3][2], 2)
        self.assertEqual({o[3] for o in out}, {'0'})

    def test_the_wheel_turned_on_and_back(self):
        out = self.bar('at 300 0', 'wheel -3', 'for 2', 'wheel -2', 'still', 'wheel -99', 'still', 'wheel -1', 'for 3', 'wheel 1', 'still')
        self.assertEqual((out[4][0], out[6][0], out[10][0]), (500, 1600, 1500))   # (five notches in all; to the end; back)
        self.assertEqual(out[6][2], 32)

    def test_the_wheel_then_a_click_or_the_bar(self):
        out = self.bar('at 300 0', 'wheel -4', 'right', 'still')
        self.assertEqual((out[3][0], out[2][3], out[3][3]), (400, '0', '2'))   # (once it stands: not lost)
        out = self.bar('at 1500 165', 'wheel -4', 'for 2', 'down', 'at 1500 90', 'up')
        self.assertEqual(out[3][5], 1)            # (the bar taken on the way)
        self.assertEqual(out[5][0] % 50, 0)

    def test_the_wheel_without_a_bar_or_a_focus(self):
        out = self.bar('input 0', 'still', 'at 300 0', 'wheel -1', 'still')
        self.assertEqual(out[4][0], 0)
        self.assertEqual(out[3][3], '8000')       # (no bar to turn: down, as before)
        self.assertEqual(self.bar('at 300 0', 'wheel -1', 'still', plain=1)[2][0], 100)
        self.assertEqual(self.bar('at 300 0', 'wheel -1', 'still', side=3)[2][0], 100)

    def slide(self, *lines, wide=1):
        r = subprocess.run([str(Path(self.dir.name) / 'slide'), str(wide)], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        out = [l.split() for l in r.stdout.split('\n') if l]
        self.assertEqual({o[3] for o in out}, {'0'})   # (nothing is pressed)
        return [tuple(int(o[i]) for i in (0, 1, 2)) for o in out]

    def test_a_slider_goes_with_the_pointer(self):
        """0 to 100 along 648, from x -234 to 414, its knob at 50: held where it was taken, a step at a time, to its ends and past them"""
        out = self.slide('at 100 300', 'down', 'at 102 300', 'at 165 300', 'at 165 -100', 'at -900 306', 'at 900 306', 'away', 'at 100 300', 'up', 'at 300 306')
        self.assertEqual([o[0] for o in out], [50, 50, 50, 60, 60, 0, 100, 100, 50, 50, 50])
        self.assertEqual([o[1] for o in out], [0] + [1] * 8 + [0, 0])

    def test_a_slider_pressed_beside_its_knob(self):
        self.assertEqual([o[:2] for o in self.slide('at 252 306', 'down', 'up')], [(50, 0), (75, 1), (75, 0)])
        self.assertEqual(self.slide('at 252 306', 'click')[1], (75, 0, 1))
        self.assertEqual(self.slide('at 252 200', 'down')[1], (50, 0, 1))   # (not on it)

    def test_a_slider_drawn_wider(self):
        self.assertEqual([o[0] for o in self.slide('at 135 306', 'down', 'at 232 306', 'up', wide=1.5)], [50, 50, 60, 60])

    def test_a_slider_waits_for_its_rows_focus(self):
        out = self.slide('focus 0', 'at 252 306', 'down', 'focus 1', 'up')
        self.assertEqual(out[2:], [(50, 0, 0), (75, 1, 1), (75, 0, 1)])
        out = self.slide('focus 0', 'at 252 306', 'down', 'still', 'up')   # (never given: it goes all the same, and has none after)
        self.assertEqual(out[3:], [(75, 1, 1), (75, 0, 0)])

    def test_a_slider_of_a_page_without_input_is_left(self):
        self.assertEqual([o[0] for o in self.slide('input 0', 'still', 'at 252 306', 'down')], [50] * 4)

    def edit(self, *lines, shift=503):
        r = subprocess.run([str(Path(self.dir.name) / 'edit'), str(shift)], input='\n'.join(('still',) + lines) + '\n', capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        # (the arrow stays where the game has it until the mouse moves)
        k = ('arrow', 'asked', 'held', 'came', 'keys', 'tool', 'save', 'undo', 'left', 'limit', 'live')
        return [{n: v if n == 'keys' else int(v) for n, v in zip(k, l.split())} for l in r.stdout.split('\n')[1:] if l]

    def test_the_stage_editors_arrow_draws(self):
        """down where the pointer is, along with it, up; not past what the console's arrow can reach"""
        for shift in (0, 503):
            o = self.edit('at 100 50', 'down', 'at 300 -100', 'at 1200 0', 'up', 'at 0 0', shift=shift)
            self.assertEqual([x['asked'] for x in o], [100, 100, 300, 960, 960, 0])
            self.assertEqual([x['held'] for x in o[1:4]], [100, 300, 960])
            self.assertEqual([x['came'] for x in o], [0, 1, 0, 0, 0, 0])
            self.assertEqual([x['keys'] for x in o], ['0', '1', '1', '1', '1', '0'])   # (A and nothing else)
            self.assertEqual(o[3]['arrow'], 1200 if shift else 960)
            self.assertTrue(all(x['live'] for x in o))

    def test_the_stage_editors_arrow_stays_with_a_mouse_at_rest(self):
        """the game glides its arrow to where it was last sent; a press after a pause begins where the pointer is, and a button
        out at the picture's edge is still under it (a line begun off towards the middle)"""
        o = self.edit('at -400 140', 'rest 30', 'down', 'at -300 100', 'rest 30', 'up', 'rest 30', 'down')
        self.assertEqual([x['asked'] for x in o], [-400, -400, -400, -300, -300, -300, -300, -300])
        self.assertEqual([o[2]['held'], o[3]['held'], o[4]['held'], o[7]['held']], [-400, -300, -300, -300])
        o = self.edit('at -1354 359', 'rest 30', 'down', 'rest 5', 'up')
        self.assertEqual([x['asked'] for x in o], [-1354] * 5)
        self.assertEqual([x['came'] for x in o], [0, 0, 1, 0, 0])

    def test_the_stage_editors_buttons_where_they_are_drawn(self):
        o = self.edit('at -1354 359', 'click', 'at -1354 -400', 'at -900 359', 'click')
        self.assertEqual([(x['arrow'], x['asked'], x['came']) for x in o], [(-1354, -1354, 0), (-1354, -1354, 1), (-1354, -960, 0), (-900, -900, 0), (-900, -900, 1)])
        self.assertEqual({(x['tool'], x['save'], x['undo'], x['left']) for x in o}, {(-1463, 1403, -555, -960)})   # (there for the editor's test only)
        self.assertEqual({(x['tool'], x['save'], x['undo'], x['left']) for x in self.edit('at 0 0', shift=0)}, {(-960, 900, -555, -960)})

    def test_the_stage_editors_stick_right_button_and_wheel(self):
        o = self.edit('at 100 0', 'stick -10', 'still', 'at 100 0', 'at 101 0', 'right', 'wheel 1', 'wheel -1')
        self.assertEqual([x['arrow'] for x in o[:5]], [100, 0, 0, 0, 101])   # (the pointer standing: the stick has it)
        self.assertEqual([x['keys'] for x in o[5:]], ['2', '2002', '8000'])
        o = self.edit('stick 400')[0]
        self.assertEqual((o['arrow'], o['asked']), (1463, 960))   # (a controller gets to the buttons out there too)

    def test_the_stage_editors_arrow_put_away(self):
        o = self.edit('at 100 0', 'shown 0', 'click')
        self.assertEqual([(x['live'], x['limit'], x['came']) for x in o], [(1, 1463, 0), (0, 960, 0), (0, 960, 0)])

    def tiles(self, shift, *points):
        r = subprocess.run([str(Path(self.dir.name) / 'tiles'), str(shift)], input='\n'.join(f'{x} {y}' for x, y in points), capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout.split()

    def test_tiles_drawn_out_to_a_wider_picture(self):
        """the main menu at 32:9: each tile to the picture's edge on its side; 16:9 as it was"""
        out = [(-1918, 200), (-930, 200), (-1900, -300), (1500, 100), (1918, 400), (1000, -200), (1450, -400), (1700, -200), (1890, -400), (-300, 200), (300, -300)]
        self.assertEqual(self.tiles(960, *out), ['0', '0', '1', '3', '4', '2', '2', '5', '5', '0', '2'])
        self.assertEqual(self.tiles(0, *out), ['-', '-', '-', '-', '-', '-', '-', '-', '-', '0', '2'])
        self.assertEqual(self.tiles(320, (-1275, 200), (-1295, 200), (1270, 400)), ['0', '-', '4'])

    def test_a_button_drawn_out_to_a_wider_picture(self):
        self.assertEqual(self.tiles(960, (1700, 0), (1700, 44), (1700, 60)), ['39', '3', '3'])
        self.assertEqual(self.tiles(0, (940, 0), (1000, 0)), ['39', '-'])

    def test_not_what_cannot_be_chosen_nor_a_menu_behind(self):
        self.assertEqual(self.native('at -825 210', 'at -575 210')[1][0], '16')
        self.assertEqual(self.native('hold 1', 'at 425 30')[1][0], '10')


    def pick(self, *lines):
        r = subprocess.run([str(Path(self.dir.name) / 'pick')], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return [l.split() for l in r.stdout.split('\n') if l]

    def test_the_colours_of_a_panel(self):
        """the hand on the select screen, then the pointer once its panel's colours are open: each colour lit under it, the click A,
        and the hand where the pointer is as they close"""
        out = self.pick('at -500 -300', 'press', 'open 0', 'still', 'at -689 -310', 'at -311 -300', 'at -420 -290', 'press', 'close 0', 'at 10 20', 'press')
        self.assertEqual(out[0], ['10', '10', '3', '0', '00', '-500', '-300'])          # (closed: the hand)
        self.assertEqual(out[1][3:5], ['1', '00'])
        self.assertEqual(out[2][:5], ['10', '10', '3', '0', '11'])                      # (open under a pointer standing still: the colour kept)
        self.assertEqual(out[3][:4], ['10', '10', '3', '0'])
        self.assertEqual([o[0] for o in out[4:7]], ['10', '17', '15'])
        self.assertEqual({(o[1], o[2], o[3]) for o in out[4:7]}, {('10', '3', '0')})    # (not another panel's, nor the closed list over it; nothing pressed)
        self.assertEqual((out[7][0], out[7][3]), ('15', '1'))
        self.assertEqual(out[8][3:], ['0', '00', '-420', '-290'])                       # (closed: the hand is at the pointer, nothing left pressed)
        self.assertEqual(out[9][5:], ['10', '20'])
        self.assertEqual(out[10][3], '1')

    def test_the_colours_right_click_wheel_and_beside(self):
        out = self.pick('open 0', 'at -311 -300', 'right', 'at -500 0', 'press', 'wheel 1', 'wheel -1')
        self.assertEqual([o[3] for o in out[1:]], ['0', '2', '0', '1', '1000', '4000'])  # (B; beside them A for the one lit; left, right)
        self.assertEqual({o[0] for o in out[1:]}, {'17'})

    def test_another_players_colours_are_theirs(self):
        out = self.pick('open 1', 'at 211 -300', 'at 400 -300', 'press')
        self.assertEqual([o[:3] for o in out], [['10', '10', '3']] * 4)
        self.assertEqual(out[1][4:], ['00', '211', '-300'])                              # (player 1's hand goes on)
        out = self.pick('open 1', 'open 0', 'at -311 -300', 'at 589 -300')               # (both open)
        self.assertEqual([o[:2] for o in out[2:]], [['17', '10'], ['17', '10']])

    def test_a_new_names_letters(self):
        """The letters of a new name, a group of their own: lit under the pointer, a click types, right click is B; closed, the hand is back."""
        out = self.pick('open 0', 'letters 1', 'at -366 -200', 'which', 'press', 'at -500 -256', 'which', 'press', 'right', 'letters 0', 'at -311 -300', 'which', 'close 0', 'at 10 20')
        self.assertEqual(out[3], ['letter', '12'])
        self.assertEqual(out[4][3], '1')
        self.assertEqual(out[6], ['letter', '14'])
        self.assertEqual((out[7][3], out[8][3]), ('1', '2'))
        self.assertEqual({o[0] for o in out[1:9] if o[0] != 'letter'}, {'10'})           # (never the colours under them)
        self.assertEqual((out[10][0], out[11][1]), ('17', '14'))
        self.assertEqual(out[13][5:], ['10', '20'])

    def test_a_names_gear_and_window(self):
        """On a gear the click is the gear's; with a name's controls open the whole pointer is theirs."""
        out = self.pick('open 0', 'gear 1', 'at 300 0', 'press', 'at -420 -290', 'press', 'gear 2', 'at -311 -300', 'press')
        self.assertEqual((out[3][3], out[5][3], out[5][0]), ('0', '1', '15'))
        self.assertEqual((out[7][0], out[8][3]), ('15', '0'))

    def test_a_cpus_colours_opened_by_player_1(self):
        out = self.pick('cpu 1', 'at 589 -300', 'press')
        self.assertEqual([(o[0], o[1], o[3]) for o in out[1:]], [('10', '17', '0'), ('10', '17', '1')])



@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class SelectHand(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        d = cls.dir.name
        (Path(d) / 'windows.h').write_text(WINDOWS)
        (Path(d) / 'sim.c').write_text(HAND)
        r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', d, '-I', str(ROOT / 'runtime'), str(Path(d) / 'sim.c'), '-lm', '-o', str(Path(d) / 'sim')],
                           capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stderr[-900:])

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def run_(self, *lines):
        return subprocess.run([str(Path(self.dir.name) / 'sim')], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=20).stdout.split('\n')[:-1]

    def test_the_wheel_over_a_fighters_icon(self):
        """a notch up X, one down Y, each let go again; beside the icons nothing"""
        out = self.run_('at 250 50', 'wheel 1', 'wheel -2', 'at 920 450', 'wheel 3', 'at 600 50', 'away 12', 'wheel 2')
        self.assertEqual([o for o in out if ' ' not in o], ['X.......', 'Y.Y.....', 'X.X.X...', '........'])

    def test_always_at_the_pointer(self):
        """The pointer elsewhere for a while, unseen (another window in front): the hand is on it again at once, never beside it."""
        self.assertEqual(self.run_('away 3', 'at -200 300', 'at -190 300', 'away 60', 'at 640 -120', 'at 0 0', 'at 5000 5000', 'at 10 10', 'stick 400 100', 'away 5', 'at 12 10'),
                         ['100 50 0', '-200 300 -200', '-190 300 -190', '-190 300 -190', '640 -120 640', '0 0 0', '929 520 929', '10 10 10', '400 100 10', '400 100 10', '12 10 12'])


if __name__ == '__main__':
    unittest.main()
