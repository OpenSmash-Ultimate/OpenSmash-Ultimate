/* The private room's marks, previews and line of text on the character select. In gpu_menu.c alone, after gpu_game_box.h: the
 * overlay has one picture a frame, so the cards and the line are one picture (gb), and what goes on (a download) is said in
 * that line instead of in the box at the bottom. */
#pragma once

static void share_badge(float right, float y, float d, int status, int receive)
{
    unsigned ink = OVL_RGBA(20, 22, 31, 255);
    unsigned fill = status == SHARE_CHECKING ? OVL_RGBA(172, 182, 194, 245) : status == SHARE_DIFFERENT ? OVL_RGBA(255, 177, 36, 255) : OVL_RGBA(67, 221, 255, 255);
    float x = right - d, u = d / 16;
    ovl_rect(x, y, d, d, ink);
    ovl_rect(x + u, y + u, d - 2 * u, d - 2 * u, fill);
    if (status == SHARE_DIFFERENT)
    {
        ovl_rect(x + 7 * u, y + 3 * u, 2 * u, 6 * u, ink);
        ovl_rect(x + 7 * u, y + 11 * u, 2 * u, 2 * u, ink);
    }
    else if (status == SHARE_CHECKING)
        for (int i = 0; i < 3; i++) ovl_rect(x + (float)(3 + 4 * i) * u, y + 7 * u, 2 * u, 2 * u, ink);
    else
    {   /* an arrow up from a tray (they need yours), or down into it (you need theirs) */
        for (int i = 0; i < 5; i++) ovl_rect(x + (float)(7 - i) * u, y + (float)(receive ? 10 - i : 3 + i) * u, (float)(2 + 2 * i) * u, u, ink);
        ovl_rect(x + 7 * u, y + (receive ? 3 : 7) * u, 2 * u, 4 * u, ink);
        ovl_rect(x + 3 * u, y + 12 * u, 10 * u, 1.5f * u, ink);
    }
}

/* a card's picture: the player's colour, the fighter over it (smoothly made larger), the name as the game writes it */
static void share_card(const ShareView *v, int seat, float top, float w, float h, float s)
{
    static const unsigned char COLOR[4][3] = {{186, 34, 62}, {30, 98, 200}, {206, 148, 16}, {28, 140, 84}};
    static unsigned char face[SHARE_FACE_W * SHARE_FACE_H * 4];
    int there = mod_room_face(seat, face), W = (int)w, H = (int)h;
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
    {
        unsigned c[3], a = 0;
        int light = x - y > W / 3 ? 60 : 0;
        for (int k = 0; k < 3; k++) { int t = COLOR[seat][k] + light + 30 * x / W; c[k] = (unsigned)(t > 255 ? 255 : t); }
        if (there)
        {
            float fx = ((float)x + 0.5f) * SHARE_FACE_W / w - 0.5f, fy = ((float)y + 0.5f) * SHARE_FACE_H / h - 0.5f;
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
        gb_dot(x, (int)top + y, OVL_RGBA(c[0], c[1], c[2], 255), 255);
    }
    wchar_t name[64] = L"";
    MultiByteToWideChar(CP_UTF8, 0, v->card[seat].name, -1, name, 64);
    float size = 42 * s, wide = gb_line(name, 1, size, 0, 0, 0, 0, 0, 1), most = w - 44 * s;
    if (wide > most) { size *= most / wide; wide = most; }
    gb_line(name, 1, size, w - 22 * s - wide, top + h - 32 * s, 1, OVL_RGBA(255, 255, 255, 255), (int)(4 * s + 0.5f), 0);
}

/* Returns 1 when `title` (what goes on; part: its share done, < 0 none) was said here. */
static int share_draw(float w, float h, const char *title, float part)
{
    static ShareView v;
    if (!mod_room_view(&v)) return 0;
    /* (the game's picture keeps 16:9 in the middle of the window) */
    float s = h / 1080 < w / 1920 ? h / 1080 : w / 1920, left = (w - 1920 * s) / 2, up = (h - 1080 * s) / 2;
    if (s <= 0) return 0;
    for (int i = 0; i < v.ntiles; i++)
        share_badge(left + (960 + v.tile[i].x + v.dx / 2 - 3) * s, up + (540 - v.tile[i].y - v.dy / 2 + 3) * s, v.dy * 0.33f * s, v.tile[i].status, 0);
    float cw = floorf(449 * s), ch = floorf(245 * s), lw = floorf(890 * s), lh = floorf(60 * s);
    int cards = 0, first[4];
    for (int i = 0; i < 4; i++) first[i] = v.card[i].preview ? cards++ : -1;
    const char *say = title ? title : v.msg;
    int pct = !title || part < 0 ? -1 : part > 1 ? 100 : (int)(part * 100);
    if (cards || say)
    {
        char key[900], line[260];
        snprintf(line, sizeof line, pct < 0 ? "%s" : "%s  %d%%", say ? say : "", pct);
        for (char *c = line; *c; c++) if (*c == '\n') *c = ' ';
        int at = snprintf(key, sizeof key, "room %.4f %u %s", s, v.faces, line);
        for (int i = 0; i < 4; i++) at += snprintf(key + at, sizeof key - (size_t)at, "\n%s", v.card[i].preview ? v.card[i].name : "");
        float top = ch * (float)cards;
        int made = gb_begin(key, cards && cw > lw ? cw : lw, top + lh);
        if (made > 0)
        {
            memset(gb.px, 0, (size_t)gb.w * gb.h * 4);
            for (int i = 0; i < 4; i++) if (v.card[i].preview) share_card(&v, i, ch * (float)first[i], cw, ch, s);
            if (say)
            {
                wchar_t t[260] = L"";
                gb_fill(0, top, lw, lh, GB_BLACK);
                gb_fill(3 * s, top + 3 * s, lw - 6 * s, lh - 6 * s, GB_PALE);
                if (pct >= 0) gb_fill(3 * s, top + lh - 11 * s, (lw - 6 * s) * (float)pct / 100, 8 * s, GB_ORANGE);
                MultiByteToWideChar(CP_UTF8, 0, line, -1, t, 259);
                float size = 32 * s, wide = gb_line(t, 0, size, 0, 0, 0, 0, 0, 1), most = lw - 36 * s;
                if (wide > most) size *= most / wide;
                gb_line(t, 0, size, lw / 2, top + lh / 2 - (pct >= 0 ? 3 * s : 0), 0, GB_BLACK, 0, 0);
            }
        }
        if (made >= 0)
        {
            for (int i = 0; i < 4; i++) if (v.card[i].preview)
                ovl_image_tint(gb.px, gb.w, gb.h, gb.version, 0, ch * (float)first[i], cw, ch, left + (9 + 457 * (float)i) * s, up + 691 * s, cw, ch, 0xFFFFFFFFu, 0);
            if (say) ovl_image_tint(gb.px, gb.w, gb.h, gb.version, 0, top, lw, lh, left + 1000 * s, up + 6 * s, lw, lh, 0xFFFFFFFFu, 0);
        }
        else if (say)
        {   /* (no font: the menu's letters) */
            ovl_rect(left + 1000 * s, up + 6 * s, lw, lh, GB_BLACK);
            ovl_text(left + 1016 * s, up + 22 * s, 26 * s, OVL_RGBA(255, 255, 255, 255), line);
        }
    }
    for (int i = 0; i < 4; i++) if (v.card[i].status)
        share_badge(left + (453 + 457 * (float)i) * s, up + 695 * s, 48 * s, v.card[i].status, v.card[i].preview);
    return title != NULL;
}
