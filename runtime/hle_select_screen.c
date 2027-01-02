/* The character select screen with more than 91 tiles (tools/css_layout.py makes its layout and table).
 *
 * The game's grid function (main 13.0.5 0x71019eb840: (screen, -, layout holder, flags, vector of
 * roster ids); plan/phases/N2_real_slots.md 3.2) lays out N tiles. Its layout is [[x2]] + 8 (0x71019ed7e4
 * and 0x71019eda78). It reads row N of its table (the abort at 0x71019f1df0 when there is none), then
 *   - walks tiles 0..90 (cmp #0x5b at 0x71019edd30): each tile's two panes, "set_parts_chr_s_%02d" and
 *     "set_parts_chr_bg_s_%02d", get their size animation (window_size_<row's size>) and the reset ones
 *     (clear_off, select_hl, name_line1, black_off, bg_set_*, compe_bg_*);
 *   - places tile k of 0..N-1 (pane by the same names: any k), the picture panes sized to the tile;
 *   - hides tiles N..90 (cmp #0x5a at 0x71019f043c / 0x71019f04cc).
 * A layout with more tiles (P > 91: tools/css_layout.py) has tiles 91..P-1 the game places but does not
 * hide. Running the function twice is no way round it: a second run leaves every tile invisible (tried).
 * So, after the game's one run:
 *   - tiles 91.. of the rows are left as they are: they already have the row's size (seen on a 108-tile
 *     screen, 14 x 8 at size 13, 2560 px wide, with the CSK Collection loaded: tiles 0..90 are 165 px
 *     wide; a scale of 0.97 ** (size - 8) written here on the part pane of tiles 91.. made those about
 *     143 px, the size applied twice). The game's walk above sizes them: the CSK Collection (5.0.6 and
 *     6.0.1 write the same words) patches its three tile limits, cmp #0x5b at 0x71019edd30 to #255 and
 *     cmp #0x5a at 0x71019f043c / 0x71019f04cc to #254 (dump/skyline/patches.txt). Without that plugin
 *     the walk stops at tile 90 and nothing sizes tiles 91..: not tested;
 *   - the tiles past the rows' (their counts at screen + 0x1d4; Random's entry, the vector's last, is not
 *     one of them) from 91 on are hidden (the pane's +0x58 bit 0, as the game hides).
 * More fighters than the layout holds (no row in the table: the game would abort) are not given to it:
 * the last ones are left out, with a warning in the log. This replaces the roster component's own guard
 * (ssbu-recomp/mods/mods_n6_src/n6_roster.cpp, N10_GRID_MAX: 91), which is told to stand aside.
 * With the game's own layout and up to 91 tiles nothing changes: the function runs as it is.
 * SSBU_CSS_FIT=0 leaves the hook out; SSBU_CSS_LOG=1 logs each layout. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#endif

#include "frame_hooks.h"
#include "host.h"
#include "mod_share_ui.h"

#define GRID        0x71019eb840ull   /* the select screen's grid */
#define PANE_LOOKUP 0x7103776910ull   /* (layout, name format, index) -> [x8] {.., holder}: [holder] = the pane */
#define FREE        0x710392eb40ull   /* operator delete */
#define TEXTBOX_SET 0x71037a2270ull   /* (TextBox *, const u16 *str, int len, int flag) */
#define FMT_CHR     0x71044122caull   /* "set_parts_chr_s_%02d" */
#define FMT_CHR_BG  0x710436bc2eull   /* "set_parts_chr_bg_s_%02d" */
#define GAME_TILES  91
#define MAX_TILES   4000

static u64 orig_grid;

static void say(const char *fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    vfprintf(stderr, fmt, ap);
    va_end(ap);
    fflush(stderr);
}

static int ss_log(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_CSS_LOG"); on = e && *e && *e != '0'; }
    return on;
}

/* The pane named fmt % k in the layout, or 0: the game's own look-up, on this thread's context and stack. */
static u64 find_pane(Cpu *c, u64 layout, u64 fmt, u32 k) {
    Cpu saved = *c;
    u64 out = (c->sp - 0x200) & ~0xFull;
    st64(out, 0); st64(out + 8, 0);
    c->sp = out - 0x40;
    c->x[0] = layout; c->x[1] = fmt; c->x[2] = k; c->x[8] = out;
    rt_call(c, PANE_LOOKUP);
    u64 holder = ld64(out + 8), pane = holder ? ld64(holder) : 0;
    if (holder) { c->x[0] = holder; rt_call(c, FREE); }
    *c = saved;
    return pane;
}

/* How many tiles the layout has: 91, or more (tools/css_layout.py); found once per layout. */
static u32 layout_tiles(Cpu *c, u64 layout) {
    static u64 seen;
    static u32 tiles;
    if (layout == seen) return tiles;
    u32 k = GAME_TILES;
    if (find_pane(c, layout, FMT_CHR, GAME_TILES - 1))   /* (else not the select screen's layout) */
        while (k < MAX_TILES && find_pane(c, layout, FMT_CHR, k) && find_pane(c, layout, FMT_CHR_BG, k)) k++;
    seen = layout; tiles = k;
    if (ss_log() || k > GAME_TILES) say("[css] the select screen's layout has %u tiles\n", k);
    return k;
}

#ifdef _WIN32
/* Native layout children from css_layout.sharing_marks. Resolve them from
 * this frame's parent. Never hold guest pointers across a screen reload. */
static int visible(u64 pane, int on) {
    u8 before = ld8(pane + 0x58), after = (before & 0xfe) | !!on;
    if (before != after) st8(pane + 0x58, after);
    return before != after;
}
static int place(u64 p, float x, float y, float sx, float sy) {
    if (*P(float,p+0x30)==x && *P(float,p+0x34)==y &&
        *P(float,p+0x48)==sx && *P(float,p+0x4c)==sy) return 0;
    *PW(float,p+0x30)=x; *PW(float,p+0x34)=y;
    *PW(float,p+0x48)=sx; *PW(float,p+0x4c)=sy;
    return 1;
}
/* These nodes are children of the actual player panel and inherit its
 * mask, transforms, colours and draw order. Never edit animation targets. */
static unsigned preview_seats, native_seats;   /* (native: the card's own picture is the other player's fighter, hle_mod_card.c) */
static char preview_names[4][64];
static u32 set_native_name_text(Cpu *c, u64 pane, const char *utf8, int upper, int *changed) {
    wchar_t w[64] = L"";
    int n = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, w, 64);
    u32 len = n > 1 ? (u32)(n - 1) : 0;
    if (len > 63) len = 63;
    if (upper && len) CharUpperW(w);
    w[len] = 0;
    u64 buf = ld64(pane + 0xd8);
    u16 cur = ld16(pane + 0x112);
    if (!buf || cur != len || (len && memcmp(G2W(buf, (size_t)len * 2), w, (size_t)len * 2))) {
        Cpu saved = *c;
        u64 gstr = (c->sp - 0x200) & ~0xFull;
        memcpy(G2W(gstr, (size_t)(len + 1) * 2), w, (size_t)(len + 1) * 2);
        c->sp = gstr - 0x40;
        c->x[0] = pane; c->x[1] = gstr; c->x[2] = 0xffffffffu; c->x[3] = 1;
        rt_call(c, TEXTBOX_SET);
        *c = saved;
        *changed = 1;
    }
    return len;
}
static u64 find_stock_chara_name(u64 oss_name) {
    u64 parent = ld64(oss_name + 0x18);
    if (!parent) return 0;
    u64 head = parent + 0x20;
    for (u64 node = ld64(head + 8); node && node != head; node = ld64(node + 8)) {
        u64 p = node - 8;
        if (strcmp(P(char, p + 0xb0), "oss_stock4")) continue;
        u64 chead = p + 0x20;
        for (u64 cnode = ld64(chead + 8); cnode && cnode != chead; cnode = ld64(cnode + 8)) {
            u64 child = cnode - 8;
            if (!strcmp(P(char, child + 0xb0), "set_txt_chara_name")) return child;
        }
        break;
    }
    return 0;
}
static int set_native_name(Cpu *c, u64 pane, const char *utf8) {
    int ch = 0;
    u32 len = set_native_name_text(c, pane, utf8, 0, &ch);
    float base_sx = 1.0f;
    u64 src = find_stock_chara_name(pane);
    if (src) {
        /* Mirror the native set_txt_chara_name layout animation (2p/4p/6p/8p panels). */
        float x = *P(float, src + 0x30), y = *P(float, src + 0x34), z = *P(float, src + 0x38);
        float sy = *P(float, src + 0x4c), w = *P(float, src + 0x50), h = *P(float, src + 0x54);
        base_sx = *P(float, src + 0x48);
        if (*P(float, pane + 0x30) != x) { *PW(float, pane + 0x30) = x; ch = 1; }
        if (*P(float, pane + 0x34) != y) { *PW(float, pane + 0x34) = y; ch = 1; }
        if (*P(float, pane + 0x38) != z) { *PW(float, pane + 0x38) = z; ch = 1; }
        if (*P(float, pane + 0x4c) != sy) { *PW(float, pane + 0x4c) = sy; ch = 1; }
        if (*P(float, pane + 0x50) != w) { *PW(float, pane + 0x50) = w; ch = 1; }
        if (*P(float, pane + 0x54) != h) { *PW(float, pane + 0x54) = h; ch = 1; }
    }
    float sx = base_sx * (len > 11 ? 11.0f / (float)len : 1.0f);
    if (*P(float, pane + 0x48) != sx) { *PW(float, pane + 0x48) = sx; ch = 1; }
    return ch;
}
int select_screen_portrait(Cpu *c, u64 pane) {
    const char *name = P(char,pane+0xb0);
    int stock = !strncmp(name,"oss_stock",9);
    int label = !strcmp(name,"oss_name");
    if (!stock && !label && strncmp(name,"oss_portrait",12)) return 0;
    for (u64 parent=ld64(pane+0x18); parent; parent=ld64(parent+0x18)) {
        const char *part = P(char,parent+0xb0);
        if (strncmp(part,"set_panel_",10) || part[10]<'1' || part[10]>'4' || strcmp(part+11,"p")) continue;
        int seat = part[10]-'1', preview = (preview_seats>>seat)&1, own = (native_seats>>seat)&1;
        if (label) {
            int ch = visible(pane, preview);
            if (preview) ch |= set_native_name(c, pane, preview_names[seat]);
            return ch;
        }
        /* (oss_stock0 and 1 are the picture and its change to the next one; then the series' marks and the name) */
        return visible(pane,stock ? !preview || (own && name[9] < '2') : preview && !own && name[12]=='0'+seat);
    }
    return 0;
}
int select_screen_marks(Cpu *c, u64 panel) {
    u64 head = panel + 0x20, node = ld64(head);
    if (node == head || strncmp(P(char, node - 8 + 0xb0), "oss_mark", 8)) return 0;
    ShareView v;
    int n = mod_room_view(&v) ? v.ntiles : 0, changed = 0;
    preview_seats = native_seats = 0;
    for (int i=0;i<4;i++) {
        if (v.card[i].preview) {
            preview_seats |= 1u<<i;
            if (v.card[i].preview == 2) native_seats |= 1u<<i;
            snprintf(preview_names[i], sizeof preview_names[i], "%s", v.card[i].name);
        } else preview_names[i][0] = 0;
    }
    for (int i = 0; i < 64 && node != head; ++i, node = ld64(node)) {
        u64 p = node - 8;
        if (strncmp(P(char, p + 0xb0), "oss_mark", 8)) break;
        if (i >= n) {
            if (ld8(p + 0x58) & 1) { visible(p, 0); changed = 1; }
            continue;
        }
        int state = v.tile[i].status;
        float scale = v.dy / 80.0f;
        float x = v.tile[i].x + v.dx / 2 - 16 * scale;
        float y = v.tile[i].y + v.dy / 2 - 16 * scale;
        u64 child = ld64(p + 0x28);
        if (child == p + 0x20) continue;
        int k = 0;
        for (; k < 13 && child != p + 0x20; k++, child = ld64(child + 8)) {
            int on = k == 0 || (k == 1 || (k >= 4 && k <= 7) ? state == SHARE_MISSING :
                     k == 2 || k == 8 || k == 9 ? state == SHARE_DIFFERENT : state == SHARE_CHECKING);
            changed |= visible(child - 8, on);
        }
        changed |= visible(p, k == 13);
        changed |= place(p,x,y,scale,scale);
    }
    const char *panels[] = {"oss_question","oss_status","oss_card3","oss_card2","oss_card1","oss_card0"};
    for (int k = 0; k < 6 && node != head; k++, node = ld64(node)) {
        u64 p = node - 8;
        if (strcmp(P(char, p + 0xb0), panels[k])) return changed;
        /* Legacy grid card panes stay hidden. Portraits belong to the player panels. */
        int on = v.dy > 0 && k == 1;
        if ((ld8(p+0x58) & 1) != on) { visible(p, on); changed = 1; }
    }
    for (int i = 0; i < 64 && node != head; ++i, node = ld64(node)) {
        u64 p = node - 8;
        if (strncmp(P(char, p + 0xb0), "oss_tname", 9)) break;
        int j = 63 - i;
        if (j >= v.nextra) {
            if (ld8(p + 0x58) & 1) { visible(p, 0); changed = 1; }
            continue;
        }
        float sy = 0.28f * (v.dy / 82.0f), sx = 0.28f * (v.dx / 138.0f);
        u32 len = set_native_name_text(c, p, v.extra[j].name, 1, &changed);
        if (len > 9) sx *= 9.0f / (float)len;
        changed |= place(p, v.extra[j].x, v.extra[j].y - 44.0f * (v.dy / 82.0f), sx, sy);
        changed |= visible(p, 1);
    }
    for (int i = 0; i < 64 && node != head; ++i, node = ld64(node)) {
        u64 p = node - 8;
        if (strncmp(P(char, p + 0xb0), "oss_face", 8)) break;
        int j = 63-i;
        if (j >= v.nextra) {
            if (ld8(p+0x58) & 1) { visible(p,0); changed = 1; }
            continue;
        }
        changed |= place(p,v.extra[j].x,v.extra[j].y,(v.dx-2)/160,(v.dy-2)/90);
        changed |= visible(p,1);
    }
    return changed;
}
#define MAIN_DB     0x710532f730ull
#define UI_KIND     0x7103262cc0ull   /* (the fighters' table, ui_chara): how it is on the screen, 0 to 4 */
#define UI_PARTNER  0x7103263030ull   /* (the same): the fighter it goes with */
static u64 ui_table(Cpu *c, u64 fn, u64 db, u64 ui) {
    Cpu saved = *c;
    c->sp = (c->sp - 0x200) & ~0xFull;
    c->x[0] = db; c->x[1] = ui;
    rt_call(c, fn);
    u64 out = c->x[0];
    *c = saved;
    return out;
}
/* Where each fighter's tile is, for the private room's marks (hle_mod_share.c): the game's roster and pane positions,
 * expanded CSK layouts included. */
static void share_tiles(Cpu *c, Cpu entry, u64 layout, u64 screen, u64 begin, u64 n) {
    if (!mod_room_enabled() || n > 256) return;
    Cpu saved = *c;
    *c = entry;
    ShareTile grid[256];
    u32 placed = 0, cols = ld32(screen + 0x1d4);
    for (int i = 0; i < 13; i++) placed += ld32(screen + 0x1d4 + 4 * i);
    /* Not every entry has a tile of its own: Pyra and Mythra, each the other's
     * partner in the fighters' table, share one, and so do stacked echoes. */
    u64 db = ld64(ld64(ld64(MAIN_DB) + 8) + 0x168), own[256];
    u32 left = 0;
    for (int stacked = 0; stacked < 2; stacked++) {   /* (echoes with tiles of their own, or on their fighter's: the count tells) */
        left = 0;
        for (u32 i = 0; i < n; i++) {
            u64 ui = ld64(begin + 8ull * i);
            int kind = (int)ui_table(c, UI_KIND, db, ui), twin = 0;
            if (kind == 3 && stacked) continue;   /* (an echo) */
            u64 pair = kind ? 0 : ui_table(c, UI_PARTNER, db, ui) & 0xffffffffffull;
            for (u32 j = 0; pair && j < left; j++)
                if (own[j] == pair && (ui_table(c, UI_PARTNER, db, 0xC100000000000000ull | pair) & 0xffffffffffull) == (ui & 0xffffffffffull)) twin = 1;
            if (!twin) own[left++] = ui & 0xffffffffffull;
        }
        if (left == placed) break;
    }
    if (ss_log()) say("[css] %u tiles, %u fighters with one of their own\n", placed, left);
    if (left != placed) placed = 0;   /* (no marks rather than wrong ones) */
    for (u32 i = 0; i < placed; i++) {
        u64 pane = find_pane(c, layout, FMT_CHR, i);
        if (!pane) { placed = 0; break; }
        grid[i] = (ShareTile){own[i], *P(float, pane + 0x30), *P(float, pane + 0x34)};
    }
    if (cols < 2 || cols >= placed) mod_room_grid(grid, 0, 1, 1);
    else mod_room_grid(grid, placed, grid[1].x - grid[0].x, grid[0].y - grid[cols].y);
    *c = saved;
}
#define LAYOUT_ROW   0x7103280ec0ull   /* (ui_layout_db's table, ui_chara, costume): the row, -1 for none */
#define LAYOUT_FLOAT 0x710326ad60ull   /* (its rows, row, field's hash40, s0 the value without one) */
static float layout_float(Cpu *c, u64 rows, u32 row, u64 field, float none) {
    Cpu saved = *c;
    c->sp = (c->sp - 0x200) & ~0xFull;
    c->x[0] = rows; c->x[1] = row; c->x[2] = field;
    memset(&c->v[0], 0, sizeof c->v[0]);
    memcpy(&c->v[0], &none, 4);
    rt_call(c, LAYOUT_FLOAT);
    float out;
    memcpy(&out, &c->v[0], 4);
    *c = saved;
    return out;
}
/* Once a frame: the chara_7 framing the sharing thread wants before it sends a fighter's tile, as the grid reads it
 * (0x71019ee668). The chara_7_1 values, the ones of every select screen of 49 tiles or more. */
static void share_framing(Cpu *c, const u64 args[8], void *ctx) {
    (void)args; (void)ctx;
    void mod_card_frame(Cpu *c);   /* (hle_mod_card.c) */
    mod_card_frame(c);
    u64 ui = mod_room_framing_wanted();
    if (!ui) return;
    u64 main_db = ld64(MAIN_DB), tables = main_db ? ld64(main_db + 8) : 0, db = tables ? ld64(tables + 0x2a8) : 0;
    u64 rows = db ? ld64(db + 8) : 0;
    if (!rows) return;
    Cpu saved = *c;
    c->sp = (c->sp - 0x200) & ~0xFull;
    c->x[0] = db; c->x[1] = 0xC100000000000000ull | ui; c->x[2] = 0;
    rt_call(c, LAYOUT_ROW);
    u32 row = (u32)c->x[0];
    *c = saved;
    float x = layout_float(c, rows, row, 0x12e5da6aafull, 0), y = layout_float(c, rows, row, 0x1292dd5a39ull, 0);
    float scale = layout_float(c, rows, row, 0xfe6bbbfc3ull, 1);
    if (!(scale > 0.05f && scale < 20)) scale = 1;
    say("[css] the tile of %llx: moved %.1f %.1f, scale %.2f%s\n", (unsigned long long)ui, x, y, scale, row == ~0u ? " (no row)" : "");
    mod_room_framing(ui, x, y, scale);
}
#define NEW 0x710392e290ull   /* (align, size), the other half of FREE */
#define UI_RANDOM 0xfd5f7fa78ull   /* ui_chara_random */
/* In a private room, the other players' fighters that are not here (hle_mod_share.c) after the last one, before Random: the game
 * places and picks out tiles of theirs as any other, and knows no more of them than their number. What they show is drawn over
 * them (mod_share_draw.h), and A on one asks for it instead of taking it. Returns how many went in. */
static u64 add_extras(Cpu *c, u64 vec, u64 begin, u64 n, u32 tiles) {
    u64 ui[SHARE_EXTRAS];
    u64 k = 0, most = tiles > n ? tiles - n : 0, count = mod_room_enabled() && n > 1 && most ? mod_room_extras(ui, most < SHARE_EXTRAS ? (unsigned)most : SHARE_EXTRAS) : 0;
    for (u64 i = 0; i < count; i++) {
        int here = 0;
        for (u64 j = 0; j < n; j++) here |= (ld64(begin + 8 * j) & 0xffffffffffull) == ui[i];
        if (!here) ui[k++] = ui[i];
    }
    if (!k) return 0;
    Cpu saved = *c;
    c->sp = (c->sp - 0x200) & ~0xFull;
    c->x[0] = 0x10; c->x[1] = 8 * (n + k);
    rt_call(c, NEW);
    u64 to = c->x[0];
    if (to) {
        u64 last = ld64(begin + 8 * (n - 1)), first = ld64(begin), at = (last & 0xffffffffffull) == UI_RANDOM ? n - 1 : n;
        for (u64 i = 0; i < at; i++) st64(to + 8 * i, ld64(begin + 8 * i));
        for (u64 i = 0; i < k; i++) st64(to + 8 * (at + i), (first & ~0xffffffffffull) | ui[i]);
        if (at < n) st64(to + 8 * (at + k), last);
        st64(vec, to); st64(vec + 8, to + 8 * (n + k)); st64(vec + 16, to + 8 * (n + k));
        c->x[0] = begin;
        rt_call(c, FREE);
        say("[css] %llu fighters of the other players at the end\n", (unsigned long long)k);
    }
    *c = saved;
    return to ? k : 0;
}
#else
static u64 add_extras(Cpu *c, u64 vec, u64 begin, u64 n, u32 tiles) { (void)c; (void)vec; (void)begin; (void)n; (void)tiles; return 0; }
static void share_tiles(Cpu *c, Cpu entry, u64 layout, u64 screen, u64 begin, u64 n) {
    (void)c; (void)entry; (void)layout; (void)screen; (void)begin; (void)n;
}
#endif

static void grid(Cpu *c) {
    u64 screen = c->x[0], holder = c->x[2], vec = c->x[4];
    u64 begin = vec ? ld64(vec) : 0, end = vec ? ld64(vec + 8) : 0;
    u64 n = begin && end > begin ? (end - begin) / 8 : 0;
    u64 layout = holder && ld64(holder) && ld64(ld64(holder)) ? ld64(ld64(holder)) + 8 : 0;
    u32 tiles = layout ? layout_tiles(c, layout) : GAME_TILES;
    if (n > tiles) {   /* more fighters than the screen holds: the last ones are left out */
        static u64 warned;
        if (warned != n) {
            warned = n;
            say("[css] WARNING: %llu fighters for the select screen and its layout holds %u: the last %llu are not shown "
                "(tools/mods.py makes a bigger screen when it applies the mods that add them)\n",
                (unsigned long long)n, tiles, (unsigned long long)(n - tiles));
        }
        st64(vec + 8, begin + 8ull * tiles);
    }
    else if (layout && add_extras(c, vec, begin, n, tiles)) {
        begin = ld64(vec); end = ld64(vec + 8);
        n = (end - begin) / 8;
    }
    Cpu entry = *c;
    rt_call(c, orig_grid);
    if (n > tiles) { st64(vec + 8, end); n = tiles; }
    if (layout && n > 1) share_tiles(c, entry, layout, screen, begin, n);
    if (tiles <= GAME_TILES || !layout) return;
    Cpu after = *c;
    *c = entry;
    u32 placed = 0;   /* (the rows' tiles: Random's entry is not one of them) */
    for (int r = 0; r < 13; r++) placed += ld32(screen + 0x1d4 + 4 * r);
    if (placed < n) n = placed;
    for (u32 k = n > GAME_TILES ? (u32)n : GAME_TILES; k < tiles; k++) {
        u64 part = find_pane(c, layout, FMT_CHR, k), pic = find_pane(c, layout, FMT_CHR_BG, k);
        if (part) st8(part + 0x58, ld8(part + 0x58) & 0xFE);
        if (pic) st8(pic + 0x58, ld8(pic + 0x58) & 0xFE);
    }
    *c = after;
    if (ss_log()) say("[css] grid: %llu tiles of %u, rows %u %u %u .., size %u\n", (unsigned long long)n,
                      tiles, ld32(screen + 0x1d4), ld32(screen + 0x1d8), ld32(screen + 0x1dc), ld32(screen + 0x1d0));
}

/* (hle_fs.c, when the game mounts its data: before the mods' DLLs load) */
void select_screen_install(void) {
    static int done;
    if (done) return;
    done = 1;
    const char *off = getenv("SSBU_CSS_FIT");
    if (off && *off == '0') return;
    orig_grid = rt_hook_function(GRID, rt_native(grid, "select screen: grid"));
    if (!orig_grid) {
        say("[css] the select screen's hook missed: 91 tiles at most\n");
        return;
    }
#ifdef _WIN32
    frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_FIGHT_TEST + 100, NULL, share_framing, NULL);
    /* the roster component's guard (N10_GRID_MAX, 91 by default) stands aside: this file guards */
    if (!getenv("N10_GRID_MAX")) { _putenv("N10_GRID_MAX=0"); SetEnvironmentVariableA("N10_GRID_MAX", "0"); }
#endif
}
