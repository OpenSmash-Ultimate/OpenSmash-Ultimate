/* The character select and the stage select as hle_select_screens.c finds them, made in memory without the game: the panes
 * it uses, the grid, the hand, the tokens (tests/test_select_screens.py; tools/dev/menushot.sh with FAKE_CSS=1). */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>
#include <time.h>

#include "host.h"
#include "recomp.h"
#include "select_screens.h"
void sel_css_look(Cpu *c, u64 scene);
void sel_install(void);

#define BASE ALIAS_BASE
static u64 at;
static u64 room(u64 n) { u64 r = at; at += (n + 63) & ~63ull; return r; }
static void pf(u64 a, float v) { memcpy((void *)a, &v, 4); }
static float gf(u64 a) { float v; memcpy(&v, (void *)a, 4); return v; }
static void pq(u64 a, u64 v) { memcpy((void *)a, &v, 8); }
#ifndef MENU_PICTURE
u64 rt_now_ns(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (u64)t.tv_sec * 1000000000ull + (u64)t.tv_nsec; }
#endif

static u64 pane(u64 parent, const char *name, float x, float y, float w, float h) {
    u64 p = room(0x240);
    pq(p + 0x18, parent);
    pq(p + 0x20, p + 0x20);
    pq(p + 0x28, p + 0x20);
    pf(p + 0x30, x); pf(p + 0x34, y); pf(p + 0x48, 1); pf(p + 0x4c, 1); pf(p + 0x50, w); pf(p + 0x54, h);
    *(u8 *)(p + 0x58) = 1; *(u8 *)(p + 0x59) = *(u8 *)(p + 0x5a) = 255;
    snprintf((char *)p + 0xb0, 25, "%s", name);
    if (parent) {   /* (at the end of the parent's list: +0x20 the end's node, its +0 the last, +8 the first) */
        u64 end = parent + 0x20, last = *(u64 *)end, node = p + 8;
        pq(node, last); pq(node + 8, end); pq(last + 8, node); pq(end, node);
    }
    return p;
}
static u64 css, mgr, hand, sss, btns, base_root, stage_root, mats;
static int n_icons;
static u64 find_(u64 p, const char *n) {
    for (u64 q = *(u64 *)(p + 0x28); q != p + 0x20; q = *(u64 *)(q + 8)) {
        if (!strcmp((char *)q - 8 + 0xb0, n)) return q - 8;
        u64 r = find_(q - 8, n);
        if (r) return r;
    }
    return 0;
}
static void streaks_(u64 mask) {
    for (int i = 0; i < 5; i++) {
        char n[16];
        snprintf(n, sizeof n, "color_%02d", i);
        u64 c = pane(pane(mask, "pos", 0, 0, 30, 40), n, 0, 0, 700, 16), m = room(64);
        pq(c + 0xd8, m);
        *(u32 *)(m + 8) = 0xff030201; *(u32 *)(m + 0xc) = 0xffcfa277;
        if (!mats) mats = m;
    }
}
/* the character select's textures: a BNTX file's entry each ("BRTI"), what a material holds of it, by name as its file gives them */
static struct { char name[48]; u64 info, data; u32 size; } texs[64];
static int ntexs;
static u64 texture(const char *name, u32 fmt, int w, int h) {
    int bytes = fmt == 0x1d ? 8 : 16, bw = (w + 3) / 4, bh = (h + 3) / 4;
    u32 size = (u32)((bw * bytes + 63) / 64 * ((bh + 7) / 8) * 512);
    u64 b = room(0xa0), nm = room(64), q = room(8), d = room(size), o = room(0x80), info = o + 0x38;
    *(u32 *)b = 0x49545242; *(u32 *)(b + 0x1c) = fmt << 8 | 1; *(u32 *)(b + 0x24) = (u32)w; *(u32 *)(b + 0x28) = (u32)h; *(u32 *)(b + 0x50) = size;
    *(u16 *)nm = (u16)strlen(name); strcpy((char *)nm + 2, name);
    pq(b + 0x60, nm); pq(b + 0x70, q); pq(q, d); pq(info + 0x10, b);
    *(u32 *)(info + 8) = (u32)w | (u32)h << 16;
    if (ntexs < 64) { snprintf(texs[ntexs].name, 48, "%s", name); texs[ntexs].info = info; texs[ntexs].data = d; texs[ntexs++].size = size; }
    return info;
}
static u64 tex_named(const char *n) { for (int i = 0; i < ntexs; i++) if (!strcmp(texs[i].name, n)) return texs[i].info; return 0; }
static void material(u64 pic, int maps, u64 t0, u64 t1) {   /* (each texture, each one's move and scale, each one's way of being laid) */
    u64 m = room(0x40), v = room(0x100);
    pq(pic + 0xd8, m); pq(m + 0x18, v);
    *(u32 *)(m + 0x10) = (u32)(maps | maps << 2 | maps << 4); *(u32 *)(m + 0x14) = (u32)(maps | maps << 4 | 0x2000);
    pq(v + 8, t0); if (maps > 1) pq(v + 0x18, t1);
    u64 g = v + 0x10 * (u64)maps + 0x14 * (u64)maps;
    for (int i = 0; i < maps; i++) { pf(v + 0x10 * (u64)maps + 0x14 * (u64)i + 0xc, 1); pf(v + 0x10 * (u64)maps + 0x14 * (u64)i + 0x10, 1); *(u8 *)(g + 0x10 * (u64)i + 1) = 4; }
    g += 0x10 * (u64)maps;
    pf(g + 8, 1); pf(g + 0xc, 1); *(u8 *)(g + 0x10) = 4;
}
static u64 file_, look_ref[2], loads;
static int shares;   /* (made and not on a pane yet) */
static GuestFn *asked_;
static void css_textures(void);
static u64 token(int i, float x, float y) {
    u64 t = mgr + (u64)i * 0x130, pic = pane(0, "medal", x, y, 116, 116), a = room(32), b = room(32), c = room(32);
    pq(c, pic); pq(b + 0x18, c); pq(t + 0x28, b); (void)a;
    pf(t + 0xc0, -960); pf(t + 0xc4, 960); pf(t + 0xc8, -120); pf(t + 0xcc, 460);
    pf(t + 0xd0, -932); pf(t + 0xd4, 932); pf(t + 0xd8, -490); pf(t + 0xdc, 520);
    pf(t + 0xe0, x); pf(t + 0xe4, y); pf(t + 0xf0, x); pf(t + 0xf4, y);
    return t;
}
static u64 hand_of_;
static u64 make_hand(float x, float y) {   /* (the object whose +0x100 is the hand) */
    u64 o = room(0x200);
    hand = room(0x200);
    hand_of_ = o;
    pq(o + 0x100, hand);
    pf(o + 0x148, -960); pf(o + 0x14c, 960); pf(o + 0x150, -125); pf(o + 0x154, 485);   /* (where it picks up tokens) */
    pf(hand + 0x60, x); pf(hand + 0x64, y);
    pf(hand + 0x90, -935); pf(hand + 0x94, 929); pf(hand + 0x98, -490); pf(hand + 0x9c, 520);
    pq(hand + 0x38, pane(0, "hand", x, y, 200, 200));
    return o;
}
static u32 crc(const char *s) {
    u32 c = ~0u;
    for (; *s; s++) { c ^= (u8)*s; for (int k = 0; k < 8; k++) c = c >> 1 ^ (0xEDB88320u & (0u - (c & 1))); }
    return ~c;
}
static u64 arena;   /* (where this visit's things are) */
static void map_(void) {
    if (!at) {
        arena = BASE;
        if (mmap((void *)BASE, 64 << 20, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) != (void *)BASE) { perror("mmap"); exit(2); }
        at = BASE + 0x1000;
    }
}
void fake_css(int n) {   /* n fighters, 13 to a row, 138 x 82, as the game has 76 and more of them */
    static const char *const IDS[] = {"mario", "donkey", "link", "samus", "samusd", "yoshi", "kirby", "fox", "pikachu", "luigi", "ness", "captain", "purin", "peach", "daisy", "koopa"};
    map_();
    n_icons = n;
    css = room(0x1200);
    base_root = pane(0, "RootPane", 0, 0, 1920, 1080);
    pane(base_root, "bg_mode_base", 0, 508, 1920, 64);
    pane(base_root, "black_base_com", 0, 180, 1920, 632);
    pane(base_root, "black_base_def", 0, 180, 1920, 632);
    pane(pane(base_root, "black_base_vip", 0, 180, 1920, 632), "black_base_vip_00", 0, 0, 1920, 632);
    streaks_(pane(base_root, "mask", 0, 180, 1920, 632));
    pane(base_root, "bg_mask01", 0, 496, 1920, 80);
    u64 mr = pane(base_root, "mask_root", 0, 177, 1920, 1500), in = pane(mr, "masking", 0, -177, 30, 40), cb = pane(base_root, "chr_s_btn", 0, 0, 30, 40);
    u64 grid = room(0x300), v = room(0xb0 * 128);
    pq(css + 0xdd0, grid); pq(grid, v); pq(grid + 8, v + 0xb0 * (u64)n);
    for (int i = 0; i < 91; i++) {
        char nm[32], id[48];
        int row = i / 13, in_row = n - row * 13 < 13 ? n - row * 13 : 13;
        float x = ((float)(i % 13) - (float)(in_row - 1) / 2) * 144, y = 415 - (float)row * 82;
        snprintf(nm, sizeof nm, "set_parts_chr_bg_s_%02d", i);
        pane(in, nm, x, y, 138, 82);
        snprintf(nm, sizeof nm, "set_parts_chr_s_%02d", i);
        u64 p = pane(cb, nm, x, y, 161.38f, 94), hit = pane(p, "hit", 0, 0, 138, 82), b = pane(p, "btn", 0, 0, 144, 94);
        (void)hit;
        u64 rep, ln;
        if (!i) css_textures();
        pane(b, "set_rep_chara_2", 0, 0, 138, 82); rep = pane(b, "set_rep_chara", 0, 0, 138, 82); ln = pane(b, "line_2", 0, 0, 138, 82);
        material(rep, 1, tex_named("small"), 0); material(ln, 1, tex_named("chara_select_btn0_00_lt_outline_08^s"), 0);
        pane(pane(b, "dash", 0, 0, 30, 40), "dash_pos", 67, 39, 30, 40);
        pane(pane(b, "hd", -51, 16, 20, 10), "set_lct_hd", 0, 0, 64, 96);
        pane(pane(b, "name_onoff", 0, 0, 20, 20), "set_txt_name_s", 0, -44, 234, 90);
        material(pane(pane(b, "select_window", 0, 0, 144, 94), "select_line", 0, 0, 138, 82), 1, tex_named("chara_select_btn0_00_lt_line_08^s"), 0);
        if (i >= n) { *(u8 *)(p + 0x58) = 0; continue; }
        u64 e = v + 0xb0 * (u64)i;
        if (i < 16) snprintf(id, sizeof id, "ui_chara_%s", IDS[i]); else snprintf(id, sizeof id, "ui_chara_x%d", i);
        pq(e, 0xc100000000000000ull | (u64)strlen(id) << 32 | crc(id));
        pf(e + 0x48, x - 69); pf(e + 0x4c, x + 69); pf(e + 0x50, y - 41); pf(e + 0x54, y + 41);
    }
    { u64 hd = pane(mr, "anim_hd", 0, -13, 30, 40), a = tex_named("chara_select_bg_13^u"), z = tex_named("chara_select_bg_14^u");
      material(pane(hd, "chara_bg_hd_00", 0, 0, 1920, 632), 1, a, 0); material(pane(hd, "chara_bg_hd_01", 0, 0, 1920, 632), 1, z, 0); material(pane(hd, "chara_bg_hd_02", 0, 0, 1920, 632), 2, tex_named("small"), a); }
    { u64 h = room(16), l = room(0x80); pq(h, l); pq(css + 0x148, h); pq(css + 0x150, room(0x80)); }
    mgr = room(0x130 * 10 + 0x100);
    pq(css + 0xdf0, mgr);
    *(i32 *)(mgr + 0xbe0) = 2;
    float x0 = gf(v + 0x48) + 69, y0 = gf(v + 0x50) + 41;
    token(0, x0, y0); token(1, 500, -300);
    for (int i = 2; i < 10; i++) token(i, 0, 0);
    u64 hv = room(32), o = room(64);
    pq(o + 0x20, make_hand(100, 200)); *(i32 *)(o + 0x28) = 0;
    pq(hv + 8, o); pq(css + 0x238, hv); pq(css + 0x240, hv + 16);
}
/* a picture's material as main+0x549e0 reads it: one texture, its place worked out from the texture's size */
static u64 tex_of(int w, int h) {   /* (the shared picture: {it, a count}, it +8 -> the texture, +0x38 in that what a material holds) */
    static u64 vt;
    if (!vt) {
        if (mmap((void *)0x7105000000ull, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) != (void *)0x7105000000ull) { perror("mmap"); exit(2); }
        vt = 0x7105000000ull;
        pq(vt + 0x20, 0x7100000020ull);
    }
    u64 ref = room(16), sh = room(16), o = room(16), t = room(0x80);
    pq(ref + 8, sh); pq(sh, o); pq(o + 8, t);
    *(u32 *)t = 0xffffff;
    pq(t + 0x38, vt); *(u32 *)(t + 0x40) = (u32)w | (u32)h << 16;
    return ref;
}
static u64 ref_of(u64 info) {   /* (a fighter's picture as the game shares one: tex_of's shape round a texture made above) */
    u64 ref = room(16), sh = room(16), o = room(16);
    pq(ref + 8, sh); pq(sh, o); pq(o + 8, info - 0x38);
    *(u32 *)(info - 0x38) = 0xffffff;
    return ref;
}
static void css_textures(void) {
    char n[48];
    static const int S[9][2] = {{454, 300}, {368, 242}, {302, 220}, {260, 172}, {208, 136}, {170, 112}, {144, 96}, {144, 82}, {138, 82}};
    if (ntexs) return;
    tex_of(8, 8);   /* (the class' place) */
    if (mmap((void *)0x7105182000ull, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) == (void *)0x7105182000ull) pq(0x7105182f40ull + 0x20, 0x7100000020ull);
    mmap((void *)0x7105332000ull, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);   /* (the loaded files' table) */
    for (int k = 0; k < 9; k++) {
        snprintf(n, sizeof n, "chara_select_btn0_00_lt_color_0%d^s", k); texture(n, 0x1d, S[k][0], S[k][1]);
        snprintf(n, sizeof n, "chara_select_btn0_00_lt_line_0%d^s", k); texture(n, 0x1d, S[k][0], S[k][1]);
        snprintf(n, sizeof n, "chara_select_btn0_00_lt_outline_0%d^s", k); texture(n, 0x1d, S[k][0] / 2, S[k][1] / 2);
    }
    texture("chara_select_bg_13^u", 0x20, 512, 128); texture("chara_select_bg_14^u", 0x20, 512, 128);
    texture("chara_select_bg_23^u", 0x20, 512, 128); texture("chara_select_bg_24^u", 0x20, 512, 128);
    for (int i = 0; i < ntexs; i++) memset((void *)texs[i].data, i + 1, texs[i].size);   /* (each its own bytes) */
    look_ref[0] = ref_of(texture("small", 0x20, 256, 256));
    u64 b = texture("full", 0x20, 512, 1024);   /* (opaque from a quarter to three quarters across, and all but an eighth down) */
    for (int y = 0; y < 256; y++) for (int x = 32; x < 96 && y >= 32; x++) *(u8 *)(texs[ntexs - 1].data + (u64)((y / 8 * 32 + x / 4) * 512 + x * 16 % 64 / 32 * 256 + y % 8 / 2 * 64 + x * 16 % 32 / 16 * 32 + y % 2 * 16)) = 1;
    look_ref[1] = ref_of(b);
    for (int i = 0; i < ntexs; i++) pq(texs[i].info, 0x7105000000ull);
    for (int i = ntexs - 1; i < ntexs; i++) {   /* (a fighter's picture is of another class: its file's entry before it, its size where the others have that) */
        u64 o = texs[i].info;
        pq(o - 8, *(u64 *)(o + 0x10)); pq(o + 0x10, 0x6000000000ull | (*(u32 *)(o + 8) & 0xffff) | (u64)(*(u32 *)(o + 8) >> 16) << 16);
        pq(o, 0x7105182f40ull);
    }
    /* the file: the list of what it has given */
    file_ = room(0x180);
    for (int l = 0; l < 2; l++) { u64 e = file_ + (l ? 0x108 : 0x98); pq(e, e); pq(e + 8, e); }
    u64 e = file_ + 0x98, nd = room(0xa0);
    pq(nd, e); pq(nd + 8, e); pq(e, nd); pq(e + 8, nd);
    strcpy((char *)nd + 0x10, "chara_select_btn0_00_lt_outline_08^s"); pq(nd + 0x90, tex_named((char *)nd + 0x10));
}
u64 rt_hook_function(u64 fn, u64 with) { (void)with; return fn; }
u64 rt_native(GuestFn *fn, const char *name) { (void)name; asked_ = fn; return 1; }
static void file_gives(Cpu *c) { c->x[0] = tex_named((char *)c->x[2]); }
GuestFn *rt_lookup(u64 a) { (void)a; return file_gives; }
static int asked;
static void css_look(Cpu *c) { sel_css_look(c, css); }
static void css_made(Cpu *c) {   /* (the layout made: it asks for its textures by name) */
    if (!asked) {
        if (!asked_) sel_install();
        asked = 1;
        u64 n = room(64);
        strcpy((char *)n, "chara_select_btn0_00_lt_outline_08^s");
        Cpu q = *c;
        q.x[0] = file_; q.x[1] = 7; q.x[2] = n;
        asked_(&q);
    }
}
static u64 smalls[2], bigs[2];
static int absent = -1;
static int slow;            /* (the big pictures read but not made: each is a texture only once it has been asked after, thrice) */
static u64 slow_ref[256];
static int making, making_most;
static u64 room(u64 n);
static u64 slow_big(int i) {
    if (slow_ref[i]) return slow_ref[i];
    u64 r = room(16), q = room(16), t = room(0x100), o = room(0x200), t0 = *(u64 *)*(u64 *)(bigs[0] + 8);
    memcpy((void *)t, (void *)t0, 0x100); memcpy((void *)o, (void *)*(u64 *)(t0 + 8), 0x200);
    pq(r + 8, q); pq(q, t); pq(t + 8, o);
    *(u32 *)o = 77; *(u64 *)(o + 0x18) = 0; *(u32 *)(o + 0x1f0) = 0;
    return slow_ref[i] = r;
}
static void step(u64 o) {
    if (!slow || *(u32 *)o == 0xffffff) return;
    int k = ++*(u32 *)(o + 0x1f0);
    if (k == 1) { *(u64 *)(o + 0x18) = 1; if (++making > making_most) making_most = making; }
    if (k == 3) { *(u64 *)(o + 0x18) = 0; *(u32 *)o = 0xffffff; making--; }
}
static void picture(u64 pic) {
    u64 m = room(0x40), v = room(0x100);
    if (!smalls[0]) { smalls[0] = tex_of(108, 82); bigs[0] = tex_of(512, 288); }
    pq(pic + 0xd8, m); pq(m + 0x18, v);
    *(u32 *)(m + 0x10) = 1 | 1 << 2 | 1 << 4; *(u32 *)(m + 0x14) = 1 | 1 << 4 | 0x2000;   /* (a texture, its scroll, its way of being laid) */
    *(u8 *)(v + 0x10 + 0x14 + 1) = 4;
    u64 b = v + 0x10 + 0x14 + 0x10;   /* (where main+0x37799d0 finds it after those) */
    pf(b + 8, 1); pf(b + 0xc, 1); *(u8 *)(b + 0x10) = 4;
    u64 t = *(u64 *)(*(u64 *)(*(u64 *)(smalls[0] + 8)) + 8);
    pq(v + 8, t + 0x38);
}
static u64 block(u64 pic) { return *(u64 *)(*(u64 *)(pic + 0xd8) + 0x18) + 0x10 + 0x14 + 0x10; }
void rt_call(Cpu *c, u64 fn) {
    u64 a = c->x[0];
    if (fn == 0x7100042610ull) file_gives(c);
    else if (fn == 0x710323f330ull) c->x[0] = c->x[3] == 7 ? look_ref[0] : 0;
    else if (fn == 0x7103238a70ull) c->x[0] = c->x[2] == 5 ? 0x1700000000ull | (u32)c->x[0] : 0;
    else if (fn == 0x710353da30ull) *(u32 *)a = (int)(c->x[1] & 0xffff) == absent ? 0xffffff : 77;
    else if (fn == 0x7103540b10ull) ;
    else if (fn == 0x71037a3510ull) step(a);
    else if (fn == 0x71037852a0ull) { u64 k = room(16); pq(k + 8, 0); pq(a, *(u64 *)*(u64 *)(look_ref[1] + 8)); pq(a + 8, k); shares++; }
    else if (fn == 0x710323c4e0ull) loads++;
    else if (fn == 0x710323f4a0ull) c->x[0] = c->x[2] == 13 ? smalls[0] : (int)(c->x[1] & 0xffff) == absent ? 0 : slow ? slow_big((int)(c->x[1] & 0xff)) : bigs[0];
    else if (fn == 0x7103772ed0ull) ;
    else if (fn == 0x7103778b80ull) {
        u64 pic = *(u64 *)(a + 8), o = *(u64 *)(*(u64 *)(c->x[1] + 8));
        pq(pic + 0x130, o);
        if (look_ref[1] && o == *(u64 *)*(u64 *)(look_ref[1] + 8)) { ++*(u64 *)(*(u64 *)(*(u64 *)(c->x[1] + 8) + 8) + 8); shares--; }   /* (one more has it; ours is given up after) */
        pq(*(u64 *)(*(u64 *)(pic + 0xd8) + 0x18) + 8, *(u64 *)(o + 8) + 0x38);
    } else if (fn == 0x71037799d0ull) { u64 b = block(*(u64 *)(a + 8)); pf(b + 8, 1); pf(b + 0xc, 1); }
    else if (fn == 0x7100000020ull) *(u32 *)c->x[8] = *(u32 *)(a + 8);
    else { fprintf(stderr, "called %llx\n", (unsigned long long)fn); exit(3); }
}
void fake_sss(int n) {
    map_();
    sss = room(0x400);
    { u64 a = room(16), b = room(16), h = room(16); pq(h, a); pq(sss + 0x48, h); pq(sss + 0x50, b); }   /* (the small pictures' and the big ones' keepers) */
    stage_root = pane(0, "RootPane", 0, 0, 1920, 1080);
    u64 content = pane(stage_root, "content", 0, 0, 30, 40), r = pane(content, "anim_R_00", 0, 0, 30, 40), bg = pane(r, "bg", 0, 0, 30, 40), l;
    pane(bg, "bg_mode_base_color", 389, -29, 1380, 1005);
    pane(bg, "black_base_com", 322, -36, 1258, 976);
    streaks_(pane(bg, "mask_00", 322, -36, 1258, 976));
    btns = pane(pane(r, "stage_normal", 0, 0, 30, 40), "stage_normal_btns", 0, 0, 30, 40);
    l = pane(content, "anim_L_00", 0, 0, 30, 40);
    pane(l, "arrows", -643, -38, 30, 40);
    pane(l, "preview_stage", 0, 0, 30, 40);
    u64 v = room(24 * 140);
    pq(sss + 0x168, v); pq(sss + 0x170, v + 24 * (u64)n);
    for (int i = 0; i < 128; i++) {
        char nm[32];
        float x = -238 + (float)(i % 11) * 112, y = 394 - (float)(i / 11) * 86;
        snprintf(nm, sizeof nm, "set_parts_n_stage_%03d", i);
        u64 p = pane(btns, nm, x, y, 146, 144);
        /* (as the game's p99_melee_com_btn0_00: its own panes two and three down) */
        u64 in = pane(pane(pane(p, "RootPane", 0, 0, 1920, 1080), "btn", 0, 0, 30, 40), "btn_blink", 0, 0, 30, 40), c = pane(in, "csr", 0, 0, 30, 40);
        pane(in, "hit", 0, 0, 112, 86);
        pane(in, "bg_base", 0, 0, 112, 86);
        u64 v_ = pane(in, "view_rep_stage", 0, 0, 30, 40), pic = pane(v_, "set_rep_stage", 0, 0, 108, 82);
        pane(c, "crs_line", 0, 0, 132, 104);
        if (i < 3) *(u8 *)(v_ + 0x59) = 0;   /* (random's) */
        picture(pic);
        if (i >= n) { *(u8 *)(p + 0x58) = 0; continue; }
        /* (the first ones real: 3D Land, Battlefield, Final Destination, Pokemon Stadium 2, Random) */
        static const u64 REAL[] = {0x15ecd25250ull, 0x154b5c4392ull, 0xc40bf5050ull, 0x16c133cba8ull, 0xf1f1e484cull};
        pq(v + 24 * (u64)i, 0x69ull << 56 | (i < 5 ? REAL[i] : 0xf00000000ull + (u64)i));
        pf(v + 24 * (u64)i + 8, x - 56); pf(v + 24 * (u64)i + 12, x + 56); pf(v + 24 * (u64)i + 16, y - 43); pf(v + 24 * (u64)i + 20, y + 43);
    }
    mgr = room(0x130 * 10 + 0x100);
    pq(sss + 0x70, mgr);
    *(i32 *)(mgr + 0xbe0) = 1;
    for (int i = 0; i < 10; i++) token(i, gf(v + 24 * 5 + 8) + 56, gf(v + 24 * 5 + 16) + 43);
    pq(sss + 0x60, make_hand(0, 0));
}
void fake_frame(float wide) {
    if (css) {
        static Cpu q;
        static u64 st;
        if (!st) {   /* (a stack where the game's are: not in the memory its things are in) */
            if (mmap((void *)STACK_BASE, 0x4000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) != (void *)STACK_BASE) { perror("mmap"); exit(2); }
            st = STACK_BASE + 0x4000;
        }
        q.sp = st;
        css_made(&q);
        sel_css_update(css, 0); css_look(&q); sel_root(base_root, wide);
    }
    if (sss) { sel_sss_update(sss, 0); sel_root(stage_root, wide);
        void sel_sss_pictures(Cpu *, u64);
        static Cpu c;
        static u64 stack;
        if (!stack) stack = room(0x2000) + 0x2000;
        c.sp = stack;
        sel_sss_pictures(&c, sss); }
}

#ifndef MENU_PICTURE
const char *display_ini_path(void) { return "config/display.ini"; }
static u64 icon(int i) { char n[32]; snprintf(n, sizeof n, "set_parts_chr_s_%02d", i); return find_(base_root, n); }
static void say(const char *what, u64 root) {
    printf("%s", what);
    static const char *const P[] = {"black_base_def", "mask", "mask_root", "masking", "bg_mode_base", "black_base_com", "mask_00", "preview_stage"};
    for (int i = 0; i < 8; i++) { u64 p = find_(root, P[i]); if (p) printf(" %s=%g,%g,%g,%d", P[i], gf(p + 0x30), gf(p + 0x50), gf(p + 0x48), *(u8 *)(p + 0x58) & 1); }
    printf("\n");
}
static void grid(void) {
    u64 g = *(u64 *)(css + 0xdd0), v = *(u64 *)g;
    for (int i = 0; i < n_icons; i++) {
        u64 p = icon(i), e = v + 0xb0 * (u64)i, r = find_(p, "set_rep_chara"), l = find_(p, "line_2"), t = find_(p, "name_onoff");
        char n[32];
        snprintf(n, sizeof n, "set_parts_chr_bg_s_%02d", i);
        u64 b = find_(base_root, n);
        printf("icon %d %g %g %g %g box %g %g %g %g back %g %g %g %g pic %g %g %g line %g %g name %g\n", i, gf(p + 0x30), gf(p + 0x34), gf(p + 0x48), gf(p + 0x4c),
               gf(e + 0x48), gf(e + 0x4c), gf(e + 0x50), gf(e + 0x54), gf(b + 0x30), gf(b + 0x34), gf(b + 0x50), gf(b + 0x54),
               gf(r + 0x50), gf(r + 0x54), gf(r + 0x34), gf(l + 0x50), gf(l + 0x54), gf(t + 0x34));
    }
    printf("token %g %g to %g %g, 2nd %g %g, may %g %g\nhand may %g %g picks %g %g %g %g\nstreak %08x\n", gf(mgr + 0xe0), gf(mgr + 0xe4), gf(mgr + 0xf0), gf(mgr + 0xf4), gf(mgr + 0x130 + 0xe0),
           gf(mgr + 0x130 + 0xe4), gf(mgr + 0xd0), gf(mgr + 0xd4), gf(hand + 0x90), gf(hand + 0x94), gf(hand_of_ + 0x148), gf(hand_of_ + 0x14c), gf(hand_of_ + 0x150), gf(hand_of_ + 0x154), *(u32 *)(mats + 0xc));
    say("css", base_root);
}
/* commands, one a line: css <n>, sss <n>, frames <n> <wide>, set <mode> <span> <per row> <w> <h> <gap> <black> <hue>, one <i> <w> <h>, move <i> <to>,
 * begin, cancel, save, reset, anim (the game writes its icons' sizes again), press <x> <y> <buttons>, show, stages */
int main(void) {
    char line[256];
    while (fgets(line, sizeof line, stdin)) {
        int a, b, c;
        float w;
        SelCfg s = sel_cfg;
        if (sscanf(line, "css %d", &a) == 1) fake_css(a);
        else if (sscanf(line, "sss %d", &a) == 1) fake_sss(a);
        else if (sscanf(line, "frames %d %f", &a, &w) == 2) while (a--) fake_frame(w);
        else if (sscanf(line, "set %d %d %d %d %d %d %d %d", &s.mode, &s.span, &s.per_row, &s.w, &s.h, &s.gap, &s.black, &s.hue) == 8) sel_cfg = s;
        else if (sscanf(line, "one %d %d %d", &a, &b, &c) == 3) sel_icon_resize(a, b, c);
        else if (sscanf(line, "move %d %d", &a, &b) == 2) sel_icon_move(a, b);
        else if (sscanf(line, "scr %d", &a) == 1) sel_scr = a;
        else if (sscanf(line, "sharp %d", &a) == 1) sel_cfgs[1].sharp = a;
        else if (sscanf(line, "shrink %d %f", &a, &w) == 2) { char n[32]; snprintf(n, sizeof n, "set_parts_n_stage_%03d", a); u64 q = *(u64 *)(find_(find_(btns, n), "hit") + 0x18); pf(q + 0x48, w); pf(q + 0x4c, w); }   /* (its button, as its animation does) */
        else if (sscanf(line, "scale %d", &a) == 1) { char n[32]; snprintf(n, sizeof n, "set_parts_n_stage_%03d", a); u64 q = *(u64 *)(find_(find_(btns, n), "hit") + 0x18); printf("scale %g %g\n", gf(q + 0x48), gf(q + 0x4c)); }
        else if (!strncmp(line, "drag ", 5) || !strncmp(line, "snap ", 5)) {   /* icon i's corner taken and moved by (dx, dy) in ten steps, a frame each: how far the corner is from the pointer */
            int cx, cy, w0, h0; float dx, dy, q[4];
            if (sscanf(line + 5, "%d %d %d %f %f", &a, &cx, &cy, &dx, &dy) == 5 && sel_icon_box(a, q)) {
                float x = q[0] + cx * q[2] / 2, y = q[1] + cy * q[3] / 2;
                int was[2]; sel_icon_size(a, &was[0], &was[1]);
                w0 = (int)q[2]; h0 = (int)q[3];
                for (int k = 1; k <= 10; k++) {
                    u64 t = rt_now_ns();
                    sel_icon_stretch(a, cx, cy, x + dx * k / 10, y + dy * k / 10, w0, h0, dx * k / 10, dy * k / 10, line[0] == 's' ? was : NULL);
                    t = rt_now_ns() - t;
                    fake_frame(1); fake_frame(1);
                    sel_icon_box(a, q); sel_icon_size(a, &b, &c);
                    printf("drag %d %d is %.0f %.0f of %.0f %.0f off %g %g us %d\n", b, c, q[2], q[3], w0 + cx * dx * k / 10, h0 + cy * dy * k / 10, q[0] + cx * q[2] / 2 - x - dx * k / 10, q[1] + cy * q[3] / 2 - y - dy * k / 10, (int)(t / 1000));
                }
            }
        } else if (!strncmp(line, "carry ", 6)) {   /* icon i held at (x, y): how often it changes its place while the pointer stays */
            float x, y; int moves = 0;
            sscanf(line, "carry %d %f %f", &a, &x, &y);
            for (int k = 0; k < 20; k++) { moves += sel_icon_carry(a, x, y); fake_frame(1); }
            printf("carry place %d moves %d under %d\n", sel_icon_place(a), moves, sel_icon_at(x, y));
        }
        else if (sscanf(line, "absent %d", &a) == 1) absent = a;
        else if (sscanf(line, "slow %d", &a) == 1) slow = a;
        else if (!strncmp(line, "making", 6)) printf("making at most %d\n", making_most);
        else if (sscanf(line, "render %d %d", &a, &b) == 2) { sel_cfg.render = a; sel_cfg.closer = b; }
        else if (!strncmp(line, "prof new", 8)) printf("new %d\n", sel_prof_new());
        else if (sscanf(line, "prof load %d", &a) == 1) printf("load %d\n", sel_prof_load(a));
        else if (!strncmp(line, "prof name ", 10)) { line[strcspn(line, "\n")] = 0; printf("name %d\n", sel_prof_rename(line + 10)); }
        else if (!strncmp(line, "prof delete", 11)) sel_prof_delete();
        else if (!strncmp(line, "prof", 4)) {
            printf("profiles %d in use %d kept %d changed %d width %d icon0 %d:", sel_prof_count(), sel_prof_now(), sel_prof_kept(), sel_edit_changed(), sel_cfg.w, sel_icon_place(0));
            for (int k = 0; k < sel_prof_count(); k++) printf(" [%s]", sel_prof_name(k));
            printf("\n");
        }
        else if (sscanf(line, "online flip %d", &a) == 1) sel_online_flip(a);
        else if (sscanf(line, "online keep %d", &a) == 1) printf("keep %d\n", sel_online_keep(a));
        else if (!strncmp(line, "online next", 11)) sel_online_next(1);
        else if (!strncmp(line, "online", 6)) {
            printf("online %d of %d, list %d changed %d:", sel_online_count(), sel_count(), sel_online_mode(), sel_edit_changed());
            for (int i = 0; i < sel_count(); i++) if (sel_online_stage(i) == 1) printf(" %s;", sel_icon_name(i));
            printf(" legal end %d, 3dland %d\n", sel_online_has(0x69ull << 56 | 0xc40bf5050ull), sel_online_has(0x15ecd25250ull));
        }
        else if (!strncmp(line, "begin", 5)) sel_edit_begin();
        else if (!strncmp(line, "cancel", 6)) sel_edit_cancel();
        else if (!strncmp(line, "save", 4)) sel_edit_save();
        else if (!strncmp(line, "reset", 5)) sel_edit_reset();
        else if (!strncmp(line, "anim", 4)) for (int i = 0; i < n_icons; i++) { u64 l = find_(icon(i), "line_2"); pf(l + 0x50, 138); pf(l + 0x54, 82); }
        else if (sscanf(line, "press %d %d %d", &a, &b, &c) == 3) {
            pf(hand + 0x60, (float)a); pf(hand + 0x64, (float)b);
            fake_frame(2);
            u64 k = sel_buttons(0, (u64)c);
            int o = sel_take_open();
            printf("press %llu open %d%s\n", (unsigned long long)k, o != 0, o == 2 ? " stage" : "");
        } else if (!strncmp(line, "names", 5)) printf("names %s, %s, %s\n", sel_icon_name(0), sel_icon_name(1), sel_icon_name(40));
        else if (!strncmp(line, "show", 4)) grid();
        else if (sscanf(line, "fx %d %d", &a, &b) == 2) sel_cfg.fx[a] = b;
        else if (sscanf(line, "look %d", &a) == 1) {   /* what an icon's pictures are: its picture, where it stands, its lines; the effect's strips */
            u64 q = find_(icon(a), "set_rep_chara"), v = *(u64 *)(*(u64 *)(q + 0xd8) + 0x18), l = find_(icon(a), "line_2"), z = find_(icon(a), "select_line");
            static const char *const H[] = {"chara_bg_hd_00", "chara_bg_hd_01", "chara_bg_hd_02"};
            #define NAME(at) ({ const char *n_ = "?"; for (int i_ = 0; i_ < ntexs; i_++) if (texs[i_].info == *(u64 *)(at)) n_ = texs[i_].name; n_; })
            #define TEX0(p) (*(u64 *)(*(u64 *)((p) + 0xd8) + 0x18) + 8)
            printf("look %s at %g %g size %g %g uv %g %g %g laid %g loads %d lines %s %s", NAME(v + 8), gf(q + 0x30), gf(q + 0x34), gf(q + 0x50), gf(q + 0x54), gf(v + 0x10), gf(v + 0x14), gf(v + 0x1c),
                   gf(v + 0x34 + 8), (int)loads, NAME(TEX0(l)), NAME(TEX0(z)));
            for (int i = 0; i < 3; i++) { u64 p = find_(base_root, H[i]); printf(" %s", NAME(TEX0(p) + (i == 2 ? 0x10 : 0))); }
            int other = 0;
            for (int i = 0; i < ntexs - 2; i++) other += *(u8 *)(texs[i].data + 7) != i + 1 || *(u8 *)(texs[i].data + texs[i].size - 1) != i + 1 || *(u8 *)texs[i].data != i + 1;
            printf(" drawn over %d shares %d\n", other, shares);
        } else if (!strncmp(line, "leave", 5)) {   /* the screen left: its memory is the system's again, and other layouts are laid out for a while */
            css = 0; ntexs = 0; asked = 0; mats = 0; smalls[0] = 0;
            mprotect((void *)arena, 64 << 20, PROT_NONE);
            arena += 64 << 20;
            if (mmap((void *)arena, 64 << 20, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) != (void *)arena) { perror("mmap"); exit(2); }
            at = arena + 0x1000;
            u64 other = pane(0, "RootPane", 0, 0, 1920, 1080);
            pane(other, "title", 0, 0, 30, 40);
            for (int i = 0; i < 40; i++) { sel_root(other, 1); usleep(20000); }
            printf("left\n");
        } else if (!strncmp(line, "hitch", 5)) usleep(400000);   /* (a slow frame while it is up) */
        else if (!strncmp(line, "stages", 6)) {
            u64 v = *(u64 *)(sss + 0x168);
            for (int i = 0; i < (int)((*(u64 *)(sss + 0x170) - v) / 24); i++) {
                char n[32];
                snprintf(n, sizeof n, "set_parts_n_stage_%03d", i);
                u64 p = find_(btns, n), e = v + 24 * (u64)i;
                u64 q = find_(p, "set_rep_stage"), b = block(q), o = *(u64 *)(*(u64 *)(*(u64 *)(q + 0xd8) + 0x18) + 8);
                printf("stage %d %g %g %g box %g %g %g %g pic %g %g of %d x %g %g base %g %g\n", i, gf(p + 0x30), gf(p + 0x34), gf(p + 0x48), gf(e + 8), gf(e + 12), gf(e + 16), gf(e + 20),
                       gf(q + 0x50), gf(q + 0x54), *(u32 *)(o + 8) & 0xffff, gf(b + 8), gf(b + 0xc), gf(find_(p, "bg_base") + 0x50), gf(find_(p, "bg_base") + 0x54));
            }
            printf("token %g %g\n", gf(mgr + 0xe0), gf(mgr + 0xe4));
            say("sss", stage_root);
        }
        fflush(stdout);
    }
    return 0;
}
#else
#include <pthread.h>
/* FAKE_CSS=<fighters>, FAKE_WIDE=<times 16:9>, FAKE_SET="<as set above>", FAKE_ONE="<i> <w> <h>", FAKE_OPEN=1: its button pressed;
 * FAKE_SSS=<stages>: the stage select instead (with FAKE_CSS too); FAKE_BOXES=<file>: where the icons ended, for the picture's sake */
static void *run(void *x) {
    float wide = getenv("FAKE_WIDE") ? (float)atof(getenv("FAKE_WIDE")) : 2;
    (void)x;
    for (int k = 0;; k++) {
        SelCfg s = sel_cfg;
        int i, w, h;
        fake_frame(wide);
        if (k == 30 && getenv("FAKE_OPEN")) { float b[4]; if (sel_button_box(b)) { pf(hand + 0x60, b[0]); pf(hand + 0x64, b[1]); fake_frame(wide); sel_buttons(0, 0); sel_buttons(0, 1); sel_buttons(0, 0); } }
        if (k == 60 && getenv("FAKE_SET") && sscanf(getenv("FAKE_SET"), "%d %d %d %d %d %d %d %d", &s.mode, &s.span, &s.per_row, &s.w, &s.h, &s.gap, &s.black, &s.hue) == 8) sel_cfg = s;
        if (k == 60 && getenv("FAKE_ONE") && sscanf(getenv("FAKE_ONE"), "%d %d %d", &i, &w, &h) == 3) sel_icon_resize(i, w, h);
        if (k == 80 && getenv("FAKE_BOXES")) {
            FILE *f = fopen(getenv("FAKE_BOXES"), "w");
            float b[4];
            for (i = 0; f && i < sel_count(); i++) if (sel_icon_box(i, b)) fprintf(f, "%g %g %g %g\n", b[0], b[1], b[2], b[3]);
            if (f) fclose(f);
        }
        usleep(8000);
    }
    return NULL;
}
__attribute__((constructor)) static void start(void) {
    pthread_t t;
    if (!getenv("FAKE_CSS")) return;
    if (getenv("FAKE_SSS")) { fake_sss(atoi(getenv("FAKE_SSS"))); sel_scr = 1; } else fake_css(atoi(getenv("FAKE_CSS")));
    pthread_create(&t, NULL, run, NULL);
    usleep(100000);
}
#endif
