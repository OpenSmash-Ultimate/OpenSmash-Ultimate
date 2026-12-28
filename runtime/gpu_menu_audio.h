/* The settings menu's Audio page as drawn (gpu_menu.c includes it): laid out as the game's own Options > Sound - each row a
 * picture and a name on a slanted plate, a bar from blue to pink with its handle, the number at the right; the
 * equalization three buttons. Its pictures are the player's own game's (tools/menu_skin.py); without them the names alone. */

/* The number being typed: highlighted whole until a digit takes its place, then with a caret after it. */
static void typed_text(float x, float y, float size, float s)
{
    char t[24];
    int all = edit_all && edit_buf[0];
    ovl_game_font(1);
    float w = ovl_text_w(size, edit_buf[0] ? edit_buf : "0"), caret = GetTickCount64() / 500 % 2 ? 0 : 3 * s;
    ovl_rect(x - 8 * s, y - 2 * s, w + 18 * s, size + 8 * s, all ? OVL_RGBA(38, 108, 236, 255) : NIGHT);
    if (all)
        caret = 0;
    snprintf(t, sizeof t, "%s", edit_buf);
    ovl_letter_shadow(0);
    ovl_text(x, y, size, OVL_RGBA(255, 255, 255, 255), t);
    ovl_letter_shadow(1);
    if (caret > 0)
        ovl_rect(x + (edit_buf[0] ? w : 0) + 3 * s, y + 2 * s, caret, size, SUN);
    ovl_game_font(2);
}

static void audio_row(const Row *r, float x, float y, float w, float h, float s, int on, int over)
{
    static const struct { int id, icon; } ICONS[] = {{R_SND_MUSIC, OVL_ICON_MUSIC}, {R_SND_EFFECTS, OVL_ICON_EFFECTS}, {R_SND_VOICES, OVL_ICON_VOICES},
                                                     {R_SND_EQ, OVL_ICON_EQ}, {R_VOLUME, OVL_ICON_LOUD}};
    const unsigned white = OVL_RGBA(255, 255, 255, 255), slate = OVL_RGBA(66, 76, 82, 255), track = OVL_RGBA(150, 158, 162, 255);
    float e = on ? 4 * s : 3 * s, plate_w = 430 * s < w * 0.36f ? 430 * s : w * 0.36f, num_w = 124 * s, size = 38 * s, ty = y + (h - size) / 2 - 2 * s;
    if (on)
        wave_frame(x - 5 * s, y - 5 * s, w + 10 * s, h + 10 * s);
    else
        ovl_rect(x + 3 * s, y + 3 * s, w, h, OVL_RGBA(0, 0, 0, 34));
    ovl_rect(x, y, w, h, on ? NIGHT : EDGE);
    ovl_rect(x + e, y + e, w - 2 * e, h - 2 * e, over && !on ? FACE_OVER : FACE);
    { /* the name's plate */
        const float q[8] = {x + e, y + e, x + plate_w + 22 * s, y + e, x + plate_w - 22 * s, y + h - e, x + e, y + h - e};
        ovl_quad_soft(q, on ? SEA : slate);
        int icon = -1;
        for (u32 i = 0; i < sizeof ICONS / sizeof *ICONS; i++)
            if (ICONS[i].id == r->id)
                icon = ICONS[i].icon;
        int has = icon >= 0 && ovl_icon(icon, x + 20 * s, y + 13 * s, 52 * s, h - 26 * s, white);
        float lx = x + (has ? 90 : 26) * s, ls = size, room = plate_w - 30 * s - (lx - x);
        ovl_game_font(1);
        while (ls > 18 * s && ovl_text_w(ls, r->label) > room)
            ls -= s;
        edged(lx, y + (h - ls) / 2 - 2 * s, ls, 2 * s, white, r->label);
        ovl_game_font(2);
    }
    Hit *t = hit_add(x, y - 4 * s, w, h + 8 * s, HIT_ROW, r->id, 0);
    snprintf(t->label, sizeof t->label, "%s", r->label);
    float in0 = x + plate_w + 40 * s;
    if (r->id == R_SND_EQ)
    {
        float gap = 14 * s, bw = (x + w - 26 * s - in0 - 2 * gap) / 3, bh = h - 26 * s;
        for (int i = 0; i < 3; i++)
        {
            int is = game_audio_get(GAME_AUDIO_EQ) == i;
            float bx = in0 + (float)i * (bw + gap), by = y + 13 * s, ns = 30 * s;
            const char *name = ui_text(EQ_NAMES[i]);
            ovl_rect(bx, by, bw, bh, is ? NIGHT : track);
            ovl_rect(bx + 3 * s, by + 3 * s, bw - 6 * s, bh - 6 * s, is ? SUN : FACE_SIDE);
            ovl_game_font(1);
            while (ns > 14 * s && ovl_text_w(ns, name) > bw - 20 * s)
                ns -= s;
            ovl_letter_shadow(0);
            ovl_text(bx + (bw - ovl_text_w(ns, name)) / 2, by + (bh - ns) / 2 - s, ns, is ? NIGHT : INK_SOFT, name);
            ovl_letter_shadow(1);
            ovl_game_font(2);
            Hit *b = hit_add(bx, by - 4 * s, bw, bh + 8 * s, HIT_EQ, r->id, i);
            snprintf(b->label, sizeof b->label, "%s", r->label);
        }
        return;
    }
    /* the number, on its own slanted end */
    float nx = x + w - num_w;
    {
        const float q[8] = {nx + 14 * s, y + e, x + w - e, y + e, x + w - e, y + h - e, nx - 14 * s, y + h - e};
        ovl_quad_soft(q, on ? NIGHT : FACE_SIDE);
        ovl_game_font(1);
        float tw = ovl_text_w(size, r->value), tx = x + w - 24 * s - tw;
        if (editing == r->id)
            typed_text(x + w - 28 * s - ovl_text_w(size, edit_buf[0] ? edit_buf : "0"), ty, size, s);
        else if (on)
            edged(tx, ty, size, 1.8f * s, white, r->value);
        else
            ovl_text(tx, ty, size, INK, r->value);
        ovl_game_font(2);
    }
    /* the bar */
    float b0 = in0 + 62 * s, b1 = nx - 96 * s, bh = 22 * s, by = y + (h - bh) / 2, u = (float)typed_get(r->id) / 100;
    if (editing == r->id && edit_buf[0])
        u = (float)(atoi(edit_buf) > 100 ? 100 : atoi(edit_buf)) / 100;
    ovl_icon(OVL_ICON_QUIET, b0 - 54 * s, y + 22 * s, 34 * s, h - 44 * s, OVL_RGBA(40, 150, 240, 255));
    ovl_icon(OVL_ICON_LOUD, b1 + 18 * s, y + 18 * s, 46 * s, h - 36 * s, OVL_RGBA(232, 56, 96, 255));
    ovl_rect(b0 - 2 * s, by - 2 * s, b1 - b0 + 4 * s, bh + 4 * s, track);
    ovl_rect(b0, by, b1 - b0, bh, OVL_RGBA(198, 204, 208, 255));
    float hx = b0 + (b1 - b0) * u;
    if (hx > b0)
    { /* (blue at the left end, pink where the handle is) */
        const float q[8] = {b0, by, hx, by, hx, by + bh, b0, by + bh};
        ovl_quad_grad(q, OVL_RGBA(44, 172, 255, 255), OVL_RGBA(232, 62, 236, 255));
    }
    float kw = (on ? 18 : 12) * s, kh = (on ? 48 : 42) * s;
    ovl_rect(hx - kw / 2, y + (h - kh) / 2, kw, kh, OVL_RGBA(30, 34, 38, 255));
    if (on)
        ovl_rect(hx - kw / 2 + 4 * s, y + (h - kh) / 2 + 4 * s, kw - 8 * s, kh - 8 * s, SUN);
    Hit *b = hit_add(b0 - 14 * s, y - 2 * s, b1 - b0 + 28 * s, h + 4 * s, HIT_BAR, r->id, 0);
    snprintf(b->label, sizeof b->label, "%s", r->label);
    b->value_x = b0;
    b->value_mid = b1;
}
