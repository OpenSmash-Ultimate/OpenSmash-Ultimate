/* The character select and the stage select on a picture wider than 16:9, and the player's own arrangement of the
 * character select, and the stage select's the same way (2026-12-23).
 *
 * What the game has (13.0.5, main.reloc.bin read 2026-12-23):
 *   - The character select's grid (main+0x19eb840 makes it): the screen's object +0xdd0 -> a vector of 0xb0-byte entries,
 *     an icon's each: +0 the fighter (hash40 of ui_chara_*, a kind in its top byte), +0x48 / +0x4c the least and most x and
 *     +0x50 / +0x54 the least and most y a token picks it in, in the layout's units, y up. The icons are the layout's parts
 *     chr_s_btn > set_parts_chr_s_00.., in the vector's order, each at its place (+0x30, +0x34), its size its part's "hit"
 *     pane's; behind each, a window onto the coloured backdrop, mask_root > masking > set_parts_chr_bg_s_00.., of the same
 *     place and size. The game takes the number of columns and one of nine icon sizes (window_size_00..08) from a table by
 *     how many fighters there are, and reads the places again from the vector only.
 *   - A token (hle_cursor_mouse.c has the rest): +0xc0 / +0xc4 the least and most x it is shown at, +0xd0 / +0xd4 it may go to.
 *   - The stage select's object (main+0x1b29cb0 updates it): +0x168 a vector of 24-byte entries, a stage's each: +0 the
 *     stage (hash40 of ui_stage_*, a kind in its top byte), +8 / +0xc / +0x10 / +0x14 its box; the icons stage_normal_btns >
 *     set_parts_n_stage_000.. in that order, the picture of each its "set_rep_stage", its size its "hit" pane's, both three
 *     and more panes down (btn > btn_blink > ..). Its hand: +0x60 -> +0x100; its tokens +0x70, as the character select's.
 *   - The stages' pictures: *(scene+0x48) -> the small ones (kind 13), *(scene+0x50) the big ones of the preview (kinds 14 the
 *     stage, 15, 16), which the game asks for, all the stages', as the screen is made. main+0x323f4a0 (x0 what points to
 *     either, x1 the stage, w2 the kind) gives one, main+0x3778b80 puts it on a picture (x0: the pane and what it is).
 *   - A pane: +0x18 its parent, +0x20 / +0x28 its children, +0x30 its place, +0x48 its scale, +0x50 its size, +0x58 bit 0
 *     shown, bit 0x10 "moved", +0xb0 its name. A picture's +0xd8 -> its material, whose two colours (dark, light: four
 *     bytes each) are at +8 and +0xc.
 *
 * So the icons' panes are given places and sizes of our own each time the layout is laid out - after its animations, before
 * the game draws it - and the vectors' boxes with them, and tokens lying on icons go along. Every value written is kept
 * beside the game's own (Own): a value that is not what was written last is the game's, new - so whatever the game sets
 * is followed, and turning this off puts everything back. SSBU_SELECT_SCREENS=0: none of this. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "display.h"
#include "host.h"
#include "select_flow.h"
#include "select_screens.h"
#include "settings.h"

enum { ICONS = 128, STAGES = 140, SEEN = 250000000 };
#define TOKEN 0x130

enum { CSS, SSS };                /* (the two screens) */
SelCfg sel_cfgs[2] = {{SEL_AUTO, 0, 0, 138, 82, 5, 1, -1, {-1, -1, -1, -1, -1, -1}, 0}, {SEL_AUTO, 0, 0, 112, 86, 0, 1, -1, {-1, -1, -1, -1, -1, -1}, 0}};
int sel_scr;                      /* (the one the settings page is about) */
static const SelCfg DEFAULTS[2] = {{SEL_AUTO, 0, 0, 138, 82, 5, 1, -1, {-1, -1, -1, -1, -1, -1}, 0}, {SEL_AUTO, 0, 0, 112, 86, 0, 1, -1, {-1, -1, -1, -1, -1, -1}, 0}};
typedef struct { u64 id; int w, h; } Sized;
typedef struct {
    u64 order[STAGES];            /* (the player's order: the icons it names first, the rest after in the game's) */
    int norder;
    Sized sized[STAGES];          /* (icons with a size of their own) */
    int nsized;
    u64 in[STAGES];   /* (the stage select: the stages of the player's own online list, SEL_ONLINE_OWN) */
    int nin;
} Arr;
static Arr arr[2];
static struct { SelCfg cfg; Arr a; } kept;

static int on(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_SELECT_SCREENS"); v = !(e && *e == '0'); }
    return v;
}
static int guest(u64 v) { return (v >= ALIAS_BASE && v < ALIAS_BASE + ALIAS_SIZE) || (v >= HEAP_BASE && v < HEAP_BASE + HEAP_LIMIT); }
static float ldf(u64 a) { u32 v = ld32(a); float f; memcpy(&f, &v, 4); return f; }
static void stf(u64 a, float f) { u32 v; memcpy(&v, &f, 4); st32(a, v); }

/* a value of the game's we write over: its own is orig */
typedef struct { u64 at; float orig, mine; } Own;
static float own(Own *o, u64 at) {
    float v = ldf(at);
    if (o->at != at || v != o->mine) { o->at = at; o->orig = v; o->mine = v; }
    return o->orig;
}
static int put(Own *o, u64 at, float v) {
    if (o->at != at) own(o, at);
    if (o->mine == v && ldf(at) == v) return 0;
    stf(at, v);
    o->mine = v;
    return 1;
}
static void moved(u64 pane) { st8(pane + 0x58, ld8(pane + 0x58) | 0x10); }

static int name_is(u64 p, const char *n) {
    for (int i = 0; i < 24; i++) {
        char c = (char)ld8(p + 0xb0 + (u64)i);
        if (c != n[i]) return 0;
        if (!c) return 1;
    }
    return 1;
}
/* the number after `prefix` in the pane's name, or -1 */
static int numbered(u64 p, const char *prefix) {
    char nm[25];
    for (int i = 0; i < 24; i++) nm[i] = (char)ld8(p + 0xb0 + (u64)i);
    nm[24] = 0;
    size_t k = strlen(prefix);
    if (strncmp(nm, prefix, k) || nm[k] < '0' || nm[k] > '9') return -1;
    return atoi(nm + k);
}
#define EACH_CHILD(p, k) \
    for (u64 node_ = ld64((p) + 0x28), k; node_ != (p) + 0x20 && guest(node_) && (k = node_ - 8, 1); node_ = ld64(node_ + 8))
static u64 find(u64 p, const char *name, int depth) {
    EACH_CHILD(p, k) {
        if (name_is(k, name)) return k;
        if (depth > 0) { u64 r = find(k, name, depth - 1); if (r) return r; }
    }
    return 0;
}

#include "select_textures.h"

/* ---- the character select's icons -------------------------------------------------------- */
static u64 ids_[2][STAGES];                 /* (from the grid, at the update) */
static volatile int n_[2];
static struct { float w, h; } base_[2][STAGES];   /* the size the game gave each */
static SelBox at_[2][STAGES];               /* as it stands */
static volatile int placed_[2];             /* (icons at_ holds; 0: the game's own arrangement) */
static volatile u64 up_at[2];
#define ids ids_[CSS]
#define nicons n_[CSS]
#define base base_[CSS]
#define placed placed_[CSS]
#define css_at up_at[CSS]
static volatile float wide_ = 1;
typedef struct { u64 at, orig, mine; } OwnPtr;   /* (a texture's: which one a picture has) */
static u64 own_ptr(OwnPtr *o, u64 at) {
    u64 v = ld64(at);
    if (o->at != at || v != o->mine) { o->at = at; o->orig = v; o->mine = v; }
    return o->orig;
}
static void put_ptr(OwnPtr *o, u64 at, u64 v) {
    own_ptr(o, at);
    if (o->mine != v) { st64(at, v); o->mine = v; }
}
typedef struct { Own x, y, sx, sy, bx, by, bw, bh, part[20][2], px, py, pw, ph; OwnPtr line[5]; int touched, lined, full; } IconOwn;
static IconOwn icon_own[ICONS], stage_own[STAGES];

static int is_up(int scr) { return on() && up_at[scr] && rt_now_ns() - up_at[scr] < SEEN && n_[scr] > 0; }
int sel_css_up(void) { return is_up(sel_scr); }
int sel_any_up(void) { return is_up(SSS) ? 2 : is_up(CSS) ? 1 : 0; }
int sel_count(void) { return is_up(sel_scr) ? n_[sel_scr] : 0; }

/* The picture's part of the icon stays as it is drawn: a longer icon has it in its middle, the backdrop's colour beside it.
 * What is drawn as big as the icon (its lines, the chosen look) grows with it, the lines as wide as they were (lines_do);
 * what stands in a corner goes with that. An icon with the room for it has the fighter's full render (full_do). */
enum { BOX, FOOT, LEFT_TOP, RIGHT_TOP };
typedef struct { const char *name; int how; } Part;
static const Part STAGE_PARTS[] = {{"set_rep_stage", BOX}, {"bg_base", BOX}, {"bg_random", BOX}, {"bg_all", BOX},
    {"crs_p_color", BOX}, {"crs_h_light", BOX}, {"crs_black", BOX}, {"crs_line", BOX}, {NULL, 0}};
static const Part PARTS[] = {
    {"line_2", BOX}, {"line_4", BOX}, {"select_color", BOX}, {"select_hl", BOX}, {"select_line", BOX}, {"pic_vip", BOX}, {"compe_chr_line", BOX},
    {"set_rep_chara", FOOT}, {"set_rep_chara_2", FOOT}, {"name_onoff", FOOT}, {"kumite", LEFT_TOP}, {"hd", LEFT_TOP}, {"dash_pos", RIGHT_TOP}, {NULL, 0}};
static int rep_full;   /* (the icon laid out now has its full render: that has a place of its own) */
static void parts_do(const Part *PARTS, u64 p, IconOwn *o, float dw, float dh, int depth) {
    EACH_CHILD(p, k) {
        int did = 0;   /* (what is inside a part goes with it) */
        for (int i = 0; PARTS[i].name; i++) {
            if (!name_is(k, PARTS[i].name)) continue;
            did = 1;
            if (rep_full && name_is(k, "set_rep_chara")) break;
            Own *a = &o->part[i][0], *b = &o->part[i][1];
            int m = 0;
            if (PARTS[i].how == BOX) {
                m |= put(a, k + 0x50, own(a, k + 0x50) + dw);
                m |= put(b, k + 0x54, own(b, k + 0x54) + dh);
            } else {
                float sx = PARTS[i].how == LEFT_TOP ? -1.f : PARTS[i].how == RIGHT_TOP ? 1.f : 0, sy = PARTS[i].how == FOOT ? -1.f : 1.f;
                m |= put(a, k + 0x30, own(a, k + 0x30) + sx * dw / 2);
                m |= put(b, k + 0x34, own(b, k + 0x34) + sy * dh / 2);
            }
            if (m) moved(k);
            break;
        }
        if (depth > 0 && !did) parts_do(PARTS, k, o, dw, dh, depth - 1);
    }
}
/* ---- a longer icon's lines, a big one's full render, the effect's colours --------------------- */
/* Lines. An icon's are pictures as big as it is: its outline (a quarter, mirrored), and chosen a frame and the line in it.
 * Drawn longer they came out thicker one way, over the picture and the name. The layout has them in nine sizes
 * (.._00 to _08), of which one is in use at a time; the other eight are drawn over, each for one shape of icon there is
 * now, and that icon's pictures given those. More than eight shapes: the ones after stay drawn out. */
enum { L_COLOR, L_LINE, L_OUT, L_KINDS, L_SIZES = 9 };
static const char *const LINE_TEX[L_KINDS] = {"chara_select_btn0_00_lt_color_0%d^s", "chara_select_btn0_00_lt_line_0%d^s", "chara_select_btn0_00_lt_outline_0%d^s"};
static const struct { const char *name; int kind; } LINED[5] = {{"line_2", L_OUT}, {"line_4", L_OUT}, {"select_color", L_COLOR}, {"select_hl", L_COLOR}, {"select_line", L_LINE}};
static struct { float w, h; } shape_[ICONS];             /* the shape each icon has, in the units the game drew it in (0: the game's) */
static struct { float w, h; int ready; } lines[L_SIZES];
static u64 line_info[L_KINDS][L_SIZES];                  /* (what a picture holds of each) */
static volatile int line_base = -1;                      /* (the size in use) */
static int line_slot(float w, float h) {
    for (int k = 0; k < L_SIZES; k++) if (lines[k].ready && fabsf(lines[k].w - w) < 0.25f && fabsf(lines[k].h - h) < 0.25f) return k;
    return -1;
}
static u64 first_tex(u64 pane, int which) {   /* (where a picture's material has its texture `which`; 0: it has not) */
    u64 m = guest(pane) ? ld64(pane + 0xd8) : 0, v;
    if (!guest(m) || !guest(v = ld64(m + 0x18)) || (int)(ld32(m + 0x14) & 3) <= which) return 0;
    return v + 0x10 * (u64)which + 8;
}
static void lines_do(u64 p, IconOwn *o, int i) {
    int k = shape_[i].w > 0 ? line_slot(shape_[i].w, shape_[i].h) : -1;
    if (k < 0 && !o->lined && !(i == 0 && line_base < 0)) return;
    if (k < 0 && o->lined && shape_[i].w > 0) return;   /* (its new shape's are drawn before the next picture: the last ones till then, not the game's drawn out) */
    for (int n = 0; n < 5; n++) {
        u64 q = find(p, LINED[n].name, 5), at = q ? first_tex(q, 0) : 0;
        if (!at) continue;
        u64 its = own_ptr(&o->line[n], at);
        if (!n && line_base < 0) {   /* (which of the sizes the game has now) */
            Tex t;
            const char *z;
            line_base = tex_info(its, &t) && (z = strstr(t.name, "_outline_0")) && z[10] >= '0' && z[10] <= '8' ? z[10] - '0' : 99;
            if (line_base == 99) fprintf(stderr, "[select] the icons' lines are not the ones known: they stay as drawn\n");
        }
        put_ptr(&o->line[n], at, k >= 0 && line_info[LINED[n].kind][k] ? line_info[LINED[n].kind][k] : its);
    }
    o->lined = k >= 0;
}

/* The full render (ui/replace/chara/chara_5, the game's own, by way of the screen's own loader). The icon's picture gets
 * it, its pane made exactly the part of it the fighter is in: as big as the icon has room for, its feet on the ground. */
static u64 reps[ICONS];                                  /* (the icons' pictures, as last laid out) */
static struct { int state, known; int waited; float tw, th, u[4]; u64 set, scale, tex, count; } full[ICONS];   /* (state: 1 asked for, 2 on it, -1 there is none; tex, count: our share of it till it is on) */
static struct { Own sx, sy, u, v, tx, ty; } full_own[ICONS];
static int full_fits(int i, const SelBox *z, float w0, float h0, float *k) {   /* (k: the render's size on the icon, in its units) */
    float s = fminf(z->w / w0, z->h / h0), w = z->w / s - 8, h = z->h / s - 9;
    float bw = full[i].known ? (full[i].u[1] - full[i].u[0]) * full[i].tw : 0.62f, bh = full[i].known ? (full[i].u[3] - full[i].u[2]) * full[i].th : 1;
    *k = fminf(w / bw, h / bh);
    float tall = bh * *k;
    int how = sel_cfgs[CSS].render;
    if (how == RENDER_OFF || how == RENDER_ALL) return how == RENDER_ALL;
    /* (an icon drawn out wide: its small picture ends beside the middle, cut off; the render does not) */
    if (z->w / s >= 1.2f * w0 && tall * s >= 40) return 1;
    /* (an icon of the game's shape is filled by its small picture, however big: the render when there is height to spare, or room for all of it) */
    return tall * s >= 230 || (z->h / s >= 1.2f * h0 && tall >= 1.1f * h0 && tall * s >= 90);
}
/* where icon i stands, for its render: as arranged; the game's own arrangement has them only when every icon is to */
static const SelBox *full_box(int i, const SelBox *arranged, float w0, float h0) {
    static SelBox own_[ICONS];
    if (arranged || sel_cfgs[CSS].render != RENDER_ALL) return arranged;
    own_[i] = (SelBox){0, 0, w0, h0};
    return &own_[i];
}
static int back(Own *o, u64 at) { float v = own(o, at); return put(o, at, v); }   /* (the game's own again) */
static void full_do(u64 p, IconOwn *o, int i, const SelBox *z, float w0, float h0) {
    float k;
    u64 b = 0, m, v;
    int laid = full[i].scale && guest(m = ld64(p + 0xd8)) && guest(v = ld64(m + 0x18));
    if (laid) b = v + full[i].scale;
    int on_ = z && laid && full[i].state == 2 && ld64(v + 8) == full[i].set && full_fits(i, z, w0, h0, &k);
    if (!on_ && !o->full) return;
    u64 srt = laid ? v + (ld32(m + 0x10) & 3) * 0x10 : 0;   /* (its texture's move, turn and scale) */
    if (!on_) {
        int c = back(&o->px, p + 0x30);
        c |= back(&o->py, p + 0x34);
        c |= back(&o->pw, p + 0x50);
        c |= back(&o->ph, p + 0x54);
        if (c) moved(p);
        if (laid) {
            back(&full_own[i].u, srt); back(&full_own[i].v, srt + 4); back(&full_own[i].tx, srt + 0xc); back(&full_own[i].ty, srt + 0x10);
            back(&full_own[i].sx, b + 8); back(&full_own[i].sy, b + 0xc);
        }
        o->full = 0;
        return;
    }
    const float *u = full[i].u;
    k *= 1 + (float)sel_cfgs[CSS].closer / 100;   /* (closer: from the head down, what the icon has no room for left out) */
    float s = fminf(z->w / w0, z->h / h0), h = z->h / s, bw = (u[1] - u[0]) * full[i].tw * k, bh = (u[3] - u[2]) * full[i].th * k, mid = (u[2] + u[3]) / 2;
    if (sel_cfgs[CSS].closer) {
        bw = fminf(bw, z->w / s - 8);
        if (bh > h - 9) { bh = h - 9; mid = u[2] + bh / (2 * full[i].th * k); }
    }
    int c = put(&o->pw, p + 0x50, bw);
    c |= put(&o->ph, p + 0x54, bh);
    c |= put(&o->px, p + 0x30, 0);
    c |= put(&o->py, p + 0x34, -h / 2 + 3 + bh / 2);
    if (c) moved(p);
    put(&full_own[i].u, srt, (u[0] + u[1]) / 2 - 0.5f);
    put(&full_own[i].v, srt + 4, mid - 0.5f);
    put(&full_own[i].tx, srt + 0xc, 1);
    put(&full_own[i].ty, srt + 0x10, 1);
    put(&full_own[i].sx, b + 8, k);
    put(&full_own[i].sy, b + 0xc, k);
    o->full = 1;
}

static int whole;   /* (the icons laid out now are never smaller than their places: SelCfg.sharp) */
/* icon p, w0 x h0 as the game made it, put at box b (0: back as the game has it) */
static void icon_put(const Part *parts, u64 p, IconOwn *o, float w0, float h0, const SelBox *b) {
    float x = own(&o->x, p + 0x30), y = own(&o->y, p + 0x34), sx = own(&o->sx, p + 0x48), sy = own(&o->sy, p + 0x4c), dw = 0, dh = 0;
    if (whole) { if (sx > 0.3f && sx < 1) sx = 1; if (sy > 0.3f && sy < 1) sy = 1; }
    if (b) {
        float s = fminf(b->w / w0, b->h / h0);
        x = b->x; y = b->y;
        sx *= s; sy *= s;
        dw = b->w / s - w0;
        dh = b->h / s - h0;
        if (dw < 0.05f) dw = 0;
        if (dh < 0.05f) dh = 0;
    }
    int m = put(&o->x, p + 0x30, x);
    m |= put(&o->y, p + 0x34, y);
    m |= put(&o->sx, p + 0x48, sx);
    m |= put(&o->sy, p + 0x4c, sy);
    if (m) moved(p);
    if (dw > 0 || dh > 0 || o->touched) parts_do(parts, p, o, dw, dh, 5);
    o->touched = dw > 0 || dh > 0;
}

static int rank_of(const Arr *a, int scr, int i) {
    for (int k = 0; k < a->norder; k++) if (a->order[k] == ids_[scr][i]) return k;
    return STAGES + i;
}
static const Sized *size_of(const Arr *a, u64 id) {
    for (int k = 0; k < a->nsized; k++) if (a->sized[k].id == id) return &a->sized[k];
    return NULL;
}
static int mode_of(int scr) { return sel_cfgs[scr].mode == SEL_AUTO ? (wide_ > 1.01f ? SEL_FILL : SEL_GAME) : sel_cfgs[scr].mode; }
int sel_mode_now(void) { return mode_of(sel_scr); }
/* how wide the screen counts, 16:9 being 1920 */
static float span_of(int scr) {
    float wide = 1920 * wide_;
    int s = sel_cfgs[scr].span;
    return s == 2 ? 1920 : s == 1 ? fminf(wide, 1080 * 21.0f / 9) : wide;
}

/* where every icon goes, in the room a: out[i] for the grid's icon i; 0 for the game's own arrangement */
static SelArea room_[2];   /* (as last laid out) */
static int arrange_as(const Arr *as, int scr, int n, SelArea a, SelBox *out) {
    const SelCfg *c = &sel_cfgs[scr];
    int mode = mode_of(scr);
    if (mode == SEL_GAME || n <= 0 || base_[scr][0].w < 1 || base_[scr][0].h < 1) return 0;
    float w = (float)c->w, h = (float)c->h, gap = (float)c->gap;
    int per = c->per_row;
    if (mode == SEL_FILL) { int cols; sel_fill(n, base_[scr][0].w / base_[scr][0].h, &a, gap, per, &w, &h, &cols); per = cols; }
    int who[STAGES], rank[STAGES];
    for (int i = 0; i < n; i++) rank[i] = rank_of(as, scr, i);
    for (int i = 0; i < n; i++) {   /* (in the player's order: an insertion sort, the game's order kept among equals) */
        int k = i;
        for (; k > 0 && rank[who[k - 1]] > rank[i]; k--) who[k] = who[k - 1];
        who[k] = i;
    }
    SelBox b[STAGES];
    for (int k = 0; k < n; k++) {
        const Sized *z = size_of(as, ids_[scr][who[k]]);
        b[k].w = z ? (float)z->w : w;
        b[k].h = z ? (float)z->h : h;
    }
    sel_flow(n, b, &a, gap, per);
    for (int k = 0; k < n; k++) out[who[k]] = b[k];
    return n;
}
static int arrange(int scr, int n, SelArea a, SelBox *out) { room_[scr] = a; return arrange_as(&arr[scr], scr, n, a, out); }

/* ---- the layouts, as they are laid out ---------------------------------------------------- */
/* a picture (or a clip) across the 16:9 screen, made as wide as the picture */
typedef struct { const char *name; Own w, x; } Wide;
static void widen(u64 p, Wide *z, float g) {
    if (put(&z->w, p + 0x50, own(&z->w, p + 0x50) * g)) moved(p);
}
static void streaks(u64 mask, int scr) {   /* (color_00..04's dark and light) */
    static u64 mat[2][5];
    static u32 orig[2][5][2], mine[2][5][2];
    static int known = -1;
    int hue = sel_cfgs[scr].hue;
    if (!mask) return;
    if (hue < 0 && !mine[scr][0][1]) return;
    for (int i = 0; i < 5; i++) {
        char nm[12];
        snprintf(nm, sizeof nm, "color_%02d", i);
        u64 p = find(mask, nm, 5), m;
        if (!p || !guest(m = ld64(p + 0xd8))) continue;
        u32 now[2] = {ld32(m + 8), ld32(m + 0xc)};
        if (known < 0) {   /* (once: the two the game's own files give, or the white they would be: else nothing is touched) */
            u8 r = (u8)now[1], g = (u8)(now[1] >> 8), b = (u8)(now[1] >> 16);
            known = (abs(r - 119) <= 2 && abs(g - 162) <= 2 && abs(b - 207) <= 2) || (r > 250 && abs(g - 130) <= 2 && b < 4);
            fprintf(stderr, "[select] the streaks' colours: %08x %08x%s\n", now[0], now[1], known ? "" : " - not the ones known: left alone");
        }
        if (!known) return;
        if (mat[scr][i] != m || now[0] != mine[scr][i][0] || now[1] != mine[scr][i][1]) { mat[scr][i] = m; memcpy(orig[scr][i], now, 8); memcpy(mine[scr][i], now, 8); }
        u32 want[2] = {orig[scr][i][0], orig[scr][i][1]};
        if (hue >= 0) {   /* (as bright as the game's: full colour, a little white in it) */
            float c[3];
            sel_rgb(hue, c);
            want[1] = (want[1] & 0xFF000000u) | (u32)(c[2] * 230) << 16 | (u32)(c[1] * 230) << 8 | (u32)(c[0] * 230);
            want[0] = (want[0] & 0xFF000000u) | (u32)(c[2] * 12) << 16 | (u32)(c[1] * 12) << 8 | (u32)(c[0] * 12);
        }
        for (int k = 0; k < 2; k++) if (now[k] != want[k]) st32(m + 8 + 4 * (u64)k, want[k]);
        memcpy(mine[scr][i], want, 8);
    }
}

/* The effect behind the fighters' icons: three pictures over each other in the backdrop's anim_hd, each a strip of colours
 * (512 x 128, bg_13 and bg_14; bg_23 and bg_24 are there too) drawn through moving clouds of dots: the ground and the sparks
 * on it from the one, the splashes between them from the other. A layer with colours of the player's gets a strip of its own,
 * one of the four no layer left alone uses, drawn over with them. */
enum { STRIPS = 4, LAYERS = 3 };
static const char *const STRIP_TEX[STRIPS] = {"chara_select_bg_13^u", "chara_select_bg_14^u", "chara_select_bg_23^u", "chara_select_bg_24^u"};
static u64 strip_info[STRIPS];
static OwnPtr strip_own[LAYERS];
static int strips_drawn[STRIPS][2];        /* (the colours on each, 0 none) */
static int strips_mine, strips_ever;       /* (some layer has colours of the player's; one had since the game began) */
static int strips_ok;                     /* (1 the four are there; -1 not: the colours are the game's) */
static volatile int look_lock;            /* (the layouts are laid out on the game's workers, sel_css_look runs on its main thread) */
static int look_take(void) { return !__atomic_exchange_n(&look_lock, 1, __ATOMIC_ACQUIRE); }
static void look_give(void) { __atomic_store_n(&look_lock, 0, __ATOMIC_RELEASE); }
static void note(const char *what, int more);
static void effect(u64 frame) {
    static const struct { const char *name; int tex; } L[LAYERS] = {{"chara_bg_hd_00", 0}, {"chara_bg_hd_01", 0}, {"chara_bg_hd_02", 1}};
    const int *fx = sel_cfgs[CSS].fx;
    OwnPtr *o = strip_own;
    int any = 0, strip[LAYERS], used = 0;
    for (int i = 0; i < 6; i++) any |= fx[i] >= 0;
    if (strips_ok <= 0 || (!any && !strips_mine)) return;
    u64 at[LAYERS], hd = find(frame, "anim_hd", 0);   /* (beside what cuts the icons' windows out, masking) */
    Tex t;
    for (int l = 0; l < LAYERS; l++) {
        u64 p = hd ? find(hd, L[l].name, 0) : 0;
        if (!p || !(at[l] = first_tex(p, L[l].tex))) { note("the effect behind the icons is not as read: its colours stay", l); return; }
        u64 its = own_ptr(&o[l], at[l]);
        strip[l] = -1;
        if (fx[2 * l] >= 0 || fx[2 * l + 1] >= 0) continue;
        for (int k = 0; k < STRIPS; k++) if (strip_info[k] == its) { used |= 1 << k; if (tex_info(its, &t)) tex_restore(&t); strips_drawn[k][0] = 0; }
        put_ptr(&o[l], at[l], its);
    }
    strips_mine = any;
    if (!any) return;
    strips_ever = 1;
    for (int l = 0; l < LAYERS; l++) {
        int a = fx[2 * l], b = fx[2 * l + 1];
        if (a < 0 && b < 0) continue;
        if (a < 0) a = b;
        if (b < 0) b = a;
        for (int k = 0; k < STRIPS && strip[l] < 0; k++) if (!(used >> k & 1)) strip[l] = k;
        int k = strip[l];
        used |= 1 << k;
        if (!tex_info(strip_info[k], &t)) continue;
        if (strips_drawn[k][0] != a + 1 || strips_drawn[k][1] != b + 1 || !edited(&t)) {
            float ca[3], cb[3];
            sel_rgb(a, ca);
            sel_rgb(b, cb);
            if (!strip_make(&t, ca, cb)) { static int said; if (!said++) fprintf(stderr, "[select] the effect's colours are not as known (%u x %u, format %x)\n", t.w, t.h, t.fmt); continue; }
            strips_drawn[k][0] = a + 1; strips_drawn[k][1] = b + 1;
            static int told;
            if (told++ < 3) fprintf(stderr, "[select] the effect's layer %d: its colours are on (%d, %d)\n", l + 1, a, b);
        }
        put_ptr(&o[l], at[l], strip_info[k]);
    }
}

/* a pane of the backdrop: hidden, and shown again only if it was this that hid it */
static void backdrop(u64 p, u64 *hid, int show) {
    if (!show && (ld8(p + 0x58) & 1)) { st8(p + 0x58, ld8(p + 0x58) & ~1); *hid = p; }
    else if (show && *hid == p) { st8(p + 0x58, ld8(p + 0x58) | 0x11); *hid = 0; }
}
static void css_root(u64 root, u64 btns, float g) {
    static SelBox to[ICONS];
    int n = nicons;
    u64 icon[ICONS] = {0}, back[ICONS] = {0}, frame = find(root, "mask_root", 0), in = frame ? find(frame, "masking", 0) : 0;
    EACH_CHILD(btns, k) {
        int i = numbered(k, "set_parts_chr_s_");
        if (i < 0 || i >= ICONS) continue;
        icon[i] = k;
        u64 hit = i < n ? find(k, "hit", 1) : 0;   /* (its size: the pane the game measures, which nothing here writes) */
        if (hit) { base[i].w = ldf(hit + 0x50); base[i].h = ldf(hit + 0x54); }
    }
    if (in) EACH_CHILD(in, k) { int i = numbered(k, "set_parts_chr_bg_s_"); if (i >= 0 && i < ICONS) back[i] = k; }
    int m = arrange(CSS, n, (SelArea){0, 169, span_of(CSS) - 52, 574}, to);
    for (int i = 0; i < n; i++) {
        if (icon[i] && base[i].w > 1 && base[i].h > 1) {
            float w0 = base[i].w, h0 = base[i].h, s = m ? fminf(to[i].w / w0, to[i].h / h0) : 1;
            u64 rep = find(icon[i], "set_rep_chara", 5);
            int longer = m && (to[i].w / s - w0 > 0.5f || to[i].h / s - h0 > 0.5f);
            if (rep != reps[i]) { if (full[i].state == 2) full[i].state = 0; icon_own[i].full = 0; }   /* (another pane: nothing on it yet) */
            reps[i] = rep;
            if (rep) full_do(rep, &icon_own[i], i, full_box(i, m ? &to[i] : NULL, w0, h0), w0, h0);
            rep_full = icon_own[i].full;
            icon_put(PARTS, icon[i], &icon_own[i], w0, h0, m ? &to[i] : NULL);
            rep_full = 0;
            shape_[i].w = longer ? to[i].w / s : 0;
            shape_[i].h = longer ? to[i].h / s : 0;
            lines_do(icon[i], &icon_own[i], i);
        }
        if (back[i]) {
            IconOwn *o = &icon_own[i];
            u64 p = back[i];
            float x = own(&o->bx, p + 0x30), y = own(&o->by, p + 0x34), w = own(&o->bw, p + 0x50), h = own(&o->bh, p + 0x54);
            if (m) { x = to[i].x; y = to[i].y; w = to[i].w; h = to[i].h; }
            int c = put(&o->bx, p + 0x30, x);
            c |= put(&o->by, p + 0x34, y);
            c |= put(&o->bw, p + 0x50, w);
            c |= put(&o->bh, p + 0x54, h);
            if (c) moved(p);
        }
    }
    memcpy(at_[CSS], to, sizeof *to * (size_t)(m > 0 ? m : 0));
    placed = m;
    /* the black, the clip of the streaks and the bands: as wide as the picture. The backdrop seen through the icons is drawn
     * out whole, what cuts it (masking) kept as it was in it: the icons' windows onto it stand where the icons do */
    static Wide W[] = {{"bg_mode_base"}, {"black_base_com"}, {"black_base_def"}, {"black_base_vip"}, {"mask"}, {"bg_mask01"}, {"ready_bg"}};
    static Own fx, ix, vx;
    static u64 hid[8];
    for (int i = 0; i < (int)(sizeof W / sizeof *W); i++) {
        u64 p = find(root, W[i].name, 0);
        if (!p) continue;
        widen(p, &W[i], g);
        if (i >= 1 && i <= 3) {   /* (the black) */
            backdrop(p, &hid[i], sel_cfgs[CSS].black);
        }
        if (i == 3) { u64 q = find(p, "black_base_vip_00", 0); if (q && put(&vx, q + 0x50, own(&vx, q + 0x50) * g)) moved(q); }
    }
    if (frame && in) {
        if (put(&fx, frame + 0x48, own(&fx, frame + 0x48) * g)) moved(frame);
        if (put(&ix, in + 0x48, own(&ix, in + 0x48) / g)) moved(in);
    }
    streaks(find(root, "mask", 0), 0);
    if (frame && look_take()) { effect(frame); look_give(); }
}

/* the stage select: its icons over the room the wider picture gives at the right, the stage's picture at the left in the
 * middle of its side */
static struct { float x0, x1, y0, y1; } stage_box[STAGES];   /* the game's own boxes */
static u64 pics[STAGES];          /* (their pictures' panes, as last laid out) */
static volatile int pics_known;
/* An icon's button is drawn smaller while its "Decide" runs (the layout's own: 1, 0.85, 1 within four frames), and has been
 * seen left so, black round it (2026-12-24: 26 of 119, each 0.85 or on its way). With "sharp" its
 * panes, from the picture up to the icon, are as big as they stand at rest, whatever makes them smaller. */
static void stand_whole(u64 icon) {
    u64 q = find(icon, "set_rep_stage", 6);
    for (int d = 0; d < 10 && guest(q) && q != icon; d++, q = ld64(q + 0x18)) {
        float x = ldf(q + 0x48), y = ldf(q + 0x4c);
        if (!(x > 0.3f && x < 0.999f) && !(y > 0.3f && y < 0.999f)) continue;
        static int said;
        if (said < 6) {
            char nm[25] = {0};
            for (int i = 0; i < 24; i++) nm[i] = (char)ld8(q + 0xb0 + (u64)i);
            said++;
            fprintf(stderr, "[select] a stage's icon was drawn at %g of its size (%s): held whole\n", x, nm);
        }
        if (x > 0.3f && x < 1) stf(q + 0x48, 1);
        if (y > 0.3f && y < 1) stf(q + 0x4c, 1);
        moved(q);
    }
}
static void sss_root(u64 root, u64 btns, float g) {
    static SelBox to[STAGES];
    float extra = 960 * (g - 1);
    int n = n_[SSS], m = 0;
    u64 icon[STAGES] = {0};
    int shown = 0;
    EACH_CHILD(btns, k) {
        int i = numbered(k, "set_parts_n_stage_");
        if (i < 0 || i >= STAGES) continue;
        icon[i] = k;
        if (ld8(k + 0x58) & 1) shown = i + 1 > shown ? i + 1 : shown;
    }
    if (n > 0 && icon[0]) {
        u64 hit = find(icon[0], "hit", 5);
        base_[SSS][0].w = hit ? ldf(hit + 0x50) : 0;
        base_[SSS][0].h = hit ? ldf(hit + 0x54) : 0;
        static int said;
        if (!said++) fprintf(stderr, "[select] the stage select's icons: %d shown, %g x %g%s\n", shown, base_[SSS][0].w, base_[SSS][0].h, hit ? "" : " (no \"hit\" pane: left as the game has it)");
    }
    float w0 = base_[SSS][0].w, h0 = base_[SSS][0].h;
    if (n > 0 && n == shown && w0 > 1 && h0 > 1) {
        float l = 1e9f, r = -1e9f, b = 1e9f, t = -1e9f, more = (span_of(SSS) - 1920) / 2;
        for (int i = 0; i < n; i++) {
            base_[SSS][i].w = w0; base_[SSS][i].h = h0;
            l = fminf(l, stage_box[i].x0); r = fmaxf(r, stage_box[i].x1);
            b = fminf(b, stage_box[i].y0); t = fmaxf(t, stage_box[i].y1);
        }
        /* (few stages: the game has them in a smaller part of the black; ours may use what 119 do) */
        if (l > -294) l = -294;
        if (r < 938) r = 938;
        if (b > -516) b = -516;
        if (t < 437) t = 437;
        r += more;
        m = arrange(SSS, n, (SelArea){(l + r) / 2, (b + t) / 2, r - l, t - b}, to);
        whole = sel_cfgs[SSS].sharp;
        for (int i = 0; i < n; i++) if (icon[i]) {
            icon_put(STAGE_PARTS, icon[i], &stage_own[i], w0, h0, m ? &to[i] : NULL);
            if (whole) stand_whole(icon[i]);
        }
        whole = 0;
    }
    memcpy(at_[SSS], to, sizeof *to * (size_t)(m > 0 ? m : 0));
    placed_[SSS] = m;
    if (n > 0 && !pics_known) {
        for (int i = 0; i < n; i++) pics[i] = icon[i] ? find(icon[i], "set_rep_stage", 6) : 0;
        pics_known = 1;
    }
    static Wide W[] = {{"bg_mode_base_color"}, {"black_base_com"}, {"black_base_def"}, {"mask_00"}, {"bg_mask_t"}};
    static u64 hid[3];
    u64 bg = find(root, "bg", 2), pre = find(root, "anim_L_00", 1);
    static Own px[2];
    for (int i = 0; bg && i < (int)(sizeof W / sizeof *W); i++) {   /* (they end at the screen's right: that end goes on) */
        u64 p = find(bg, W[i].name, 0);
        if (!p) continue;
        int c = put(&W[i].w, p + 0x50, own(&W[i].w, p + 0x50) + extra);
        c |= put(&W[i].x, p + 0x30, own(&W[i].x, p + 0x30) + extra / 2);
        if (c) moved(p);
        if (i < 3) backdrop(p, &hid[i], sel_cfgs[SSS].black);   /* (the colour round the black goes with it) */
    }
    if (pre) EACH_CHILD(pre, k) {
        int i = name_is(k, "preview_stage") ? 0 : name_is(k, "arrows") ? 1 : -1;
        if (i >= 0 && put(&px[i], k + 0x30, own(&px[i], k + 0x30) - extra / 2)) moved(k);
    }
    if (bg) streaks(find(bg, "mask_00", 0), SSS);
}

/* ---- the stages' pictures: the preview's big one on an icon bigger than the game's ------------ */
/* What a picture's place in its pane is (main+0x549e0): the texture as big as it is (its flags' bit 1: as the pane is, bit 0:
 * as the screen), times the scale beside it, its middle at the pane's. So the scale with which it covers the pane, its shape
 * kept, is written there. Done only if the game's own small one, by the same reading, is as big as its pane. */
#define FN(x) (0x7100000000ull + (x))
static u64 call(Cpu *c, u64 fn, u64 a, u64 b, u64 d) {   /* (on this thread's context, put back after) */
    Cpu was = *c;
    c->sp = (c->sp - 0x100) & ~15ull;
    c->x[0] = a; c->x[1] = b; c->x[2] = d;
    rt_call(c, fn);
    u64 r = c->x[0];
    *c = was;
    return r;
}
static int tex_in(u64 tex) {   /* (as the game asks before it shows one: main+0x379e580) */
    u64 p, q;
    if (!guest(tex) || !guest(p = ld64(tex + 8))) return 0;
    return ld64(p + 0x18) == 0 && ld32(p) == 0xffffff && (!(q = ld64(p + 0x60)) || (guest(q) && ld32(q + 0x18) == 3));
}
static int tex_ready(u64 ref, u64 *tex) {
    u64 p;
    if (!guest(ref) && !(ref >= 0x7100000000ull && ref < 0x7110000000ull)) return 0;
    return guest(p = ld64(ref + 8)) && tex_in(*tex = ld64(p));
}
/* the picture's scale block, its texture's size, and the size its scale is times of; 0 if it is not as read */
static u64 pic_scale(Cpu *c, u64 pane, float *tw, float *th, float *bw, float *bh) {
    u64 m = ld64(pane + 0xd8), v, t, vt;
    if (!guest(m) || !guest(v = ld64(m + 0x18))) return 0;
    u32 f = ld32(m + 0x10), k = ld32(m + 0x14);
    if (!(k & 3) || !(k & 0x6000) || !(k >> 4 & 3)) return 0;
    u8 gen = ld8(v + (f & 3) * 0x10 + (f >> 2 & 3) * 0x14 + 1);
    u64 b = v + ((f >> 4 & 0x1c) + (f >> 8 & 0xc) + (f >> 2 & 3) * 0x14 + (f >> 12 & 1) * 0xc) + (((f & 3) * 0x10 + (f & 0x30)) | (f >> 6 & 8));
    if (gen < 3 || gen > 6 || !(t = ld64(v + 8)) || !guest(t) || (vt = ld64(t)) < FN(0) || vt >= FN(0x10000000)) return 0;
    if (ld8(b + 0x10) & 1) return 0;
    u64 out = (c->sp - 0x40) & ~15ull;
    Cpu was = *c;
    st32(out, 0);
    c->sp = out - 0x100;
    c->x[0] = t; c->x[8] = out;
    rt_call(c, ld64(vt + 0x20));
    *c = was;
    u32 wh = ld32(out);
    *tw = *bw = (float)(wh & 0xffff); *th = *bh = (float)(wh >> 16);
    if (ld8(b + 0x10) & 2) { *bw = fmaxf(ldf(pane + 0x50), 1); *bh = fmaxf(ldf(pane + 0x54), 1); }
    return *tw >= 8 && *th >= 8 ? b : 0;
}
/* A picture asked for is read by the game's loading threads, and that is all: made a texture it is only when something asks how
 * far it is, main+0x37a3510 (x0 what the texture's +8 is) - each call takes it a step on: a worker unpacks it (its +0x18
 * while it does), then it goes to the graphics card (+0x60 -> +0x18 3 when there). The stage select asks only for the
 * stages shown in its preview: the others' big ones lay there, read, until each had been hovered once (2026-12-24: "a whole minute"). So the icons ask for theirs. Returns whether it is under way; start 0: only if it is. */
static int tex_step(Cpu *c, u64 ref, int start) {
    u64 p, tex, o, up;
    if (!guest(ref) || !guest(p = ld64(ref + 8)) || !guest(tex = ld64(p)) || !guest(o = ld64(tex + 8))) return 0;
    #define UNDER_WAY() (ld64(o + 0x18) != 0 || (guest(up = ld64(o + 0x60)) && ld32(up + 0x18) != 3))
    if (!UNDER_WAY() && !start) return 0;
    call(c, FN(0x37a3510), o, 0, 0);
    return UNDER_WAY();
    #undef UNDER_WAY
}
static u8 big[STAGES];            /* (the big one is on it) */
static int pics_ok;               /* (1: the small one is as read; -1: not, nothing touched) */
void sel_sss_pictures(Cpu *c, u64 scene) {
    static struct { Own sx, sy; } so[STAGES];
    static u64 set[STAGES];       /* (the texture put on it) */
    static u64 since, seen_scene; /* (how long the big ones took: said once a visit) */
    static int told;
    int n = n_[SSS], left = 12;   /* (so many a frame) */
    int busy = 0, waits = 0, has = 0;   /* (being made; still to come; on their icons) */
    if (!on() || !guest(scene) || !is_up(SSS)) return;
    if (scene != seen_scene || !pics_known) { seen_scene = scene; since = 0; told = 0; }
    if (!pics_known || pics_ok < 0) { if (!pics_known) { memset(big, 0, sizeof big); memset(set, 0, sizeof set); } return; }
    float w0 = base_[SSS][0].w, h0 = base_[SSS][0].h, tw, th, bw, bh;
    for (int i = 0; i < n && left > 0; i++) {
        u64 p = pics[i], ref, tex, b;
        if (!guest(p) || !name_is(p, "set_rep_stage")) continue;
        SelBox z = placed_[SSS] == n ? at_[SSS][i] : (SelBox){0, 0, w0, h0};
        int want = sel_cfgs[SSS].sharp || z.w > w0 * 1.02f || z.h > h0 * 1.02f;
        if (!want && !big[i] && !set[i]) continue;
        if (!pics_ok) {
            u64 parent = ld64(p + 0x18);
            if (guest(parent) && !ld8(parent + 0x59)) continue;   /* (a random's: it shows no picture) */
            float pw = 108, ph = 82;
            b = pic_scale(c, p, &tw, &th, &bw, &bh);
            pics_ok = b && fabsf(bw * ldf(b + 8) - pw) < pw * 0.2f && fabsf(bh * ldf(b + 0xc) - ph) < ph * 0.2f ? 1 : -1;
            fprintf(stderr, "[select] the stages' small pictures: %g x %g, scale %g %g, flags %02x%s\n", b ? tw : 0, b ? th : 0, b ? ldf(b + 8) : 0, b ? ldf(b + 0xc) : 0,
                    b ? ld8(b + 0x10) : 0, pics_ok > 0 ? "" : " - not as read: the icons keep them as they are");
            if (pics_ok < 0) return;
        }
        if (want != big[i]) {
            u64 mgr = want ? scene + 0x50 : ld64(scene + 0x48);
            if (!guest(mgr) || !guest(ld64(mgr))) continue;
            ref = call(c, FN(0x323f4a0), mgr, ids_[SSS][i], want ? 14 : 13);
            if (!tex_ready(ref, &tex)) {
                u64 q;
                if (guest(ref) && guest(q = ld64(ref + 8)) && guest(ld64(q))) { waits += want; busy += tex_step(c, ref, busy < 16); }
            }
            if (tex_ready(ref, &tex)) {
                u64 a = (c->sp - 0x40) & ~15ull;   /* (what the game keeps of a pane by its name: main+0x3776910) */
                Cpu was = *c;
                c->sp = a;
                st64(a, p);
                st64(a + 8, 0); st64(a + 16, 0); st64(a + 24, 0);
                u64 pic = call(c, FN(0x3772ed0), p, 0, 0);
                st64(a + 8, pic);
                if (pic) { call(c, FN(0x3778b80), a, ref, 0); call(c, FN(0x37799d0), a, 0, 0); }
                *c = was;
                if (pic && ld64(pic + 0x130) == tex) {
                    big[i] = (u8)want;
                    set[i] = tex;
                    left--;
                    static int said;
                    if (want && !said++) fprintf(stderr, "[select] the stages' big pictures on their icons\n");
                }
            }
        }
        /* it covers its pane, its shape kept */
        b = pic_scale(c, p, &tw, &th, &bw, &bh);
        if (!b) continue;
        float ow = own(&so[i].sx, b + 8), oh = own(&so[i].sy, b + 0xc), pw = ldf(p + 0x50), ph = ldf(p + 0x54);
        if (!big[i] && pw < 109 && ph < 83) { put(&so[i].sx, b + 8, ow); put(&so[i].sy, b + 0xc, oh); if (!want) set[i] = 0; continue; }
        float s = fmaxf(pw / tw, ph / th);
        put(&so[i].sx, b + 8, s * tw / bw);
        put(&so[i].sy, b + 0xc, s * th / bh);
        if (!set[i]) set[i] = 1;
    }
    for (int i = 0; i < n; i++) has += big[i];
    if ((waits || has) && !since) since = rt_now_ns();
    if (since && !waits && left > 0 && has && !told) {
        told = 1;
        fprintf(stderr, "[select] %d stages have their big picture, %.1f s after the first was asked for\n", has, (double)(rt_now_ns() - since) / 1e9);
    }
}

/* ---- the character select's, with the game's functions at hand ------------------------------ */
/* Which layout file is the character select's: seen as the game asks it for its textures by name (main+0x42610: x0 the file,
 * x1 the graphics device, x2 the name; what it has given already it keeps, +0x98 a list of {.., name at +0x10, +0x90 it},
 * +0x108 another; its neighbour main+0x42550 is the same for fonts). */
static struct { u64 file, dev; } from_;
static volatile int from_new, asking;     /* (asked for since the screen last ran; it is this file asking) */
static GuestFn *tex_orig_fn;
static void tex_asked(Cpu *c) {
    u64 file = c->x[0], dev = c->x[1], name = c->x[2];
    int is = 1;
    for (int i = 0; i < 24 && is; i++) is = ld8(name + (u64)i) == (u8)"chara_select_btn0_00_lt_"[i];   /* (the icons' lines: no other layout's) */
    tex_orig_fn(c);
    if (is && c->x[0] && !asking) { from_.file = file; from_.dev = dev; from_new = 1; }   /* (the layout being made) */
}
void sel_install(void) {
    if (!on()) return;
    u64 r = rt_hook_function(FN(0x42610), rt_native(tex_asked, "character select: its layout's textures"));
    if (r) tex_orig_fn = rt_lookup(r);
    else fprintf(stderr, "[select] the layouts' textures: NOT hooked\n");
}
static int file_has(u64 file, u64 info) {   /* (it is the file this came from, and still there) */
    if (!guest(file)) return 0;
    for (int l = 0; l < 2; l++) {
        u64 end = file + (l ? 0x108 : 0x98), n = ld64(end + 8);
        for (int i = 0; i < 400 && n != end && guest(n); i++, n = ld64(n + 8)) if (ld64(n + 0x90) == info) return 1;
    }
    return 0;
}
static void note(const char *what, int more) {   /* (what did not go as read: each once, the first few) */
    static const char *said[16];
    for (int i = 0; i < 16; i++) {
        if (said[i] == what) return;
        if (!said[i]) { said[i] = what; fprintf(stderr, "[select] %s (%#x)\n", what, (unsigned)more); return; }
    }
}
static u64 file_tex(Cpu *c, const char *name) {
    u64 at = (c->sp - 0x80) & ~15ull;
    Cpu was = *c;
    for (int i = 0; ; i++) { st8(at + (u64)i, (u8)name[i]); if (!name[i]) break; }
    c->sp = at - 0x40;
    c->x[0] = from_.file; c->x[1] = from_.dev; c->x[2] = at;
    asking = 1;
    rt_call(c, FN(0x42610));
    asking = 0;
    u64 r = c->x[0];
    *c = was;
    return r;
}
static int look_waits;
static u64 look_file;                     /* (the file the pictures below are of; 0: ask again) */
static void share_give(Cpu *c, u64 k) {   /* (our share of a picture: main+0x3778b80's own way of giving one up) */
    if (!guest(k) || __atomic_fetch_sub(P(i64, k + 8), 1, __ATOMIC_ACQ_REL) != 0) return;
    call(c, ld64(ld64(k) + 0x10), k, 0, 0);   /* (the picture itself; its count's few bytes stay) */
}
static void full_let_go(Cpu *c, int i) {
    u64 k = full[i].count;
    full[i].tex = full[i].count = 0;
    share_give(c, k);
}
static u64 owed[ICONS];                   /* (shares of the last visit's pictures never put on: given up at the next look) */
static void look_new(void) {              /* (the screen come up, before anything of it runs: nothing of the last one's holds) */
    while (!look_take()) ;
    for (int i = 0, k = 0; i < ICONS; i++) if (full[i].count) { while (k < ICONS && owed[k]) k++; if (k < ICONS) owed[k] = full[i].count; }
    edit_visit++;
    memset(strip_own, 0, sizeof strip_own);
    memset(strips_drawn, 0, sizeof strips_drawn);
    strips_mine = strips_ever;
    memset(full, 0, sizeof full);
    memset(full_own, 0, sizeof full_own);
    memset(lines, 0, sizeof lines);
    memset(line_info, 0, sizeof line_info);
    memset(strip_info, 0, sizeof strip_info);
    memset(reps, 0, sizeof reps);
    memset(shape_, 0, sizeof shape_);
    for (int i = 0; i < ICONS; i++) { icon_own[i].lined = icon_own[i].full = 0; memset(icon_own[i].line, 0, sizeof icon_own[i].line); }
    line_base = -1;
    strips_ok = 0;
    look_waits = 0;
    look_file = 0;
    look_give();
}
static const char *fighter_name(int i);
static void lines_look(Cpu *c) {
    int n = nicons, cur = line_base, want = 0;
    if (cur < 0 || cur > 8) return;
    Tex t, f;
    for (int i = 0; i < n; i++) want |= shape_[i].w > 0;
    for (int k = 0; k < L_KINDS && !lines[cur].ready; k++) {   /* (the size in use: as the game has it, if it was drawn over when another was) */
        char nm[48];
        snprintf(nm, sizeof nm, LINE_TEX[k], cur);
        if ((line_info[k][cur] = file_tex(c, nm)) && tex_info(line_info[k][cur], &t)) tex_restore(&t);
    }
    lines[cur].ready = 1;
    lines[cur].w = -1;
    if (!want) return;
    for (int i = 0, made = 0; i < n && made < 2; i++) {   /* (two a frame) */
        float w = shape_[i].w, h = shape_[i].h;
        int k = w > 0 ? line_slot(w, h) : 0, free_ = -1;
        if (w <= 0 || k >= 0) continue;
        for (k = 0; k < L_SIZES && free_ < 0; k++) {   /* (the biggest that no icon has) */
            int used = k == cur || (lines[k].ready && lines[k].w < 0);
            for (int j = 0; j < n && !used && lines[k].ready; j++) used = shape_[j].w > 0 && fabsf(lines[k].w - shape_[j].w) < 0.25f && fabsf(lines[k].h - shape_[j].h) < 0.25f;
            if (!used) free_ = k;
        }
        if (free_ < 0) return;
        int ok = 1;
        for (k = 0; k < L_KINDS; k++) {
            char nm[48];
            u64 its;
            snprintf(nm, sizeof nm, LINE_TEX[k], cur);
            its = file_tex(c, nm);
            snprintf(nm, sizeof nm, LINE_TEX[k], free_);
            if (!line_info[k][free_]) line_info[k][free_] = file_tex(c, nm);
            ok &= tex_info(its, &f) && tex_info(line_info[k][free_], &t) && frame_make(&f, &t, base[i].w, base[i].h, w, h, k == L_OUT);
        }
        lines[free_].w = ok ? w : -1; lines[free_].h = h; lines[free_].ready = 1;
        made++;
        static int said;
        if (!said++) fprintf(stderr, "[select] a longer icon's lines drawn for %g x %g%s\n", w, h, ok ? "" : " - NOT: its pictures are not as read");
    }
}
static int picture_set(Cpu *c, u64 p, u64 ref, u64 tex) {   /* (as the game puts one on: what it keeps of a pane by its name, main+0x3776910) */
    u64 a = (c->sp - 0x40) & ~15ull;
    Cpu was = *c;
    c->sp = a;
    st64(a, p); st64(a + 8, 0); st64(a + 16, 0); st64(a + 24, 0);
    u64 pic = call(c, FN(0x3772ed0), p, 0, 0);
    st64(a + 8, pic);
    if (pic) { call(c, FN(0x3778b80), a, ref, 0); call(c, FN(0x37799d0), a, 0, 0); }
    *c = was;
    return pic && ld64(pic + 0x130) == tex;
}
static u64 fighter_ref(Cpu *c, u64 keeper, u64 id, u32 kind) {   /* (a fighter's picture: main+0x323f330, the first costume's) */
    Cpu was = *c;
    c->sp = (c->sp - 0x100) & ~15ull;
    c->x[0] = keeper; c->x[1] = id; c->x[2] = 0; c->x[3] = kind;
    rt_call(c, FN(0x323f330));
    u64 r = c->x[0];
    *c = was;
    return r;
}
static void full_ask(Cpu *c, u64 scene, int i) {   /* (as the game asks for a player's picture there: main+0x1a1bc20) */
    u64 loader = ld64(scene + 0x150), a = (c->sp - 0x40) & ~15ull, id = ids[i];
    Cpu was = *c;
    full[i].state = -1;
    if (!guest(loader) || id >> 56 != 0xc1) { note("no loader for the full renders", (int)(id >> 56)); return; }
    c->sp = a - 0x40;
    u64 hash = call(c, FN(0x3238a70), id, 0, 5);
    if (hash & 0xffffffffffull) {
        st64(a, 0xffffff);
        call(c, FN(0x353da30), a, hash, 0);   /* (is there such a file?) */
        u32 file = ld32(a);
        if (file != 0xffffff) {
            call(c, FN(0x37852a0), a + 0x10, a, 0);   /* (its picture: shared, {it, its count}) */
            full[i].tex = ld64(a + 0x10); full[i].count = ld64(a + 0x18);
            call(c, FN(0x3540b10), ld64(FN(0x5332f20)), file, 0);
            st64(a, hash);
            c->x[0] = loader; c->x[1] = a; c->x[2] = (u64)(i64)(i32)ld32(loader + 0x70); c->x[3] = ld32(loader + 0x68);
            rt_call(c, FN(0x323c4e0));
            full[i].state = 1;
        }
    }
    if (full[i].state < 0) note("no full render for an icon (Random and the like have none)", (int)hash);
    *c = was;
}
static void fulls_look(Cpu *c, u64 scene) {
    int n = nicons;   /* (every icon may have one: 640 x 640 at most, 40 MB for a hundred) */
    for (int i = 0, left = 3; i < n && left > 0; i++) {
        u64 p = reps[i], ref, obj, tex, b;
        float k, tw, th, bw, bh;
        if (!guest(p) || !name_is(p, "set_rep_chara") || base[i].w < 1) continue;
        const SelBox *z = placed == n ? &at_[CSS][i] : placed == 0 ? full_box(i, NULL, base[i].w, base[i].h) : NULL;
        int want = z && full[i].state >= 0 && full_fits(i, z, base[i].w, base[i].h, &k);
        if (want && !full[i].state) {
            left--;
            full_ask(c, scene, i);
            continue;
        }
        if (full[i].state == 2) {
            u64 at = first_tex(p, 0);
            if (at && ld64(at) != full[i].set) full[i].state = 0;   /* (the game put its own on again) */
            else if (!want && !icon_own[i].full) {
                ref = fighter_ref(c, ld64(scene + 0x148), ids[i], 7);
                if (tex_ready(ref, &tex) && picture_set(c, p, ref, tex)) full[i].state = 0;
            }
            continue;
        }
        if (!want || full[i].state != 1) continue;
        if (!guest(full[i].tex) || !guest(obj = ld64(full[i].tex + 8))) { full[i].state = -1; continue; }
        call(c, FN(0x37a3510), obj, 0, 0);   /* (as the game does before it looks whether one is in) */
        ref = (c->sp - 0x100) & ~15ull;      /* (what the game's functions take: +8 -> {it, its count}) */
        st64(ref + 8, ref + 0x10); st64(ref + 0x10, full[i].tex); st64(ref + 0x18, full[i].count);
        if (!tex_in(tex = full[i].tex)) {   /* (the reference is on the stack: only its picture is looked at) */
            if (++full[i].waited == 600) note("a full render does not come in", (int)ld32(obj));
            continue;
        }
        if (!full[i].known) {   /* (the texture's size, and where in it the fighter is) */
            Tex t;
            if (!tex_info(obj + 0x38, &t)) { full_let_go(c, i); full[i].state = -1; note("a full render's picture is not as read", 0); continue; }
            full[i].tw = (float)t.w; full[i].th = (float)t.h;
            static struct { u64 id; u32 w, h; float u[4]; } seen[ICONS];   /* (looked through once, not at each visit) */
            if (seen[i].id == ids[i] && seen[i].w == t.w && seen[i].h == t.h) memcpy(full[i].u, seen[i].u, sizeof full[i].u);
            else {
                if (!tex_bounds(&t, full[i].u)) { full[i].u[0] = full[i].u[2] = 0; full[i].u[1] = full[i].u[3] = 1; }
                seen[i].id = ids[i]; seen[i].w = t.w; seen[i].h = t.h;
                memcpy(seen[i].u, full[i].u, sizeof full[i].u);
            }
            full[i].known = 1;
            static int said;
            if (said++ < 4) fprintf(stderr, "[select] a full render for %s: %u x %u, the fighter %.2f to %.2f across, %.2f to %.2f down\n", fighter_name(i), t.w, t.h, full[i].u[0], full[i].u[1], full[i].u[2], full[i].u[3]);
            if (!full_fits(i, z, base[i].w, base[i].h, &k)) continue;
        }
        int put_on;
        {
            Cpu was = *c;
            c->sp = ref - 0x40;   /* (below what it is given) */
            put_on = picture_set(c, p, ref, tex);
            *c = was;
        }
        full_let_go(c, i);        /* (the pane has its own share now) */
        if (!put_on) { full[i].state = -1; note("a full render would not go on its icon", 0); continue; }
        left--;
        b = pic_scale(c, p, &tw, &th, &bw, &bh);
        full[i].set = ld64(first_tex(p, 0));
        if (!b || bw != tw || bh != th) {   /* (not laid by its own size: the small one again) */
            ref = fighter_ref(c, ld64(scene + 0x148), ids[i], 7);
            if (tex_ready(ref, &tex)) picture_set(c, p, ref, tex);
            full[i].state = -1;
            note("a full render is not laid out as read", (int)bw);
            continue;
        }
        full[i].scale = b - ld64(ld64(p + 0xd8) + 0x18);   /* (in what the material holds) */
        full[i].state = 2;
    }
}
void sel_css_look(Cpu *c, u64 scene) {
    if (!on() || !guest(scene) || !is_up(CSS)) return;
    for (int i = 0; i < ICONS; i++) if (owed[i]) { share_give(c, owed[i]); owed[i] = 0; }
    fulls_look(c, scene);
    if (!look_file) {   /* (the layout file: is it the one its own pictures come from?) */
        u64 at = guest(reps[0]) && guest(ld64(reps[0] + 0x18)) ? find(ld64(reps[0] + 0x18), "line_2", 0) : 0;
        if (at && (at = first_tex(at, 0)) && from_.file && (file_has(from_.file, ld64(at)) || (icon_own[0].line[0].at == at && file_has(from_.file, icon_own[0].line[0].orig)))) look_file = from_.file;
        else {
            if (++look_waits == 300) note(from_.file ? "the icons' lines come from another layout file" : "the layout's textures were not seen", at != 0);
            return;
        }
    }
    while (!look_take()) ;
    lines_look(c);
    look_give();
    int any = strips_ever;
    for (int i = 0; i < 6; i++) any |= sel_cfgs[CSS].fx[i] >= 0;
    if (any && !strips_ok) {
        int ok = 1;
        for (int k = 0; k < STRIPS; k++) { Tex t; if (!(strip_info[k] = file_tex(c, STRIP_TEX[k])) || !tex_info(strip_info[k], &t)) ok = -1; }
        strips_ok = ok;           /* (last: the layout's side reads the rest once it is set) */
        if (strips_ok < 0) fprintf(stderr, "[select] the effect's colour strips are not in this layout: its colours stay\n");
    }
}

static void load(void);
static int root_do(u64 root, float wide);
static volatile u64 roots[4];   /* (these screens' layouts, for sel_pane) */
int sel_root(u64 root, float wide) {
    int is, k = 0;
    if (!on()) return 0;
    load();
    is = root_do(root, wide);
    while (k < 4 && roots[k] != root) k++;
    if (is && k == 4) { static int at; roots[at++ & 3] = root; }
    if (!is && k < 4) roots[k] = 0;   /* (another layout there now) */
    return is;
}
int sel_on(void) { return on(); }
int sel_pane(u64 pane) {   /* (host.c: the pane is one of these screens') */
    for (u64 q; (q = ld64(pane + 0x18)) != 0;) pane = q;
    return pane == roots[0] || pane == roots[1] || pane == roots[2] || pane == roots[3];
}
static int root_do(u64 root, float wide) {
    u64 b = find(root, "chr_s_btn", 0);
    if (b) {
        wide_ = wide > 1.001f ? wide : 1;
        if (css_at && rt_now_ns() - css_at < SEEN) css_root(root, b, wide_);
        return 1;
    }
    if (find(root, "set_cursor_area", 0) && find(root, "panel", 0)) {   /* (the character select's lower half) */
        static Own bars[2];
        u64 p = find(root, "panel", 0), q;
        float g = wide > 1.001f ? wide : 1;
        if ((q = find(p, "headcount_bg_02", 0)) && put(&bars[0], q + 0x50, own(&bars[0], q + 0x50) * g)) moved(q);
        if ((q = find(p, "headcount_bg_01", 1)) && put(&bars[1], q + 0x50, own(&bars[1], q + 0x50) * g)) moved(q);
        return 1;
    }
    u64 c = find(root, "content", 0);
    if (c && (b = find(c, "stage_normal_btns", 3))) {
        wide_ = wide > 1.001f ? wide : 1;
        sss_root(root, b, wide_);
        return 1;
    }
    return 0;
}

/* ---- the updates --------------------------------------------------------------------------- */
/* hands and tokens let go out to the picture's edges */
static struct { Own lo, hi; } hand_own[8];
static Own pick_own[8][4];
static struct { Own c0, c1, d0, d1; } token_own[2][10];
static void hand_wide(int i, u64 hand, float extra) {
    if (i < 0 || i >= 8 || !guest(hand)) return;
    float lo = own(&hand_own[i].lo, hand + 0x90), hi = own(&hand_own[i].hi, hand + 0x94);
    if (!(lo < hi && lo > -4000 && hi < 4000)) return;
    put(&hand_own[i].lo, hand + 0x90, lo - extra);
    put(&hand_own[i].hi, hand + 0x94, hi + extra);
}
/* Where a hand picks up a token lying there: a box of the hand's (its object o: +0x148 left, +0x14c right, +0x150 bottom, +0x154
 * top; the 16:9 layout's set_medal_area - main+0x1a2f2c8 looks at it for every token but the hand's own, and none is found
 * outside it). As wide as the picture, and as high as the icons where the player has put some above or below it. */
static void pick_wide(int i, u64 o, float extra, float low, float high) {
    if (i < 0 || i >= 8 || !guest(o)) return;
    float v[4];
    for (int k = 0; k < 4; k++) v[k] = own(&pick_own[i][k], o + 0x148 + 4 * (u64)k);
    if (!(v[1] - v[0] > 1 && v[3] - v[2] > 1 && v[0] > -4000 && v[1] < 4000 && v[2] > -4000 && v[3] < 4000)) return;   /* (none: anywhere) */
    put(&pick_own[i][0], o + 0x148, v[0] - extra);
    put(&pick_own[i][1], o + 0x14c, v[1] + extra);
    put(&pick_own[i][2], o + 0x150, fminf(v[2], low));
    put(&pick_own[i][3], o + 0x154, fmaxf(v[3], high));
}
static u64 tokens_wide(u64 mgr, int scr, float extra) {
    if (!guest(mgr)) return 0;
    for (int i = 0; i < 10; i++) {
        u64 t = mgr + (u64)i * TOKEN;
        float a = own(&token_own[scr][i].c0, t + 0xc0), b = own(&token_own[scr][i].c1, t + 0xc4), c = own(&token_own[scr][i].d0, t + 0xd0), d = own(&token_own[scr][i].d1, t + 0xd4);
        if (a < b && a > -4000 && b < 4000) { put(&token_own[scr][i].c0, t + 0xc0, a - extra); put(&token_own[scr][i].c1, t + 0xc4, b + extra); }
        if (c < d && c > -4000 && d < 4000) { put(&token_own[scr][i].d0, t + 0xd0, c - extra); put(&token_own[scr][i].d1, t + 0xd4, d + extra); }
    }
    return mgr;
}
typedef struct { float x0, x1, y0, y1; } Box;
static Box box_of(const SelBox *b) { return (Box){b->x - b->w / 2, b->x + b->w / 2, b->y - b->h / 2, b->y + b->h / 2}; }
/* the tokens lying on icons that moved: along with them */
static void tokens_along(u64 mgr, const Box *was, const Box *is, int n) {
    if (!guest(mgr)) return;
    i32 k = (i32)ld32(mgr + 0xbe0);
    for (i32 i = 0; i < k && i < 10; i++) {
        u64 t = mgr + (u64)i * TOKEN;
        if (ld8(t + 0x11f)) continue;   /* (held) */
        int did = 0;
        for (int q = 0; q < 2; q++) {   /* (where it is, where it goes) */
            u64 at = t + (q ? 0xf0 : 0xe0);
            float x = ldf(at), y = ldf(at + 4);
            for (int j = 0; j < n; j++) {
                const Box *a = &was[j], *b = &is[j];
                if (x < a->x0 || x > a->x1 || y < a->y0 || y > a->y1 || a->x1 - a->x0 < 1 || a->y1 - a->y0 < 1) continue;
                stf(at, b->x0 + (x - a->x0) / (a->x1 - a->x0) * (b->x1 - b->x0));
                stf(at + 4, b->y0 + (y - a->y0) / (a->y1 - a->y0) * (b->y1 - b->y0));
                did |= 1 << q;
                break;
            }
        }
        u64 o = ld64(t + 0x28), p;
        if ((did & 1) && guest(o) && guest(o = ld64(o + 0x18)) && guest(p = ld64(o))) { stf(p + 0x30, ldf(t + 0xe0)); stf(p + 0x34, ldf(t + 0xe4)); moved(p); }
    }
}

static volatile int hands_on, hands_scr;   /* (a bit a player: the hand on the button of that screen) */
static int button_box(int scr, float box[4]);
static Own box_own[ICONS][4], sbox_own[STAGES][4];
void sel_css_update(u64 scene, int after) {
    if (!on() || !guest(scene)) return;
    float extra = 960 * (wide_ - 1);
    u64 grid = ld64(scene + 0xdd0), b, e;
    if (!guest(grid) || !guest(b = ld64(grid)) || (e = ld64(grid + 8)) <= b || (e - b) % 0xb0 || (e - b) / 0xb0 > ICONS) {
        static int said;
        if (!said++) fprintf(stderr, "[select] the character select's grid is not where it was read: the game's own arrangement\n");
        nicons = 0;
        return;
    }
    if ((!css_at || rt_now_ns() - css_at > SEEN) && from_new) look_new();   /* (a hitch alone, no layout made since, is not a new visit) */
    from_new = 0;
    int n = (int)((e - b) / 0xb0);
    for (int i = 0; i < n; i++) ids[i] = ld64(b + (u64)i * 0xb0);
    if (n != nicons || !css_at || rt_now_ns() - css_at > SEEN) placed = 0;   /* (the screen come up, or its grid made again) */
    nicons = n;
    css_at = rt_now_ns();
    static Box was[ICONS], is[ICONS];
    int m = placed, changed = 0;
    float low = 4000, high = -4000;   /* (how far down and up the icons reach) */
    if (m == 0 || m == n)
        for (int i = 0; i < n; i++) {
            u64 at = b + (u64)i * 0xb0 + 0x48;
            Box g;
            float *f = &g.x0;
            was[i] = (Box){ldf(at), ldf(at + 4), ldf(at + 8), ldf(at + 12)};
            for (int k = 0; k < 4; k++) f[k] = own(&box_own[i][k], at + 4 * (u64)k);
            is[i] = m ? box_of(&at_[CSS][i]) : g;
            f = &is[i].x0;
            for (int k = 0; k < 4; k++) changed |= put(&box_own[i][k], at + 4 * (u64)k, f[k]);
            if (m) { low = fminf(low, is[i].y0); high = fmaxf(high, is[i].y1); }
        }
    u64 mgr = tokens_wide(ld64(scene + 0xdf0), 0, extra);
    if (changed) tokens_along(mgr, was, is, n);
    /* the players' hands: as wide, and on the button? */
    u64 hb = ld64(scene + 0x238), he = ld64(scene + 0x240);
    int bits = 0;
    float box[4];
    int have = button_box(CSS, box);
    if (guest(hb) && he >= hb && he - hb <= 16 * 16)
        for (u64 a = hb; a < he; a += 16) {
            u64 o = ld64(a + 8), p;
            if (!guest(o) || !guest(p = ld64(o + 0x20)) || !guest(p = ld64(p + 0x100))) continue;
            i32 who = (i32)ld32(o + 0x28);
            hand_wide((int)((a - hb) / 16), p, extra);
            pick_wide((int)((a - hb) / 16), ld64(o + 0x20), extra, low, high);
            float x = ldf(p + 0x60), y = ldf(p + 0x64);
            if (have && who >= 0 && who < 8 && fabsf(x - box[0]) <= box[2] / 2 + 6 && fabsf(y - box[1]) <= box[3] / 2 + 14) bits |= 1 << who;
        }
    hands_on = bits;
    hands_scr = CSS;
    (void)after;
}
void sel_sss_update(u64 scene, int after) {
    (void)after;
    if (!on() || !guest(scene)) return;
    float extra = 960 * (wide_ - 1);
    u64 b = ld64(scene + 0x168), e = ld64(scene + 0x170);
    int n = guest(b) && e > b && (e - b) % 24 == 0 && (e - b) / 24 <= STAGES ? (int)((e - b) / 24) : 0;
    static Box was[STAGES], is[STAGES];
    static int said;
    static u64 scene_was;
    if (scene != scene_was || !up_at[SSS] || rt_now_ns() - up_at[SSS] > SEEN) { scene_was = scene; pics_known = 0; placed_[SSS] = 0; }   /* (the screen come up: its panes are new ones) */
    int m = placed_[SSS], changed = 0, good = n > 0;
    for (int i = 0; i < n && good; i++) {
        u64 at = b + (u64)i * 24 + 8;
        float g[4];
        for (int k = 0; k < 4; k++) g[k] = own(&sbox_own[i][k], at + 4 * (u64)k);
        ids_[SSS][i] = ld64(at - 8);
        stage_box[i].x0 = g[0]; stage_box[i].x1 = g[1]; stage_box[i].y0 = g[2]; stage_box[i].y1 = g[3];
        good = g[0] > -2000 && g[1] < 2000 && g[1] - g[0] > 20 && g[1] - g[0] < 1000 && g[3] - g[2] > 20 && g[3] - g[2] < 1000;
    }
    if (!said) { said = 1; fprintf(stderr, "[select] the stage select: %d stages%s\n", n, good ? "" : " - not boxes: left as the game has it"); }
    n_[SSS] = good ? n : 0;
    up_at[SSS] = rt_now_ns();
    if (good && (m == 0 || m == n)) {
        for (int i = 0; i < n; i++) {
            u64 at = b + (u64)i * 24 + 8;
            was[i] = (Box){ldf(at), ldf(at + 4), ldf(at + 8), ldf(at + 12)};
            is[i] = m ? box_of(&at_[SSS][i]) : (Box){stage_box[i].x0, stage_box[i].x1, stage_box[i].y0, stage_box[i].y1};
            float *f = &is[i].x0;
            for (int k = 0; k < 4; k++) changed |= put(&sbox_own[i][k], at + 4 * (u64)k, f[k]);
        }
    }
    u64 mgr = tokens_wide(ld64(scene + 0x70), 1, extra), h = ld64(scene + 0x60);
    if (changed) tokens_along(mgr, was, is, n);
    if (guest(h) && guest(h = ld64(h + 0x100))) {
        hand_wide(7, h, extra);
        float box[4], x = ldf(h + 0x60), y = ldf(h + 0x64);   /* (one hand, whoever's turn it is) */
        hands_on = button_box(SSS, box) && fabsf(x - box[0]) <= box[2] / 2 + 6 && fabsf(y - box[1]) <= box[3] / 2 + 14 ? 0xff : 0;
        hands_scr = SSS;
    }
}

/* ---- the button, at the bottom ------------------------------------------------------------- */
static int button_box(int scr, float box[4]) {
    if (!is_up(scr)) return 0;
    if (scr == SSS) {   /* (under the stage's preview, at the left) */
        box[0] = -643 - 480 * (wide_ - 1); box[1] = -440; box[2] = 200; box[3] = 44;
        return 1;
    }
    /* (a wider picture: beside the players' panels; 16:9: between them, at the bottom) */
    box[2] = 190; box[3] = 44;
    box[0] = wide_ > 1.12f ? 960 * wide_ - 120 : 0;
    box[1] = -508;
    return 1;
}
int sel_button_box(float box[4]) { return button_box(is_up(SSS) ? SSS : CSS, box); }
int sel_button_hand(void) { return hands_on != 0 && is_up(hands_scr); }
static volatile int want_open;
int sel_take_open(void) {   /* (and the page is about that screen) */
    int v = want_open;
    want_open = 0;
    if (v) sel_scr = v - 1;
    return v;
}
u64 sel_buttons(u32 player, u64 buttons) {
    static u64 was[8];
    if (player >= 8) return buttons;
    u64 a = buttons & 1;
    if (!is_up(hands_scr) || !(hands_on >> player & 1)) { was[player] = a ? 1 : 0; return buttons; }
    if (a && !was[player]) { want_open = 1 + hands_scr; was[player] = 2; }
    if (!a) was[player] = 0;
    return was[player] == 2 ? buttons & ~1ull : buttons;   /* (this A is the button's, not the game's) */
}

/* ---- the page's side ------------------------------------------------------------------------ */
int sel_icon_box(int i, float box[4]) {
    if (i < 0 || i >= sel_count()) return 0;
    if (placed_[sel_scr]) { const SelBox *b = &at_[sel_scr][i]; box[0] = b->x; box[1] = b->y; box[2] = b->w; box[3] = b->h; }
    else {
        const Own *o = sel_scr == SSS ? sbox_own[i] : box_own[i];
        box[0] = (o[0].orig + o[1].orig) / 2; box[1] = (o[2].orig + o[3].orig) / 2;
        box[2] = o[1].orig - o[0].orig; box[3] = o[3].orig - o[2].orig;
    }
    return 1;
}
int sel_icon_at(float x, float y) {
    float b[4];
    for (int i = 0; i < sel_count(); i++)
        if (sel_icon_box(i, b) && fabsf(x - b[0]) <= b[2] / 2 && fabsf(y - b[1]) <= b[3] / 2) return i;
    return -1;
}
static u32 crc_name(const char *s, u32 *len) {
    u32 c = ~0u, n = 0;
    for (; *s; s++, n++) {
        c ^= (u8)*s;
        for (int k = 0; k < 8; k++) c = c >> 1 ^ (0xEDB88320u & (0u - (c & 1)));
    }
    *len = n;
    return ~c;
}
static const char *stage_name(int i) {
    static const char *const N[][2] = {{"random", "Random"}, {"random_normal", "Random"}, {"random_battle_field", "Random (Battlefield form)"}, {"random_end", "Random (Omega form)"},
        {"battle_field", "Battlefield"}, {"battle_field_l", "Big Battlefield"}, {"battle_field_s", "Small Battlefield"}, {"end", "Final Destination"},
        {"mario_castle64", "Peach's Castle"}, {"dk_jungle", "Kongo Jungle"}, {"zelda_hyrule", "Hyrule Castle"}, {"yoshi_story", "Super Happy Tree"}, {"kirby_pupupu64", "Dream Land"},
        {"poke_yamabuki", "Saffron City"}, {"mario_past64", "Mushroom Kingdom"}, {"mario_castledx", "Princess Peach's Castle"}, {"mario_rainbow", "Rainbow Cruise"},
        {"dk_waterfall", "Kongo Falls"}, {"dk_lodge", "Jungle Japes"}, {"zelda_greatbay", "Great Bay"}, {"zelda_temple", "Temple"}, {"metroid_zebesdx", "Brinstar"},
        {"yoshi_yoster", "Yoshi's Island (Melee)"}, {"yoshi_cartboard", "Yoshi's Story"}, {"kirby_fountain", "Fountain of Dreams"}, {"kirby_greens", "Green Greens"},
        {"fox_corneria", "Corneria"}, {"fox_venom", "Venom"}, {"poke_stadium", "Pokemon Stadium"}, {"mother_onett", "Onett"}, {"mario_uworld", "Mushroom Kingdom II"},
        {"metroid_kraid", "Brinstar Depths"}, {"mother_fourside", "Fourside"}, {"fzero_bigblue", "Big Blue"}, {"mario_dolpic", "Delfino Plaza"}, {"mario_pastx", "Mushroomy Kingdom"},
        {"kart_circuitx", "Figure-8 Circuit"}, {"wario_madein", "WarioWare, Inc."}, {"zelda_oldin", "Bridge of Eldin"}, {"metroid_norfair", "Norfair"}, {"metroid_orpheon", "Frigate Orpheon"},
        {"yoshi_island", "Yoshi's Island"}, {"kirby_halberd", "Halberd"}, {"fox_lylatcruise", "Lylat Cruise"}, {"poke_stadium2", "Pokemon Stadium 2"}, {"fzero_porttown", "Port Town Aero Dive"},
        {"fe_siege", "Castle Siege"}, {"pikmin_planet", "Distant Planet"}, {"animal_village", "Smashville"}, {"mother_newpork", "New Pork City"}, {"ice_top", "Summit"},
        {"icarus_skyworld", "Skyworld"}, {"mg_shadowmoses", "Shadow Moses Island"}, {"luigimansion", "Luigi's Mansion"}, {"zelda_pirates", "Pirate Ship"}, {"poke_tengam", "Spear Pillar"},
        {"75m", "75 m"}, {"mariobros", "Mario Bros."}, {"plankton", "Hanenbow"}, {"sonic_greenhill", "Green Hill Zone"}, {"mario_3dland", "3D Land"}, {"mario_newbros2", "Golden Plains"},
        {"mario_paper", "Paper Mario"}, {"zelda_gerudo", "Gerudo Valley"}, {"zelda_train", "Spirit Train"}, {"kirby_gameboy", "Dream Land GB"}, {"poke_unova", "Unova Pokemon League"},
        {"poke_tower", "Prism Tower"}, {"fzero_mutecity3ds", "Mute City SNES"}, {"mother_magicant", "Magicant"}, {"fe_arena", "Arena Ferox"}, {"icarus_uprising", "Reset Bomb Forest"},
        {"animal_island", "Tortimer Island"}, {"balloonfight", "Balloon Fight"}, {"nintendogs", "Living Room"}, {"streetpass", "Find Mii"}, {"tomodachi", "Tomodachi Life"},
        {"pictochat2", "PictoChat 2"}, {"mario_uworldu", "Mushroom Kingdom U"}, {"mario_galaxy", "Mario Galaxy"}, {"kart_circuitfor", "Mario Circuit"}, {"zelda_skyward", "Skyloft"},
        {"kirby_cave", "The Great Cave Offensive"}, {"poke_kalos", "Kalos Pokemon League"}, {"fe_colloseum", "Coliseum"}, {"flatzonex", "Flat Zone X"}, {"icarus_angeland", "Palutena's Temple"},
        {"wario_gamer", "Gamer"}, {"pikmin_garden", "Garden of Hope"}, {"animal_city", "Town and City"}, {"wiifit", "Wii Fit Studio"}, {"punchoutsb", "Boxing Ring"}, {"xeno_gaur", "Gaur Plain"},
        {"duckhunt", "Duck Hunt"}, {"wreckingcrew", "Wrecking Crew"}, {"pilotwings", "Pilotwings"}, {"wufuisland", "Wuhu Island"}, {"sonic_windyhill", "Windy Hill Zone"},
        {"rock_wily", "Wily Castle"}, {"pac_land", "PAC-LAND"}, {"mario_maker", "Super Mario Maker"}, {"sf_suzaku", "Suzaku Castle"}, {"ff_midgar", "Midgar"}, {"bayo_clock", "Umbra Clock Tower"},
        {"mario_odyssey", "New Donk City Hall"}, {"zelda_tower", "Great Plateau Tower"}, {"spla_parking", "Moray Towers"}, {"dracula_castle", "Dracula's Castle"}, {"jack_mementoes", "Mementos"},
        {"brave_altar", "Yggdrasil's Altar"}, {"buddy_spiral", "Spiral Mountain"}, {"dolly_stadium", "King of Fighters Stadium"}, {"fe_shrine", "Garreg Mach Monastery"},
        {"tantan_spring", "Spring Stadium"}, {"pickel_world", "Minecraft World"}, {"ff_cave", "Northern Cave"}, {"xeno_alst", "Cloud Sea of Alrest"}, {"demon_dojo", "Mishima Dojo"},
        {"trail_castle", "Hollow Bastion"}};
    static char other[24];
    for (u32 k = 0; k < sizeof N / sizeof *N; k++) {
        char id[48];
        u32 len;
        snprintf(id, sizeof id, "ui_stage_%s", N[k][0]);
        u32 c = crc_name(id, &len);
        if (((u64)len << 32 | c) == (ids_[SSS][i] & 0xFFFFFFFFFFull)) return N[k][1];
    }
    snprintf(other, sizeof other, "Stage %d", i + 1);
    return other;
}
static const char *fighter_name(int i) {
    static const char *const N[][2] = {{"mario", "Mario"}, {"donkey", "Donkey Kong"}, {"link", "Link"}, {"samus", "Samus"}, {"samusd", "Dark Samus"}, {"yoshi", "Yoshi"},
        {"kirby", "Kirby"}, {"fox", "Fox"}, {"pikachu", "Pikachu"}, {"luigi", "Luigi"}, {"ness", "Ness"}, {"captain", "Captain Falcon"}, {"purin", "Jigglypuff"}, {"peach", "Peach"},
        {"daisy", "Daisy"}, {"koopa", "Bowser"}, {"ice_climber", "Ice Climbers"}, {"sheik", "Sheik"}, {"zelda", "Zelda"}, {"mariod", "Dr. Mario"}, {"pichu", "Pichu"}, {"falco", "Falco"},
        {"marth", "Marth"}, {"lucina", "Lucina"}, {"younglink", "Young Link"}, {"ganon", "Ganondorf"}, {"mewtwo", "Mewtwo"}, {"roy", "Roy"}, {"chrom", "Chrom"}, {"gamewatch", "Mr. Game & Watch"},
        {"metaknight", "Meta Knight"}, {"pit", "Pit"}, {"pitb", "Dark Pit"}, {"szerosuit", "Zero Suit Samus"}, {"wario", "Wario"}, {"snake", "Snake"}, {"ike", "Ike"}, {"ptrainer", "Pokemon Trainer"},
        {"diddy", "Diddy Kong"}, {"lucas", "Lucas"}, {"sonic", "Sonic"}, {"dedede", "King Dedede"}, {"pikmin", "Olimar"}, {"lucario", "Lucario"}, {"robot", "R.O.B."}, {"toonlink", "Toon Link"},
        {"wolf", "Wolf"}, {"murabito", "Villager"}, {"rockman", "Mega Man"}, {"wiifit", "Wii Fit Trainer"}, {"rosetta", "Rosalina & Luma"}, {"littlemac", "Little Mac"}, {"gekkouga", "Greninja"},
        {"palutena", "Palutena"}, {"pacman", "PAC-MAN"}, {"reflet", "Robin"}, {"shulk", "Shulk"}, {"koopajr", "Bowser Jr."}, {"duckhunt", "Duck Hunt"}, {"ryu", "Ryu"}, {"ken", "Ken"},
        {"cloud", "Cloud"}, {"kamui", "Corrin"}, {"bayonetta", "Bayonetta"}, {"inkling", "Inkling"}, {"ridley", "Ridley"}, {"simon", "Simon"}, {"richter", "Richter"}, {"krool", "King K. Rool"},
        {"shizue", "Isabelle"}, {"gaogaen", "Incineroar"}, {"packun", "Piranha Plant"}, {"jack", "Joker"}, {"brave", "Hero"}, {"buddy", "Banjo & Kazooie"}, {"dolly", "Terry"}, {"master", "Byleth"},
        {"tantan", "Min Min"}, {"pickel", "Steve"}, {"edge", "Sephiroth"}, {"eflame_first", "Pyra / Mythra"}, {"elight_first", "Mythra / Pyra"}, {"eflame_only", "Pyra"}, {"elight_only", "Mythra"},
        {"demon", "Kazuya"}, {"trail", "Sora"}, {"miifighter", "Mii Brawler"}, {"miiswordsman", "Mii Swordfighter"}, {"miigunner", "Mii Gunner"}, {"random", "Random"}};
    static char other[24];
    for (u32 k = 0; k < sizeof N / sizeof *N; k++) {
        char id[40];
        u32 len;
        snprintf(id, sizeof id, "ui_chara_%s", N[k][0]);
        u32 c = crc_name(id, &len);
        if (((u64)len << 32 | c) == (ids[i] & 0xFFFFFFFFFFull)) return N[k][1];
    }
    snprintf(other, sizeof other, "Icon %d", i + 1);
    return other;
}
const char *sel_icon_name(int i) {
    return i < 0 || i >= n_[sel_scr] ? "" : sel_scr == SSS ? stage_name(i) : fighter_name(i);
}
void sel_icon_size(int i, int *w, int *h) {
    const Sized *z = i >= 0 && i < n_[sel_scr] ? size_of(&arr[sel_scr], ids_[sel_scr][i]) : NULL;
    float b[4];
    if (z) { *w = z->w; *h = z->h; }
    else if (sel_mode_now() != SEL_CUSTOM && sel_icon_box(i < 0 ? 0 : i, b)) { *w = (int)(b[2] + 0.5f); *h = (int)(b[3] + 0.5f); }
    else { *w = sel_cfg.w; *h = sel_cfg.h; }
}
static int held(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
static void resize_in(Arr *a, u64 id, int w, int h) {   /* (0, 0: everyone's again) */
    for (int k = 0; k < a->nsized; k++)
        if (a->sized[k].id == id) {
            if (w) { a->sized[k].w = w; a->sized[k].h = h; }
            else { a->sized[k] = a->sized[a->nsized - 1]; a->nsized--; }
            return;
        }
    if (w && a->nsized < STAGES) { a->sized[a->nsized] = (Sized){id, w, h}; a->nsized++; }
}
void sel_icon_resize(int i, int w, int h) {
    if (w || h) { w = held(w, 40, 900); h = held(h, 30, 560); }
    if (i < 0) { if (w) { sel_cfg.w = w; sel_cfg.h = h; } return; }
    if (i < n_[sel_scr]) resize_in(&arr[sel_scr], ids_[sel_scr][i], w, h);
}
static int place_in(const Arr *a, int i) {
    int p = 0;
    for (int k = 0; k < n_[sel_scr]; k++) p += rank_of(a, sel_scr, k) < rank_of(a, sel_scr, i);
    return p;
}
int sel_icon_place(int i) { return i < 0 || i >= n_[sel_scr] ? 0 : place_in(&arr[sel_scr], i); }
static void move_in(Arr *a, int i, int to) {
    int n = n_[sel_scr];
    if (i < 0 || i >= n || n > STAGES) return;
    u64 now[STAGES], id = ids_[sel_scr][i];
    for (int k = 0; k < n; k++) now[place_in(a, k)] = ids_[sel_scr][k];
    to = held(to, 0, n - 1);
    int from = place_in(a, i);
    for (int k = from; k < to; k++) now[k] = now[k + 1];
    for (int k = from; k > to; k--) now[k] = now[k - 1];
    now[to] = id;
    memcpy(a->order, now, sizeof *now * (size_t)n);
    a->norder = n;
}
void sel_icon_move(int i, int to) { move_in(&arr[sel_scr], i, to); }

/* ---- by the mouse: each move of it worked out on a copy, and only what it comes to put in force -------------- */
static float away(const SelBox *b, float x, float y) {   /* (how far outside the icon) */
    return fmaxf(fabsf(x - b->x) - b->w / 2, 0) + fmaxf(fabsf(y - b->y) - b->h / 2, 0);
}
/* icon i, held at (x, y): put in the place of the icon there, if that brings it nearer to the pointer (icons of other sizes
 * move as it goes: without this it could go to and fro under a still hand). 1: moved */
int sel_icon_carry(int i, float x, float y) {
    static Arr try_;
    SelBox b[STAGES];
    int n = n_[sel_scr], to = -1;
    if (i < 0 || i >= n || !arrange_as(&arr[sel_scr], sel_scr, n, room_[sel_scr], b)) return 0;
    float was = away(&b[i], x, y);
    if (was <= 0) return 0;
    for (int k = 0; k < n && to < 0; k++) if (k != i && away(&b[k], x, y) <= 0) to = k;
    if (to < 0) return 0;
    try_ = arr[sel_scr];
    move_in(&try_, i, place_in(&try_, to));
    if (!arrange_as(&try_, sel_scr, n, room_[sel_scr], b) || away(&b[i], x, y) >= was - 0.5f) return 0;
    memcpy(arr[sel_scr].order, try_.order, sizeof try_.order);
    arr[sel_scr].norder = try_.norder;
    return 1;
}
/* icon i, w0 x h0 as it stood when its corner (cx, cy: 1 right or top, -1 left or bottom) was taken; the pointer has gone
 * (dx, dy) since, so that corner is wanted at (x, y). The icons stand in rows held in the middle, so one made wider grows
 * both ways and moves its row, and with the screen full all get smaller together: each size there could be is laid out, and
 * of those that make it grow (or shrink) by at least as much as was pulled and not wildly more, the one is taken whose
 * corner is nearest to the pointer. */
static int stretch_free(int i, int cx, int cy, float x, float y, float w0, float h0, float dx, float dy, int at[2]) {
    static Arr try_;
    SelBox b[STAGES];
    int n = n_[sel_scr];
    if (i < 0 || i >= n || !arrange_as(&arr[sel_scr], sel_scr, n, room_[sel_scr], b)) return 0;
    const Sized *z = size_of(&arr[sel_scr], ids_[sel_scr][i]);
    float pull[2] = {dx * (float)cx, dy * (float)cy};
    static const int LO[2] = {40, 30}, HI[2] = {900, 560};
    at[0] = held(z ? z->w : (int)(b[i].w + 0.5f), LO[0], HI[0]); at[1] = held(z ? z->h : (int)(b[i].h + 0.5f), LO[1], HI[1]);
    try_ = arr[sel_scr];
    for (int turn = 0; turn < 6; turn++) {   /* (across, down, and again: taller can make all smaller, and that moves the side) */
        int d = turn & 1, lo = LO[d], hi = HI[d], step = 14, best = at[d];
        float least = 1e9f;
        if (turn > 1) { lo = held(at[d] - 60, lo, hi); hi = held(at[d] + 60, lo, hi); step = 6; }
        for (int pass = 0; pass < 2; pass++) {
            for (int v = lo; v <= hi; v += step) {
                resize_in(&try_, ids_[sel_scr][i], d ? at[0] : v, d ? v : at[1]);
                arrange_as(&try_, sel_scr, n, room_[sel_scr], b);
                float off = d ? fabsf(b[i].y + (float)cy * b[i].h / 2 - y) : fabsf(b[i].x + (float)cx * b[i].w / 2 - x);
                float grown = d ? b[i].h - h0 : b[i].w - w0, a = fminf(pull[d], pull[d] * 2.6f), z_ = fmaxf(pull[d], pull[d] * 2.6f);
                off += 6 * (fmaxf(a - grown, 0) + fmaxf(grown - z_, 0)) + 0.02f * fabsf(grown - pull[d]);
                if (off < least) { least = off; best = v; }
            }
            lo = held(best - step, LO[d], HI[d]); hi = held(best + step, LO[d], HI[d]); step = 1;
        }
        at[d] = best;
        resize_in(&try_, ids_[sel_scr][i], at[0], at[1]);
    }
    return 1;
}
/* the width with which icon i's row is as wide as the widest of the others (no gap at its ends), or 0 */
static int row_filled(Arr *a, int i, const int at[2]) {
    SelBox b[STAGES];
    int n = n_[sel_scr];
    resize_in(a, ids_[sel_scr][i], at[0], at[1]);
    if (!arrange_as(a, sel_scr, n, room_[sel_scr], b) || b[i].w < 1) return 0;
    float l = 1e9f, r = -1e9f, most = 0;
    for (int k = 0; k < n; k++) if (fabsf(b[k].y - b[i].y) < 0.5f) { l = fminf(l, b[k].x - b[k].w / 2); r = fmaxf(r, b[k].x + b[k].w / 2); }
    for (int k = 0; k < n; k++) {
        if (fabsf(b[k].y - b[i].y) < 0.5f) continue;
        float l2 = 1e9f, r2 = -1e9f;
        for (int j = 0; j < n; j++) if (fabsf(b[j].y - b[k].y) < 0.5f) { l2 = fminf(l2, b[j].x - b[j].w / 2); r2 = fmaxf(r2, b[j].x + b[j].w / 2); }
        most = fmaxf(most, r2 - l2);
    }
    return most > 0 ? (int)floorf((float)at[0] + (most - (r - l)) * (float)at[0] / b[i].w + 0.01f) : 0;
}
int sel_icon_stretch(int i, int cx, int cy, float x, float y, float w0, float h0, float dx, float dy, const int *from) {
    static Arr try_;
    SelBox b[STAGES];
    int at[2], n = n_[sel_scr], held_at = 0;
    if (!stretch_free(i, cx, cy, x, y, w0, h0, dx, dy, at)) return 0;
    if (from) {   /* (within 12 of another icon's width or height, as they stand on the screen, it is that one's, exactly; an axis not pulled is as it was) */
        const Arr *a = &arr[sel_scr];
        const float pull[2] = {fabsf(dx), fabsf(dy)};
        static const int LO[2] = {40, 30}, HI[2] = {900, 560};
        try_ = *a;
        resize_in(&try_, ids_[sel_scr][i], at[0], at[1]);
        arrange_as(&try_, sel_scr, n, room_[sel_scr], b);
        const float s = fmaxf(b[i].w / (float)at[0], 0.05f);   /* (all made smaller together: by this) */
        const int was[2] = {at[0], at[1]};
        for (int d = 0; d < 2; d++) {
            float near_ = 12 / s;
            if (pull[d] < 3) { at[d] = held(from[d], LO[d], HI[d]); continue; }
            for (int k = 0; k < n; k++) {
                if (k == i) continue;
                const Sized *z = size_of(a, ids_[sel_scr][k]);
                int v = d ? (z ? z->h : sel_cfg.h) : (z ? z->w : sel_cfg.w);
                float off = fabsf((float)(v - was[d]));
                if (off < near_) { near_ = off; at[d] = v; held_at |= 1 << d; }
            }
        }
        if (pull[0] >= 3 && !(held_at & 1)) {   /* (else the width that fills its row) */
            int v = row_filled(&try_, i, at);
            if (v >= LO[0] && v <= HI[0] && fabsf((float)(v - was[0])) < 12 / s) { at[0] = v; held_at |= 1; }
        }
    }
    resize_in(&arr[sel_scr], ids_[sel_scr][i], at[0], at[1]);
    return held_at;
}

/* config/character_select.ini and stage_select.ini, beside display.ini */
static const char *const FILES[2] = {"character_select.ini", "stage_select.ini"};
static const char *path(int scr) {
    static char p_[2][1024];
    char *p = p_[scr];
    if (!p[0]) {
        const char *d = display_ini_path(), *a = strrchr(d, '\\'), *b = strrchr(d, '/');
        const char *end = a > b ? a : b;
        snprintf(p, sizeof p_[0], "%.*s%s", end ? (int)(end + 1 - d) : 0, d, FILES[scr]);
    }
    return p;
}
static const char *const MODES[SEL_MODES] = {"auto", "game", "fill", "custom"};
static const char *const ONLINE_MODES[SEL_ONLINE_MODES] = {"legal", "all", "own"};
/* Profiles: arrangements kept under names, each a file beside those two, <screen>_profile_<number>.ini, with the same lines
 * and its name. One may be in use (the number in the screen's own file, "profile"): Save keeps the arrangement there too. */
static int prof_use[2];                                   /* (its number, 0 none) */
static struct { int no; char name[SEL_PROF_NAME]; } prof[2][SEL_PROFS];
static int nprof[2];
static const char *prof_path(int scr, int no) {
    static char p[1100];
    const char *own_ = path(scr);
    int dir = (int)(strlen(own_) - strlen(FILES[scr]));
    snprintf(p, sizeof p, "%.*s%s_profile_%02d.ini", dir, own_, scr == SSS ? "stage" : "character", no);
    return p;
}
static void load_one(int scr);
static void load(void) {
    static int done;
    if (done) return;
    done = 1;
    load_one(CSS);
    load_one(SSS);
}
/* what a file says, over *g and *a; name and use may be NULL. 0: there is no such file */
static int file_read(const char *from, int scr, SelCfg *g, Arr *a, char *name, int *use) {
    FILE *f = fopen(from, "r");
    if (!f) return 0;
    char line[256];
    while (fgets(line, sizeof line, f)) {
        char key[32], v[64];
        unsigned long long id;
        int w, h;
        if (line[0] == ';' || sscanf(line, " %31[a-z_0-9] = %63s", key, v) != 2) continue;
        if (!strcmp(key, "layout")) { for (int i = 0; i < SEL_MODES; i++) if (!strcmp(v, MODES[i])) g->mode = i; }
        else if (!strcmp(key, "name") && name) {   /* (it may have spaces) */
            const char *n = strchr(line, '=') + 1;
            while (*n == ' ') n++;
            snprintf(name, SEL_PROF_NAME, "%.*s", (int)strcspn(n, "\r\n"), n);
        }
        else if (!strcmp(key, "profile") && use) *use = held(atoi(v), 0, SEL_PROFS);
        else if (!strcmp(key, "reach")) g->span = held(atoi(v), 0, 2);
        else if (!strcmp(key, "per_row")) g->per_row = held(atoi(v), 0, 60);
        else if (!strcmp(key, "width")) g->w = held(atoi(v), 40, 900);
        else if (!strcmp(key, "height")) g->h = held(atoi(v), 30, 560);
        else if (!strcmp(key, "gap")) g->gap = held(atoi(v), 0, 60);
        else if (!strcmp(key, "black")) g->black = atoi(v) != 0;
        else if (!strcmp(key, "sharp_pictures")) g->sharp = scr == SSS && atoi(v) != 0;
        else if (!strcmp(key, "full_renders") && scr == CSS) g->render = held(atoi(v), 0, RENDER_MODES - 1);
        else if (!strcmp(key, "render_closer") && scr == CSS) g->closer = held(atoi(v), 0, 200);
        else if (!strcmp(key, "streaks")) g->hue = held(atoi(v), -1, SEL_COLORS - 1);
        else if (!strncmp(key, "effect_", 7) && key[7] >= '1' && key[7] <= '6' && !key[8]) g->fx[key[7] - '1'] = held(atoi(v), -1, SEL_COLORS - 1);
        else if (!strcmp(key, "online_stages") && scr == SSS) { for (int i = 0; i < SEL_ONLINE_MODES; i++) if (!strcmp(v, ONLINE_MODES[i])) g->online = i; }
        else if (!strcmp(key, "online") && scr == SSS && sscanf(v, "%llx", &id) == 1 && a->nin < STAGES) a->in[a->nin++] = id & 0xFFFFFFFFFFull;
        else if (!strcmp(key, "icon") && sscanf(v, "%llx", &id) == 1 && a->norder < STAGES) a->order[a->norder++] = id;
        else if (!strcmp(key, "size") && sscanf(v, "%llx:%dx%d", &id, &w, &h) == 3 && a->nsized < STAGES) a->sized[a->nsized++] = (Sized){id, held(w, 40, 900), held(h, 30, 560)};
    }
    fclose(f);
    return 1;
}
static int file_write(const char *to, int scr, const SelCfg *g, const Arr *a, const char *name) {   /* (a profile's: with its name) */
    char part[1110];
    snprintf(part, sizeof part, "%s.new", to);   /* (written whole, then in the old one's place: never half a file) */
    FILE *f = fopen(part, "w");
    if (!f) { fprintf(stderr, "[select] %s could not be written\n", to); return 0; }
    fprintf(f, "; The %s select's arrangement (its Arrange button's page writes this file)\n", scr == SSS ? "stage" : "character");
    if (name) fprintf(f, "name = %s\n", name);
    else if (prof_use[scr]) fprintf(f, "profile = %d\n", prof_use[scr]);
    fprintf(f, "layout = %s\nreach = %d\nper_row = %d\nwidth = %d\nheight = %d\ngap = %d\nblack = %d\nstreaks = %d\n",
            MODES[held(g->mode, 0, SEL_MODES - 1)], g->span, g->per_row, g->w, g->h, g->gap, g->black, g->hue);
    if (scr == SSS) fprintf(f, "sharp_pictures = %d\nonline_stages = %s\n", g->sharp, ONLINE_MODES[held(g->online, 0, SEL_ONLINE_MODES - 1)]);
    if (scr == SSS) for (int i = 0; i < a->nin; i++) fprintf(f, "online = %llx\n", (unsigned long long)a->in[i]);
    if (scr == CSS) fprintf(f, "full_renders = %d\nrender_closer = %d\n", g->render, g->closer);
    if (scr == CSS) for (int i = 0; i < 6; i++) fprintf(f, "effect_%d = %d\n", i + 1, g->fx[i]);
    for (int i = 0; i < a->nsized; i++) fprintf(f, "size = %llx:%dx%d\n", (unsigned long long)a->sized[i].id, a->sized[i].w, a->sized[i].h);
    for (int i = 0; i < a->norder; i++) fprintf(f, "icon = %llx\n", (unsigned long long)a->order[i]);
    int ok = !ferror(f);
    ok &= !fclose(f);
    if (ok) { remove(to); ok = !rename(part, to); }
    if (!ok) fprintf(stderr, "[select] %s could not be written\n", to);
    return ok;
}
static struct { SelCfg cfg; Arr a; int ok; } held_[2];     /* (what the profile in use holds) */
static void held_read(int scr) {
    held_[scr].cfg = DEFAULTS[scr];
    held_[scr].a.norder = held_[scr].a.nsized = held_[scr].a.nin = 0;
    held_[scr].ok = prof_use[scr] && file_read(prof_path(scr, prof_use[scr]), scr, &held_[scr].cfg, &held_[scr].a, NULL, NULL);
}
static void profs_read(int scr) {
    nprof[scr] = 0;
    for (int no = 1; no <= SEL_PROFS; no++) {
        SelCfg g = DEFAULTS[scr];
        static Arr a;
        a.norder = a.nsized = a.nin = 0;
        char name[SEL_PROF_NAME] = "";
        if (!file_read(prof_path(scr, no), scr, &g, &a, name, NULL)) continue;
        if (!name[0]) snprintf(name, sizeof name, "Profile %d", no);
        prof[scr][nprof[scr]].no = no;
        snprintf(prof[scr][nprof[scr]++].name, SEL_PROF_NAME, "%s", name);
    }
    held_read(scr);
}
static void load_one(int scr) {
    if (file_read(path(scr), scr, &sel_cfgs[scr], &arr[scr], NULL, &prof_use[scr]))
        fprintf(stderr, "[select] config/%s: layout %s, %d icons placed, %d with a size of their own\n", FILES[scr], MODES[sel_cfgs[scr].mode], arr[scr].norder, arr[scr].nsized);
    profs_read(scr);
}
static int same_as(const SelCfg *g, const Arr *k) {   /* (the arrangement now) */
    const Arr *a = &arr[sel_scr];
    return !memcmp(g, &sel_cfg, sizeof sel_cfg) && k->norder == a->norder && k->nsized == a->nsized && k->nin == a->nin && !memcmp(k->in, a->in, sizeof *a->in * (size_t)a->nin) &&
           !memcmp(k->order, a->order, sizeof *a->order * (size_t)a->norder) && !memcmp(k->sized, a->sized, sizeof *a->sized * (size_t)a->nsized);
}
void sel_edit_begin(void) {
    load();
    kept.cfg = sel_cfg;
    kept.a = arr[sel_scr];
}
void sel_edit_cancel(void) { sel_cfg = kept.cfg; arr[sel_scr] = kept.a; }
void sel_edit_reset(void) { sel_cfg = DEFAULTS[sel_scr]; arr[sel_scr].norder = arr[sel_scr].nsized = arr[sel_scr].nin = 0; }
int sel_edit_changed(void) { return !same_as(&kept.cfg, &kept.a); }
void sel_edit_save(void) {
    int k = sel_prof_now();
    if (k >= 0) file_write(prof_path(sel_scr, prof[sel_scr][k].no), sel_scr, &sel_cfg, &arr[sel_scr], prof[sel_scr][k].name);
    held_read(sel_scr);
    if (!file_write(path(sel_scr), sel_scr, &sel_cfg, &arr[sel_scr], NULL)) return;
    sel_edit_begin();
    fprintf(stderr, "[select] saved: config/%s%s\n", FILES[sel_scr], k >= 0 ? " and its profile" : "");   // (no profile's name: the player's own words)
}

/* ---- the stages of Quickplay (2026-12-28) ------------------------------------------------------
 * A part of the stage select's arrangement, so its profiles have it too: which stages this game draws from for a Quickplay
 * match (hle_online_stages.c). As it starts, the ones tournaments play on; or every stage; or the player's own list, made on
 * the stage select by taking stages out. The stage select itself always has every stage. */
#define ID40 0xFFFFFFFFFFull
static const u64 LEGAL[] = {   /* (hash40 of ui_stage_..) the North American tournaments' list of 2026: five to start on, three to counterpick */
    0x154b5c4392ull,   /* battle_field: Battlefield */
    0x171954c00cull,   /* battle_field_s: Small Battlefield */
    0xc40bf5050ull,    /* end: Final Destination */
    0x16c133cba8ull,   /* poke_stadium2: Pokemon Stadium 2 */
    0x159ba9e93eull,   /* trail_castle: Hollow Bastion */
    0x17d35a2eabull,   /* animal_village: Smashville */
    0x144e6d100cull,   /* animal_city: Town and City */
    0x1397e2df75ull};  /* poke_kalos: Kalos Pokemon League */
static int legal(u64 id) {
    for (u32 k = 0; k < sizeof LEGAL / sizeof *LEGAL; k++) if (LEGAL[k] == (id & ID40)) return 1;
    return 0;
}
int sel_online_mode(void) { load(); return sel_cfgs[SSS].online; }
int sel_online_has(uint64_t id) {
    int m = sel_online_mode();
    if (m != SEL_ONLINE_OWN) return m == SEL_ONLINE_ALL || legal(id);
    const Arr *a = &arr[SSS];
    for (int i = 0; i < a->nin; i++) if (a->in[i] == (id & ID40)) return 1;
    return 0;
}
static void online_mode(int m) {
    Arr *a = &arr[SSS];
    if (m == SEL_ONLINE_OWN && !a->nin) for (u32 k = 0; k < sizeof LEGAL / sizeof *LEGAL; k++) a->in[a->nin++] = LEGAL[k];   /* (begun from these) */
    sel_cfgs[SSS].online = m;
}
void sel_online_next(int dir) { load(); online_mode((sel_cfgs[SSS].online + (dir < 0 ? SEL_ONLINE_MODES - 1 : 1)) % SEL_ONLINE_MODES); }
int sel_online_keep(int m) {   /* (the settings menu's Online page: kept at once) */
    load();
    online_mode(held(m, 0, SEL_ONLINE_MODES - 1));
    return file_write(path(SSS), SSS, &sel_cfgs[SSS], &arr[SSS], NULL);
}
int sel_online_stage(int i) {   /* (icon i of the stage select: 1 in, 0 out, -1 a Random square or no stage) */
    static const char *const RANDOM[] = {"ui_stage_random", "ui_stage_random_normal", "ui_stage_random_battle_field", "ui_stage_random_end"};
    if (i < 0 || i >= n_[SSS]) return -1;
    for (u32 k = 0; k < sizeof RANDOM / sizeof *RANDOM; k++) {
        u32 len, c = crc_name(RANDOM[k], &len);
        if (((u64)len << 32 | c) == (ids_[SSS][i] & ID40)) return -1;
    }
    return sel_online_has(ids_[SSS][i]);
}
int sel_online_count(void) { int n = 0; for (int i = 0; i < n_[SSS]; i++) n += sel_online_stage(i) == 1; return n; }
void sel_online_flip(int i) {   /* (taken out, or put back: from here on the player's own list) */
    int was = sel_online_stage(i);
    Arr *a = &arr[SSS];
    if (was < 0) return;
    if (sel_cfgs[SSS].online != SEL_ONLINE_OWN) {
        static u64 now[STAGES];
        int n = 0;
        for (int k = 0; k < n_[SSS] && n < STAGES; k++) if (sel_online_stage(k) == 1) now[n++] = ids_[SSS][k] & ID40;
        memcpy(a->in, now, sizeof *now * (size_t)n);
        a->nin = n;
        sel_cfgs[SSS].online = SEL_ONLINE_OWN;
    }
    u64 id = ids_[SSS][i] & ID40;
    if (!was) { if (a->nin < STAGES) a->in[a->nin++] = id; return; }
    int w = 0;
    for (int k = 0; k < a->nin; k++) if (a->in[k] != id) a->in[w++] = a->in[k];
    a->nin = w;
}

int sel_prof_count(void) { load(); return nprof[sel_scr]; }
const char *sel_prof_name(int k) { return k >= 0 && k < sel_prof_count() ? prof[sel_scr][k].name : ""; }
int sel_prof_now(void) {
    for (int k = 0; k < sel_prof_count(); k++) if (prof[sel_scr][k].no == prof_use[sel_scr]) return k;
    return -1;
}
int sel_prof_kept(void) { load(); return held_[sel_scr].ok && same_as(&held_[sel_scr].cfg, &held_[sel_scr].a); }
int sel_prof_new(void) {
    int no = 1, used = 0;
    for (; no <= SEL_PROFS; no++) {
        used = 0;
        for (int k = 0; k < sel_prof_count(); k++) used |= prof[sel_scr][k].no == no;
        if (!used) break;
    }
    if (no > SEL_PROFS) return 0;
    char name[SEL_PROF_NAME];
    for (int n = no;; n++) {   /* (a name none has) */
        snprintf(name, sizeof name, "Profile %d", n);
        used = 0;
        for (int k = 0; k < nprof[sel_scr]; k++) used |= !strcmp(prof[sel_scr][k].name, name);
        if (!used) break;
    }
    if (!file_write(prof_path(sel_scr, no), sel_scr, &sel_cfg, &arr[sel_scr], name)) return 0;
    prof_use[sel_scr] = no;
    profs_read(sel_scr);
    sel_edit_save();
    return 1;
}
int sel_prof_load(int k) {
    static Arr a;
    SelCfg g = DEFAULTS[sel_scr];
    a.norder = a.nsized = a.nin = 0;
    if (k < 0 || k >= sel_prof_count() || !file_read(prof_path(sel_scr, prof[sel_scr][k].no), sel_scr, &g, &a, NULL, NULL)) { profs_read(sel_scr); return 0; }
    sel_cfg = g;
    arr[sel_scr] = a;
    prof_use[sel_scr] = prof[sel_scr][k].no;
    held_read(sel_scr);
    if (file_write(path(sel_scr), sel_scr, &sel_cfg, &arr[sel_scr], NULL)) sel_edit_begin();
    fprintf(stderr, "[select] profile %d loaded\n", k + 1);
    return 1;
}
int sel_prof_rename(const char *name) {   /* (the one in use; what it holds stays as it was saved) */
    static Arr a;
    SelCfg g = DEFAULTS[sel_scr];
    int k = sel_prof_now(), ok;
    char clean[SEL_PROF_NAME];
    snprintf(clean, sizeof clean, "%s", name);
    if (k < 0 || !clean[0]) return 0;
    const char *p = prof_path(sel_scr, prof[sel_scr][k].no);
    a.norder = a.nsized = a.nin = 0;
    ok = file_read(p, sel_scr, &g, &a, NULL, NULL) && file_write(p, sel_scr, &g, &a, clean);
    profs_read(sel_scr);
    return ok;
}
void sel_prof_delete(void) {   /* (the one in use: the arrangement stays, in no profile) */
    int k = sel_prof_now();
    if (k < 0) return;
    remove(prof_path(sel_scr, prof[sel_scr][k].no));
    prof_use[sel_scr] = 0;
    profs_read(sel_scr);
    file_write(path(sel_scr), sel_scr, &kept.cfg, &kept.a, NULL);   /* (its number out of the screen's own file; changes not saved stay so) */
}
