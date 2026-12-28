/* A name's own controls (hle_tag_controls.c has all of it but the drawing): the gears beside the names in a panel's list on the
 * character select, the window one opens - over the panels, under the fighters' icons, which stay in sight - and the same
 * window on the settings menu for a player without a name. Part of gpu_menu.c. */
#define TG_INK OVL_RGBA(32, 38, 44, 255)
#define TG_EDGE OVL_RGBA(34, 40, 46, 255)
#define TG_FACE OVL_RGBA(232, 233, 234, 255)
#define TG_CHIP_SIDE OVL_RGBA(196, 214, 222, 255)
#define TG_PICK OVL_RGBA(122, 30, 246, 255) /* (the game's Options purple) */
#define TG_PICK_LINE OVL_RGBA(141, 60, 250, 255)
#define TG_LINE OVL_RGBA(60, 214, 236, 255)
#define TG_YELLOW OVL_RGBA(255, 228, 20, 255)

static float noname_at[3]; /* (the window on the settings menu: its left, top, size of a unit) */

/* a box as the Controls screen's: light with a dark edge, purple with a yellow one while it is chosen */
static void tag_box(const TagBox *b, float ox, float oy, float k, int on)
{
    float x = ox + b->x * k, y = oy + b->y * k, w = b->w * k, h = b->h * k, r = 8 * k, e = 2 * k, size = 19 * k;
    if (on)
    {
        ovl_round(x - 5 * k, y - 5 * k, w + 10 * k, h + 10 * k, r + 5 * k, TG_YELLOW, TG_YELLOW);
        ovl_round(x - 1.5f * k, y - 1.5f * k, w + 3 * k, h + 3 * k, r + 1.5f * k, NIGHT, NIGHT);
        ovl_round(x + e, y + e, w - 2 * e, h - 2 * e, r - e, TG_PICK, TG_PICK);
        for (float a = x + r; a + 5 * k + h * 0.4f < x + w - r; a += 12 * k)
            plate(a, y + e, 5 * k, h - 2 * e, h * 0.4f, TG_PICK_LINE, TG_PICK_LINE);
    }
    else
    {
        ovl_round(x, y + 2 * k, w, h, r, OVL_RGBA(0, 0, 0, 60), OVL_RGBA(0, 0, 0, 60));
        ovl_round(x, y, w, h, r, TG_EDGE, TG_EDGE);
        ovl_round(x + e, y + e, w - 2 * e, h - 2 * e, r - e, b->on ? TG_CHIP_SIDE : TG_FACE, b->on ? TG_CHIP_SIDE : TG_FACE);
    }
    float ty = y + (h - size) / 2 - 1 * k;
    char l[64], v[64];
    snprintf(l, sizeof l, "%s", ui_text(b->label));
    snprintf(v, sizeof v, "%s", ui_text(b->value));
    if (b->kind == TB_BUTTON)
    { /* (the button on its chip, what it does beside it) */
        float cs = 15 * k, cw = ovl_text_w(cs, l) + 14 * k, side = 104 * k;
        if (cw < 26 * k)
            cw = 26 * k;
        if (cw > side - 10 * k)
        {
            cs *= (side - 10 * k) / cw;
            cw = side - 10 * k;
        }
        if (!on)
            ovl_round(x + e, y + e, side - e, h - 2 * e, r - e, TG_CHIP_SIDE, TG_CHIP_SIDE);
        ovl_round(x + (side - cw) / 2, y + 5 * k, cw, h - 10 * k, 6 * k, NIGHT, NIGHT);
        ovl_letter_shadow(0);
        ovl_text(x + (side - ovl_text_w(cs, l)) / 2, y + (h - cs) / 2 - 1 * k, cs, SNOW, l);
        ovl_letter_shadow(1);
        float room = w - side - 10 * k, vw = ovl_text_w(size, v), vs = vw > room ? size * room / vw : size;
        float vx = x + side + (w - side - ovl_text_w(vs, v)) / 2;
        if (on)
            edged(vx, y + (h - vs) / 2 - 1 * k, vs, 1.5f * k, SNOW, v);
        else
            ovl_text(vx, y + (h - vs) / 2 - 1 * k, vs, TG_INK, v);
        return;
    }
    if (b->kind == TB_SWITCH)
    {
        char t[140];
        snprintf(t, sizeof t, "%s: %s", l, v);
        snprintf(l, sizeof l, "%s", t);
    }
    float room = w - 12 * k, tw = ovl_text_w(size, l), ts = tw > room ? size * room / tw : size, tx = x + (w - ovl_text_w(ts, l)) / 2;
    ty = y + (h - ts) / 2 - 1 * k;
    if (on)
        edged(tx, ty, ts, 1.5f * k, SNOW, l);
    else
        ovl_text(tx, ty, ts, TG_INK, l);
}
static void tag_line(float ox, float oy, float k, float x0, float y0, float x1, float y1) /* (level, or straight up and down) */
{
    float x = (x0 < x1 ? x0 : x1), y = (y0 < y1 ? y0 : y1), w = fabsf(x1 - x0), h = fabsf(y1 - y0);
    ovl_rect(ox + (x - 1) * k, oy + (y - 1) * k, (w + 2) * k, (h + 2) * k, TG_LINE);
}
static void tag_gear(float x, float y, float size, unsigned color)
{
    if (ovl_icon(OVL_ICON_GEAR, x - size / 2, y - size / 2, size, size, color))
        return;
    ovl_dot(x, y, size * 0.36f, color); /* (no icons of the game's: one of plain shapes) */
    for (int i = 0; i < 4; i++)
    {
        float a = 0.7853982f * (float)i, c = cosf(a) * size, d = sinf(a) * size;
        const float p[8] = {x - c * .5f + d * .09f, y - d * .5f - c * .09f, x + c * .5f + d * .09f, y + d * .5f - c * .09f,
                            x + c * .5f - d * .09f, y + d * .5f + c * .09f, x - c * .5f - d * .09f, y - d * .5f + c * .09f};
        ovl_quad_soft(p, color);
    }
    ovl_dot(x, y, size * 0.15f, NIGHT);
}
/* the sticks and buttons on the controller, the one chosen (or whose list is open) lit; places from its middle */
static void tag_pad(const TagView *v, float cx, float cy, float k)
{
    static const struct
    {
        const char *name;
        float x, y, r;
    } P[TC_TYPES][12] = {
        {{"", -70, -22, 14}, {"X", 66, -36, 7}, {"Y", 50, -22, 7}, {"A", 82, -22, 7}, {"B", 66, -8, 7}, {"Right stick", 34, 8, 14}, {"D-pad", -34, 8, 0}, {"ZL", -58, -80, 9}, {"L", -78, -68, 8}, {"ZR", 58, -80, 9}, {"R", 78, -68, 8}, {0}},
        {{"", -66, -30, 15}, {"A", 66, -26, 11}, {"B", 46, -12, 7}, {"X", 86, -30, 7}, {"Y", 60, -46, 7}, {"C-stick", 36, 28, 13}, {"D-pad", -36, 28, 0}, {"L", -66, -74, 9}, {"R", 66, -74, 9}, {"Z", 88, -62, 6}, {0}},
        {{"", -72, 4, 18}, {"Up", 40, -18, 9}, {"Left", 18, 4, 9}, {"Right", 62, 4, 9}, {"Down", 40, 26, 9}, {"SL", -58, -57, 10}, {"SR", 58, -57, 10}, {"L / R", -112, 24, 8}, {"ZL / ZR", -112, 36, 8}, {0}}};
    const unsigned DIM_ = OVL_RGBA(92, 98, 108, 255), HOT = OVL_RGBA(255, 122, 20, 255);
    const char *lit = v->over < v->n ? v->over_what : v->sel >= 0 && v->box[v->sel].kind == TB_BUTTON ? v->box[v->sel].label : "-";
    for (int i = 0; i < 12 && P[v->type][i].name; i++)
    {
        const char *n = P[v->type][i].name;
        float x = cx + P[v->type][i].x * k, y = cy + P[v->type][i].y * k, r = P[v->type][i].r * k;
        if (!strcmp(n, "D-pad"))
        {
            int which = strncmp(lit, "D-pad", 5) ? 0 : !strcmp(lit + 5, " up") ? 1 : !strcmp(lit + 5, " side") ? 2 : 3;
            ovl_rect(x - 4 * k, y - 13 * k, 8 * k, 26 * k, DIM_);
            ovl_rect(x - 13 * k, y - 4 * k, 26 * k, 8 * k, which == 2 ? HOT : DIM_);
            ovl_rect(x - 4 * k, y - 4 * k, 8 * k, 8 * k, DIM_);
            if (which == 1 || which == 3)
                ovl_rect(x - 4 * k, which == 1 ? y - 13 * k : y + 4 * k, 8 * k, 9 * k, HOT);
            continue;
        }
        int on = n[0] && !strcmp(n, lit);
        if (P[v->type][i].y < -54 || strchr(n, '/')) /* (a shoulder button: shown while it is the one) */
        {
            if (on)
                ovl_round(x - 20 * k, y - 6 * k, 40 * k, 12 * k, 6 * k, HOT, HOT);
            continue;
        }
        ovl_dot(x, y, r, on ? HOT : DIM_);
        if (r > 12 * k)
            ovl_dot(x, y, r - 4 * k, OVL_RGBA(58, 62, 70, 255));
    }
}
static void tag_window(const TagView *v, float ox, float oy, float k)
{
    float w = TC_W * k, h = TC_H * k;
    ovl_rect(ox + 5 * k, oy + 5 * k, w, h, OVL_RGBA(0, 0, 0, 90));
    ovl_rect(ox - 3 * k, oy - 3 * k, w + 6 * k, h + 6 * k, NIGHT);
    ovl_fade(ox, oy, w, h, OVL_RGBA(226, 230, 236, 255), OVL_RGBA(178, 204, 238, 255));
    const float head[8] = {ox, oy, ox + 424 * k, oy, ox + 410 * k, oy + 46 * k, ox, oy + 46 * k};
    ovl_quad_soft(head, NIGHT);
    tag_gear(ox + 26 * k, oy + 23 * k, 28 * k, SNOW);
    ovl_game_font(1);
    {
        char t[120];
        snprintf(t, sizeof t, ui_text("%s's Buttons"), !strcmp(v->name, "No Name") ? ui_text("No Name") : v->name);
        float size = 25 * k, tw = ovl_text_w(size, t);
        if (tw > 352 * k)
            size *= 352 * k / tw;
        ovl_text(ox + 48 * k, oy + 23 * k - size / 2 - 1 * k, size, SNOW, t);
    }
    /* the controller, the game's picture of it, and a line to each side's buttons as the Controls screen has */
    static const int PADS[TC_TYPES] = {OVL_ICON_PAD_PRO, OVL_ICON_PAD_GC, OVL_ICON_PAD_JOY};
    int joy = v->type == TC_JOY;
    tag_line(ox, oy, k, 264, 86, 330, 86);
    tag_line(ox, oy, k, 330, 86, 330, 104);
    tag_line(ox, oy, k, 530, 86, 596, 86);
    tag_line(ox, oy, k, 530, 86, 530, 104);
    tag_line(ox, oy, k, 264, joy ? 176 : 194, 356, joy ? 176 : 194);
    tag_line(ox, oy, k, 498, 178, 596, 178);
    if (!joy)
        tag_line(ox, oy, k, 430, 190, 430, 232);
    if (!ovl_icon(PADS[v->type], ox + 296 * k, oy + 60 * k, 268 * k, 164 * k, OVL_RGBA(38, 40, 44, 255)))
    {
        ovl_round(ox + 316 * k, oy + 90 * k, 228 * k, 104 * k, 50 * k, OVL_RGBA(38, 40, 44, 255), OVL_RGBA(38, 40, 44, 255));
    }
    tag_pad(v, ox + 430 * k, oy + 142 * k, k);
    int list = v->over < v->n;
    for (int i = 0; i < v->over; i++)
        if (i != v->sel)
            tag_box(&v->box[i], ox, oy, k, 0);
    if (v->sel >= 0 && v->sel < v->over)
        tag_box(&v->box[v->sel], ox, oy, k, 1);
    /* the foot: how it is used, or what no button does */
    ovl_rect(ox, oy + 354 * k, w, 42 * k, NIGHT);
    ovl_game_font(3);
    {
        char t[260];
        int bad = v->missing[0] != 0;
        if (bad)
        {
            char names[200] = "", one[96];
            snprintf(one, sizeof one, "%s", v->missing);
            for (char *p = strtok(one, ","); p; p = strtok(NULL, ","))
            {
                while (*p == ' ')
                    p++;
                snprintf(names + strlen(names), sizeof names - strlen(names), "%s%s", names[0] ? ", " : "", ui_text(p));
            }
            snprintf(t, sizeof t, ui_text("No button on this controller does: %s"), names);
        }
        else
            snprintf(t, sizeof t, "%s", ui_text("A: change    L / R: another controller    B: done. Changes count at once."));
        float size = 19 * k, tw = ovl_text_w(size, t);
        if (tw > w - 24 * k)
            size *= (w - 24 * k) / tw;
        ovl_text(ox + (w - ovl_text_w(size, t)) / 2, oy + 375 * k - size / 2, size, bad ? OVL_RGBA(255, 205, 80, 255) : SNOW, t);
    }
    if (list)
    { /* (what the button may do) */
        int rows = (v->n - v->over + 1) / 2;
        float lx = ox + (TC_W / 2 - 230) * k, ly = oy + 58 * k, lw = 460 * k, lh = (float)(56 + 38 * rows) * k;
        ovl_rect(ox, oy, w, h, OVL_RGBA(0, 0, 0, 120));
        ovl_rect(lx - 3 * k, ly - 3 * k, lw + 6 * k, lh + 6 * k, NIGHT);
        ovl_rect(lx, ly, lw, lh, OVL_RGBA(218, 224, 232, 255));
        ovl_rect(lx, ly, lw, 36 * k, NIGHT);
        ovl_game_font(1);
        char t[80];
        snprintf(t, sizeof t, "%s", ui_text(v->over_what));
        ovl_text(lx + (lw - ovl_text_w(22 * k, t)) / 2, ly + 6 * k, 22 * k, SNOW, t);
        for (int i = v->over; i < v->n; i++)
            if (i != v->sel)
                tag_box(&v->box[i], ox, oy, k, 0);
        if (v->sel >= v->over)
            tag_box(&v->box[v->sel], ox, oy, k, 1);
    }
    ovl_game_font(2);
}
/* over the character select, the menu closed */
static void tags_draw(float w, float h, float s)
{
    TagGear g[48];
    static TagView v;
    int n = tagc_gears(g, 48);
    if (n)
        ovl_game_font(1);
    for (int i = 0; i < n; i++)
    {
        float z = g[i].size * s, x = w / 2 + g[i].x * s, y = h / 2 - g[i].y * s, e = z * 0.06f;
        if (g[i].lit)
            ovl_round(x - z / 2 - 2.4f * e, y - z / 2 - 2.4f * e, z + 4.8f * e, z + 4.8f * e, z * 0.2f, OVL_RGBA(255, 40, 40, 255), OVL_RGBA(255, 40, 40, 255));
        ovl_round(x - z / 2, y - z / 2, z, z, z * 0.16f, NIGHT, NIGHT);
        ovl_round(x - z / 2 + e, y - z / 2 + e, z - 2 * e, z - 2 * e, z * 0.12f, g[i].lit ? TG_YELLOW : TG_FACE, g[i].lit ? TG_YELLOW : TG_FACE);
        tag_gear(x, y, z * 0.72f, TG_INK);
    }
    if (tagc_view(&v) == 1)
    {
        float half = w / 2 / s - TC_W / 2 - 6, x = v.x < -half ? -half : v.x > half ? half : v.x;
        tag_window(&v, w / 2 + (x - TC_W / 2) * s, h / 2 + 132 * s, s);
    }
    ovl_game_font(0);
}
/* ---- on the settings menu --------------------------------------------------------------------------- */
static void noname_draw(float w, float h, float s)
{
    static TagView v;
    float k = 1.45f * s;
    if ((TC_W + 40) * k > w)
        k = w / (TC_W + 40);
    if (tagc_view(&v) != 2)
        return;
    ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, 150));
    noname_at[0] = (w - TC_W * k) / 2;
    noname_at[1] = (h - TC_H * k) / 2;
    noname_at[2] = k;
    tag_window(&v, noname_at[0], noname_at[1], k);
}
static int noname_point(float *x, float *y)
{
    LONG at = mouse_at;
    if (at == -1 || noname_at[2] <= 0)
        return 0;
    *x = ((float)((u32)at >> 16) / 65534.0f * draw_w - noname_at[0]) / noname_at[2];
    *y = ((float)((u32)at & 0xffff) / 65534.0f * draw_h - noname_at[1]) / noname_at[2];
    return 1;
}
static void noname_over(void)
{
    if (!tagc_is_open())
        page = P_PADS;
}
static void noname_hover(void)
{
    float x, y;
    if (noname_point(&x, &y))
        tagc_point(x, y);
}
static void noname_mouse(int v)
{
    float x, y;
    if (v == MENU_MOUSE_LEFT && noname_point(&x, &y))
        tagc_click(x, y);
    else if (v == MENU_MOUSE_RIGHT)
        tagc_key(TC_KEY_BACK);
    noname_over();
}
static void noname_event(int ev, unsigned ch)
{
    int k = ev == EV_UP ? TC_KEY_UP : ev == EV_DOWN ? TC_KEY_DOWN : ev == EV_LEFT ? TC_KEY_LEFT : ev == EV_RIGHT ? TC_KEY_RIGHT
            : ev == EV_A || ev == EV_ENTER || (ev == EV_CHAR && ch == ' ') ? TC_KEY_OK
            : ev == EV_B || ev == EV_BKSP || ev == EV_ESC ? TC_KEY_BACK
            : ev == EV_PREV || (ev == EV_CHAR && (ch == 'q' || ch == 'Q')) ? TC_KEY_PREV
            : ev == EV_NEXT || (ev == EV_CHAR && (ch == 'e' || ch == 'E')) ? TC_KEY_NEXT : -1;
    if (k >= 0)
        tagc_key(k);
    noname_over();
}
