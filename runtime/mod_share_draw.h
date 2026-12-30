/* The private room's marks, previews and line of text on the character select. In gpu_menu.c alone, after gpu_game_box.h: the
 * overlay has one picture a frame, so the cards and the line are one picture (gb), and what goes on (a download) is said in
 * that line instead of in the box at the bottom. */
#pragma once
#include "mod_share_hand.h"

/* ---- under the players' hands ----
 * All this is drawn over the finished picture, and the hands belong on top of it: what a hand covers is left out. Its outline is
 * cut in rows (mod_share_hand.h, for 1920x1080 and from the hand's own point); a shape is cut along them. */
static struct { float x, y, s; int pose; } share_hands[8];   /* (their point in the window) */
static int share_nhands;

/* calls draw with each part of the rectangle no hand covers */
static void share_cut(int hand, float x, float y, float w, float h, void (*draw)(float x, float y, float w, float h, void *with), void *with)
{
    if (w <= 0 || h <= 0) return;
    for (; hand < share_nhands; hand++)
    {
        const ShareHandShape *o = &share_hand_shapes[share_hands[hand].pose];
        float s = share_hands[hand].s, ox = share_hands[hand].x, top = share_hands[hand].y + (float)o->top * s, row = SHARE_HAND_ROW * s;
        if (y + h <= top || y >= top + row * (float)o->rows || x + w <= ox + (float)o->left * s || x >= ox + (float)o->right * s) continue;
        if (y < top) { share_cut(hand + 1, x, y, w, top - y, draw, with); h -= top - y; y = top; }
        for (int r = (int)((y - top) / row); h > 0; r++)
        {
            float to = r < o->rows ? top + row * (float)(r + 1) : y + h, part = to - y < h ? to - y : h, from = x;
            if (r >= 0 && r < o->rows)
            {
                float a = ox + (float)o->span[r][0] * s, b = ox + (float)o->span[r][1] * s;
                if (b > from && a < x + w) {
                    share_cut(hand + 1, from, y, a - from, part, draw, with);
                    from = b;
                }
            }
            share_cut(hand + 1, from, y, x + w - from, part, draw, with);
            y += part; h -= part;
        }
        return;
    }
    draw(x, y, w, h, with);
}
static void share_rect_part(float x, float y, float w, float h, void *with) { ovl_rect(x, y, w, h, *(unsigned *)with); }
static void share_rect(float x, float y, float w, float h, unsigned color) { share_cut(0, x, y, w, h, share_rect_part, &color); }
typedef struct ShareImage { float dx, dy; } ShareImage;   /* (from the window to the picture, which is as large as it is drawn) */
static void share_image_part(float x, float y, float w, float h, void *with)
{
    const ShareImage *m = with;
    ovl_image_tint(gb.px, gb.w, gb.h, gb.version, x + m->dx, y + m->dy, w, h, x, y, w, h, 0xFFFFFFFFu, 0);
}
static void share_image(float sx, float sy, float w, float h, float x, float y)
{
    ShareImage m = {sx - x, sy - y};
    share_cut(0, x, y, w, h, share_image_part, &m);
}

static void share_badge(float right, float y, float d, int status, int receive)
{
    unsigned ink = OVL_RGBA(20, 22, 31, 255);
    unsigned fill = status == SHARE_CHECKING ? OVL_RGBA(172, 182, 194, 245) : status == SHARE_DIFFERENT ? OVL_RGBA(255, 177, 36, 255) : OVL_RGBA(67, 221, 255, 255);
    float x = right - d, u = d / 16;
    share_rect(x, y, d, d, ink);
    share_rect(x + u, y + u, d - 2 * u, d - 2 * u, fill);
    if (status == SHARE_DIFFERENT)
    {
        share_rect(x + 7 * u, y + 3 * u, 2 * u, 6 * u, ink);
        share_rect(x + 7 * u, y + 11 * u, 2 * u, 2 * u, ink);
    }
    else if (status == SHARE_CHECKING)
        for (int i = 0; i < 3; i++) share_rect(x + (float)(3 + 4 * i) * u, y + 7 * u, 2 * u, 2 * u, ink);
    else
    {   /* an arrow up from a tray (they need yours), or down into it (you need theirs) */
        for (int i = 0; i < 5; i++) share_rect(x + (float)(7 - i) * u, y + (float)(receive ? 10 - i : 3 + i) * u, (float)(2 + 2 * i) * u, u, ink);
        share_rect(x + 7 * u, y + (receive ? 3 : 7) * u, 2 * u, 4 * u, ink);
        share_rect(x + 3 * u, y + 12 * u, 10 * u, 1.5f * u, ink);
    }
}

/* a fighter's picture on its ground, the name as the game writes it. grey: a tile's, of a fighter that is not here */
static void share_card(const unsigned char *face, const char *title, const unsigned char ground[3], int grey, float left, float top, float w, float h, float size, float s)
{
    int W = (int)w, H = (int)h;
    /* (the tile shows the middle of the card's picture) */
    float cover = w / h > (float)SHARE_FACE_W / SHARE_FACE_H ? w / SHARE_FACE_W : h / SHARE_FACE_H;
    float kx = grey ? 1 / cover : SHARE_FACE_W / w, ky = grey ? 1 / cover : SHARE_FACE_H / h;
    float ax = (SHARE_FACE_W - w * kx) / 2, ay = grey ? 0 : (SHARE_FACE_H - h * ky) / 2;
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
    {
        unsigned c[3], a = 0;
        int light = x - y > W / 3 ? 60 : 0;
        for (int k = 0; k < 3; k++) { int t = ground[k] + (grey ? 0 : light) + 30 * x / W; c[k] = (unsigned)(t > 255 ? 255 : t); }
        if (face)
        {
            float fx = ax + ((float)x + 0.5f) * kx - 0.5f, fy = ay + ((float)y + 0.5f) * ky - 0.5f;
            int x0 = fx < 0 ? 0 : (int)fx, y0 = fy < 0 ? 0 : (int)fy;
            if (x0 > SHARE_FACE_W - 2) x0 = SHARE_FACE_W - 2;
            if (y0 > SHARE_FACE_H - 2) y0 = SHARE_FACE_H - 2;
            float u = fx - (float)x0, t = fy - (float)y0, sum[3] = {0}, alpha = 0;
            u = u < 0 ? 0 : u > 1 ? 1 : u; t = t < 0 ? 0 : t > 1 ? 1 : t;
            for (int k = 0; k < 4; k++)
            {
                const unsigned char *p = face + ((y0 + k / 2) * SHARE_FACE_W + x0 + k % 2) * 4;
                float part = (k % 2 ? u : 1 - u) * (k / 2 ? t : 1 - t) * p[3];
                alpha += part;
                for (int j = 0; j < 3; j++) sum[j] += part * p[j];
            }
            a = (unsigned)(alpha + 0.5f);
            if (alpha > 0) for (int k = 0; k < 3; k++) c[k] = (unsigned)((c[k] * (255 - alpha) + sum[k]) / 255);
        }
        if (grey)
        {
            unsigned l = (c[0] * 77 + c[1] * 150 + c[2] * 29) >> 8;
            for (int k = 0; k < 3; k++) c[k] = (c[k] + 3 * l) * 5 / 32;
        }
        gb_dot((int)left + x, (int)top + y, OVL_RGBA(c[0], c[1], c[2], 255), 255);
    }
    wchar_t name[64] = L"";
    MultiByteToWideChar(CP_UTF8, 0, title, -1, name, 64);
    if (grey) CharUpperW(name);
    float wide = gb_line(name, 1, size, 0, 0, 0, 0, 0, 1), most = w - (grey ? 6 : 44) * s;
    if (wide > most) { size *= most / wide; wide = most; }
    if (grey) gb_line(name, 1, size, left + w / 2, top + h - size * 0.62f, 0, OVL_RGBA(225, 225, 225, 255), (int)(2 * s + 0.5f), 0);
    else gb_line(name, 1, size, left + w - 22 * s - wide, top + h - 32 * s, 1, OVL_RGBA(255, 255, 255, 255), (int)(4 * s + 0.5f), 0);
}

/* Returns 1 when `title` (what goes on; part: its share done, < 0 none) was said here. */
static int share_draw(float w, float h, const char *title, float part)
{
    static ShareView v;
    if (!mod_room_view(&v)) return 0;
    /* (the game's picture keeps 16:9 in the middle of the window) */
    float s = h / 1080 < w / 1920 ? h / 1080 : w / 1920, left = (w - 1920 * s) / 2, up = (h - 1080 * s) / 2;
    if (s <= 0) return 0;
    share_nhands = 0;
    for (int i = 0; i < 8; i++) if (v.hand[i].there)
    {
        share_hands[share_nhands].x = left + (960 + v.hand[i].x) * s; share_hands[share_nhands].y = up + (540 - v.hand[i].y) * s;
        share_hands[share_nhands].s = s; share_hands[share_nhands++].pose = v.hand[i].pose;
    }
    for (int i = 0; i < v.ntiles; i++)
        share_badge(left + (960 + v.tile[i].x + v.dx / 2 - 3) * s, up + (540 - v.tile[i].y - v.dy / 2 + 3) * s, v.dy * 0.33f * s, v.tile[i].status, 0);
    float cw = floorf(449 * s), ch = floorf(245 * s), lw = floorf(890 * s), lh = floorf(60 * s);
    int cards = 0, first[4];
    for (int i = 0; i < 4; i++) first[i] = v.card[i].preview ? cards++ : -1;
    const char *say = title ? title : v.msg;
    int pct = !title || part < 0 ? -1 : part > 1 ? 100 : (int)(part * 100);
    /* the others' fighters: as many tiles beside each other as the picture's width takes */
    float tw = floorf(v.dx * s + 0.5f), th = floorf(v.dy * s + 0.5f), wide = cards && cw > lw ? cw : lw;
    int across = tw > 0 && wide >= tw ? (int)(wide / tw) : 1;
    if (cards || say || v.nextra)
    {
        static char key[4096];
        static unsigned char face[SHARE_FACE_W * SHARE_FACE_H * 4];
        char line[260];
        snprintf(line, sizeof line, pct < 0 ? "%s" : "%s  %d%%", say ? say : "", pct);
        for (char *c = line; *c; c++) if (*c == '\n') *c = ' ';
        int at = snprintf(key, sizeof key, "room %.4f %.0f %.0f %u %s", s, tw, th, v.faces, line);
        for (int i = 0; i < 4; i++) at += snprintf(key + at, sizeof key - (size_t)at, "\n%s", v.card[i].preview ? v.card[i].name : "");
        for (int i = 0; i < v.nextra; i++) at += snprintf(key + at, sizeof key - (size_t)at, "\n%s", v.extra[i].name);
        float top = ch * (float)cards, tiles = top + lh;
        int made = gb_begin(key, wide, tiles + th * (float)((v.nextra + across - 1) / across));
        if (made > 0)
        {
            static const unsigned char COLOR[4][3] = {{186, 34, 62}, {30, 98, 200}, {206, 148, 16}, {28, 140, 84}}, TILE[3] = {90, 100, 130};
            memset(gb.px, 0, (size_t)gb.w * gb.h * 4);
            for (int i = 0; i < 4; i++) if (v.card[i].preview)
                share_card(mod_room_face(i, face) ? face : NULL, v.card[i].name, COLOR[i], 0, 0, ch * (float)first[i], cw, ch, 42 * s, s);
            for (int i = 0; i < v.nextra; i++)
                share_card(mod_room_extra_face(v.extra[i].ui, face) ? face : NULL, v.extra[i].name, TILE, 1, tw * (float)(i % across), tiles + th * (float)(i / across), tw - 1, th - 1, v.dy * 0.24f * s, s);
            if (say)
            {
                wchar_t t[260] = L"";
                gb_fill(0, top, lw, lh, GB_BLACK);
                gb_fill(3 * s, top + 3 * s, lw - 6 * s, lh - 6 * s, GB_PALE);
                if (pct >= 0) gb_fill(3 * s, top + lh - 11 * s, (lw - 6 * s) * (float)pct / 100, 8 * s, GB_ORANGE);
                MultiByteToWideChar(CP_UTF8, 0, line, -1, t, 259);
                float size = 32 * s, long_ = gb_line(t, 0, size, 0, 0, 0, 0, 0, 1), most = lw - 36 * s;
                if (long_ > most) size *= most / long_;
                gb_line(t, 0, size, lw / 2, top + lh / 2 - (pct >= 0 ? 3 * s : 0), 0, GB_BLACK, 0, 0);
            }
        }
        if (made >= 0)
        {
            for (int i = 0; i < 4; i++) if (v.card[i].preview)
                share_image(0, ch * (float)first[i], cw, ch, floorf(left + (9 + 457 * (float)i) * s), floorf(up + 691 * s));
            for (int i = 0; i < v.nextra; i++)
                share_image(tw * (float)(i % across), tiles + th * (float)(i / across), tw - 1, th - 1,
                            floorf(left + (960 + v.extra[i].x) * s - tw / 2 + 0.5f), floorf(up + (540 - v.extra[i].y) * s - th / 2 + 0.5f));
            if (say) share_image(0, top, lw, lh, floorf(left + 1000 * s), floorf(up + 6 * s));
        }
        else if (say)
        {   /* (no font: the menu's letters) */
            ovl_rect(left + 1000 * s, up + 6 * s, lw, lh, GB_BLACK);
            ovl_text(left + 1016 * s, up + 22 * s, 26 * s, OVL_RGBA(255, 255, 255, 255), line);
        }
    }
    for (int i = 0; i < v.nextra; i++)
        share_badge(left + (960 + v.extra[i].x + v.dx / 2 - 3) * s, up + (540 - v.extra[i].y - v.dy / 2 + 3) * s, v.dy * 0.33f * s, SHARE_MISSING, 1);
    for (int i = 0; i < 4; i++) if (v.card[i].status)
        share_badge(left + (453 + 457 * (float)i) * s, up + 695 * s, 48 * s, v.card[i].status, v.card[i].preview);
    return title != NULL;
}
