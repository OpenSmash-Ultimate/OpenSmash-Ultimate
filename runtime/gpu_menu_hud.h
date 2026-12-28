/* The settings menu's page of the frame rate display (gpu_menu.c includes it; the display itself is gpu_overlay.c's hud): it
 * is drawn over the game with the display live beside it. The mouse drags the display anywhere, any of its corners makes it
 * bigger or smaller, and the corner of its graph sizes the graph alone; the rows do the same without a mouse. Everything
 * holds at once and is saved as it changes. And the main menu's NEWS tab's setting: always there, once for each news, off. */
static struct { int kind, cx, cy; float px, py; HudBox box, graph; HudCfg was; } hud_grab; /* (kind: 0 nothing, 1 moved, 2 a corner, 3 the graph's) */
static int hud_near;                       /* (what is under the pointer: the same kinds) */
static int hud_panel_right = 1;            /* (the rows' side: away from the display) */
static HudBox hud_panel;

static const float HUD_AT[6][2] = {{0, 0}, {0.5f, 0}, {1, 0}, {0, 1}, {0.5f, 1}, {1, 1}};
static const char *const HUD_AT_NAMES[7] = {"top left", "top middle", "top right", "bottom left", "bottom middle", "bottom right", "where you put it"};
static int hud_where(void)
{
    for (int i = 0; i < 6; i++)
        if (fabsf(hud_cfg.x - HUD_AT[i][0]) < 0.002f && fabsf(hud_cfg.y - HUD_AT[i][1]) < 0.002f)
            return i;
    return 6;
}
static float hud_held(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }

static int hud_point(float *x, float *y) /* (the pointer in the picture's pixels) */
{
    LONG at = mouse_at;
    if (at == -1 || draw_h <= 0)
        return 0;
    *x = (float)((u32)at >> 16) / 65534.0f * draw_w;
    *y = (float)((u32)at & 0xFFFF) / 65534.0f * draw_h;
    return 1;
}
static int hud_in(const HudBox *b, float x, float y) { return x >= b->x && x < b->x + b->w && y >= b->y && y < b->y + b->h; }
/* what of the display the pointer is on: 3 its graph's corner, 2 a corner of its own, 1 the rest of it, 0 none of it */
static int hud_part(float x, float y, int *cx, int *cy)
{
    HudBox b, g;
    float r = 14 * draw_h / 1080;
    if (!hud_boxes(&b, &g))
        return 0;
    int part = 0; /* (the nearest one within reach; along a small one's middle there is none, for it to be moved by) */
    float best = 1e9f;
    if (g.w > 0 && fabsf(x - (g.x + g.w)) <= r && fabsf(y - (g.y + g.h)) <= r)
    {
        part = 3;
        best = fabsf(x - (g.x + g.w)) + fabsf(y - (g.y + g.h));
    }
    for (int k = 0; k < 4 && !(x > b.x + b.w / 3 && x < b.x + b.w * 2 / 3); k++)
    {
        float dx = fabsf(x - (k & 1 ? b.x + b.w : b.x)), dy = fabsf(y - (k & 2 ? b.y + b.h : b.y));
        if (dx <= r && dy <= r && dx + dy < best)
        {
            *cx = k & 1 ? 1 : -1;
            *cy = k & 2 ? 1 : -1;
            part = 2;
            best = dx + dy;
        }
    }
    if (part)
        return part;
    return hud_in(&b, x, y);
}
static float hud_stop(float v, float at, float room) { return fabsf(v - at) < room ? at : v; }
static int hud_hover(void) /* (the pointer moved; 1: it is the display's, or is holding it) */
{
    float x, y;
    int cx = 1, cy = 1;
    if (!hud_point(&x, &y))
        return hud_grab.kind != 0;
    if (hud_grab.kind == 1)
    { /* (held for a bit at the picture's edges and middle; Ctrl held: free) */
        float nx = hud_grab.box.x + x - hud_grab.px, ny = hud_grab.box.y + y - hud_grab.py, w, h, e = 8, stick = GetAsyncKeyState(VK_CONTROL) & 0x8000 ? 0 : 14 * draw_h / 1080;
        hud_size(&w, &h);
        nx = hud_stop(hud_stop(hud_stop(nx, (draw_w - w) / 2, stick), e, stick), draw_w - e - w, stick);
        ny = hud_stop(hud_stop(hud_stop(ny, (draw_h - h) / 2, stick), e, stick), draw_h - e - h, stick);
        hud_put(nx, ny);
        return 1;
    }
    if (hud_grab.kind == 2)
    { /* (the corner across from the one held stays; along the line between them) */
        const HudBox *b = &hud_grab.box;
        float ox = hud_grab.cx > 0 ? b->x : b->x + b->w, oy = hud_grab.cy > 0 ? b->y : b->y + b->h, dx = b->w * (float)hud_grab.cx, dy = b->h * (float)hud_grab.cy;
        float hx = x - hud_grab.px + dx, hy = y - hud_grab.py + dy, k = (hx * dx + hy * dy) / (dx * dx + dy * dy), w, h;
        float most = fminf((draw_w - 16) / b->w, (draw_h - 16) / b->h);
        k = hud_held(k, 0.02f, most > 0.02f ? most : 0.02f);
        hud_cfg.scale = hud_held(hud_grab.was.scale * k, HUD_SCALE_MIN, HUD_SCALE_MAX);
        hud_size(&w, &h);
        hud_put(hud_grab.cx > 0 ? ox : ox - w, hud_grab.cy > 0 ? oy : oy - h);
        return 1;
    }
    if (hud_grab.kind == 3)
    { /* (the display's own top left corner stays) */
        const HudBox *g = &hud_grab.graph;
        float S = hud_cfg.scale, w = (g->w + x - hud_grab.px) / S, h = (g->h + y - hud_grab.py) / S;
        hud_cfg.gw = floorf(hud_held(w, HUD_GW_MIN, fminf(HUD_GW_MAX, (draw_w - 16) / S - 16)));
        hud_cfg.gh = floorf(hud_held(h, HUD_GH_MIN, fminf(HUD_GH_MAX, (draw_h - 16 - (hud_grab.box.h - g->h)) / S)));
        hud_put(hud_grab.box.x, hud_grab.box.y);
        return 1;
    }
    hud_near = hud_in(&hud_panel, x, y) ? 0 : hud_part(x, y, &cx, &cy);
    InterlockedExchange(&pointer_shape, hud_near == 1 ? 3 : hud_near == 3 ? 1 : hud_near == 2 ? (cx * cy > 0 ? 1 : 2) : 0);
    return hud_near != 0;
}
static int hud_mouse(int v) /* (1: it was this page's) */
{
    float x, y;
    if (page != P_HUD)
        return 0;
    if (v == MENU_MOUSE_LEFT_UP)
    {
        if (hud_grab.kind)
        {
            hud_hover();
            hud_grab.kind = 0;
            hud_save();
            hud_hover();
        }
        return 1;
    }
    if (v != MENU_MOUSE_LEFT || !hud_point(&x, &y) || hud_in(&hud_panel, x, y))
        return 0;
    hud_grab.cx = hud_grab.cy = 1;
    hud_grab.kind = hud_part(x, y, &hud_grab.cx, &hud_grab.cy);
    if (hud_grab.kind)
    {
        hud_grab.px = x;
        hud_grab.py = y;
        hud_boxes(&hud_grab.box, &hud_grab.graph);
        hud_grab.was = hud_cfg;
    }
    return 1;
}

/* ---- the rows -------------------------------------------------------------------------------- */
static void hud_rows(void)
{
    hud_load();
    int full = !hud_cfg.minimal;
    Row *r = add(R_HUD_SHOW, K_CHOICE, W_NOW, "Show it while playing", "F1 shows or hides it too. On this page it is always there, to be changed.");
    snprintf(r->value, sizeof r->value, "%s", on_off(overlay_on && *overlay_on));
    r = add(R_HUD_MODE, K_CHOICE, W_NOW, "Style", "full: the parts chosen below. minimal: only the frame rate.");
    snprintf(r->value, sizeof r->value, "%s", ui_text(full ? "full" : "minimal"));
    r = add(R_HUD_BACK, K_CHOICE, W_NOW, "Dark background", "The dark box behind it.");
    snprintf(r->value, sizeof r->value, "%s", on_off(hud_cfg.back));
    static const struct { int id; const char *label, *help; int off; } PARTS[] = {
        {R_HUD_MS, "Frame time", "How long the last frame took, beside the frame rate.", (int)offsetof(HudCfg, ms)},
        {R_HUD_RANGE, "Fastest and slowest", "The shortest and the longest frame of the last second.", (int)offsetof(HudCfg, range)},
        {R_HUD_GRAPH, "Graph", "The last 240 frames, each a bar as high as it took long.", (int)offsetof(HudCfg, graph)},
        {R_HUD_NET, "Connection", "Online: the line about the lobby and your ping, under it.", (int)offsetof(HudCfg, net)},
        {R_HUD_NAMES, "Your name", "The \"you are ...\" in the connection's line. off: the line without your name.", (int)offsetof(HudCfg, name)},
        {R_HUD_HELP, "Keys' help", "The line with F2 and Esc under it. The details F2 shows are not touched.", (int)offsetof(HudCfg, help)}};
    for (int i = 0; full && i < 6; i++)
    {
        r = add(PARTS[i].id, K_CHOICE, W_NOW, PARTS[i].label, PARTS[i].help);
        snprintf(r->value, sizeof r->value, "%s", on_off(*(int *)((char *)&hud_cfg + PARTS[i].off)));
    }
    r = add(R_HUD_WHERE, K_CHOICE, W_NOW, "Place", "With the mouse: drag it anywhere. It stops for a bit at the edges and the middle: hold Ctrl to move freely.");
    snprintf(r->value, sizeof r->value, "%s", ui_text(HUD_AT_NAMES[hud_where()]));
    r = add(R_HUD_SIZE, K_CHOICE, W_NOW, "Size", "The whole of it. With the mouse: drag one of its corners.");
    snprintf(r->value, sizeof r->value, "%d%%", (int)(hud_cfg.scale * 100 + 0.5f));
    if (full && hud_cfg.graph)
    {
        r = add(R_HUD_GW, K_CHOICE, W_NOW, "Graph width", "The graph alone. With the mouse: drag the graph's own corner.");
        snprintf(r->value, sizeof r->value, "%d", (int)(hud_cfg.gw + 0.5f));
        r = add(R_HUD_GH, K_CHOICE, W_NOW, "Graph height", "The graph alone. With the mouse: drag the graph's own corner.");
        snprintf(r->value, sizeof r->value, "%d", (int)(hud_cfg.gh + 0.5f));
    }
    add(R_HUD_RESET, K_ACTION, W_NONE, "Back to the start", "Its looks, place and sizes as they were at first.");
    add(R_HUD_DONE, K_ACTION, W_NONE, "Done", "Back to the Display page. Everything here is saved already.");
}
static void hud_change(int id, int dir)
{
    hud_load();
    switch (id)
    {
    case R_HUD_OPEN:
        page = P_HUD;
        sel[P_HUD] = top[P_HUD] = 0;
        foot = 0;
        hud_grab.kind = hud_near = 0;
        return;
    case R_HUD_DONE:
        page = P_DISPLAY;
        return;
    case R_HUD_SHOW:
        if (overlay_on)
            *overlay_on = !*overlay_on;
        set_display("overlay", overlay_on && *overlay_on ? "1" : "0");
        return;
    case R_NEWS_TAB:
    {
        static const char *const V[3] = {"always", "once", "off"};
        int m = cycle(news_tab_mode(), 3, dir);
        set_display("news_tab", V[m]);
        news_tab_set(m);
        return;
    }
    case R_HUD_MODE: hud_cfg.minimal = !hud_cfg.minimal; break;
    case R_HUD_NAMES: hud_cfg.name = !hud_cfg.name; break;
    case R_HUD_NET: hud_cfg.net = !hud_cfg.net; break;
    case R_HUD_BACK: hud_cfg.back = !hud_cfg.back; break;
    case R_HUD_MS: hud_cfg.ms = !hud_cfg.ms; break;
    case R_HUD_RANGE: hud_cfg.range = !hud_cfg.range; break;
    case R_HUD_GRAPH: hud_cfg.graph = !hud_cfg.graph; break;
    case R_HUD_HELP: hud_cfg.help = !hud_cfg.help; break;
    case R_HUD_WHERE:
    {
        int at = hud_where();
        at = at == 6 ? (dir > 0 ? 0 : 5) : cycle(at, 6, dir);
        hud_cfg.x = HUD_AT[at][0];
        hud_cfg.y = HUD_AT[at][1];
        break;
    }
    case R_HUD_SIZE: hud_cfg.scale = hud_held((float)((int)(hud_cfg.scale * 20 + 0.5f) + dir) / 20, HUD_SCALE_MIN, HUD_SCALE_MAX); break;
    case R_HUD_GW: hud_cfg.gw = hud_held(floorf(hud_cfg.gw / 20 + 0.5f) * 20 + (float)dir * 20, HUD_GW_MIN, HUD_GW_MAX); break;
    case R_HUD_GH: hud_cfg.gh = hud_held(floorf(hud_cfg.gh / 10 + 0.5f) * 10 + (float)dir * 10, HUD_GH_MIN, HUD_GH_MAX); break;
    case R_HUD_RESET: hud_reset(); break;
    }
    hud_save();
}

/* ---- drawn ----------------------------------------------------------------------------------- */
static void hud_handle(float x, float y, float r, unsigned c) /* (a corner to take: a square with a dark edge) */
{
    ovl_rect(x - r - 2, y - r - 2, 2 * r + 4, 2 * r + 4, NIGHT);
    ovl_rect(x - r, y - r, 2 * r, 2 * r, c);
}
static void hud_edit_draw(float w, float h, float s)
{
    nhits = 0;
    draw_w = w;
    draw_h = h;
    HudBox b, g;
    const unsigned gold = OVL_RGBA(255, 232, 60, 255);
    int up = hud_boxes(&b, &g);
    if (up)
    { /* a frame round it, its corners, its graph's */
        float e = 3 * s, r = 7 * s;
        unsigned c = hud_grab.kind == 1 || hud_near == 1 ? SNOW : wave_color(0.5f + 0.5f * sinf((float)fmod(menu_secs() * 3, 6.2831853)));
        ovl_rect(b.x - e, b.y - e, b.w + 2 * e, e, c);
        ovl_rect(b.x - e, b.y + b.h, b.w + 2 * e, e, c);
        ovl_rect(b.x - e, b.y, e, b.h, c);
        ovl_rect(b.x + b.w, b.y, e, b.h, c);
        for (int k = 0; k < 4; k++)
            hud_handle(k & 1 ? b.x + b.w : b.x, k & 2 ? b.y + b.h : b.y, r, hud_grab.kind == 2 ? gold : SNOW);
        if (g.w > 0)
            hud_handle(g.x + g.w, g.y + g.h, r, hud_grab.kind == 3 ? gold : SKY);
        if (!hud_grab.kind)
            hud_panel_right = b.x + b.w / 2 < w / 2;
    }
    float pw = 640 * s, rh = 48 * s, size = 25 * s, help_h = 118 * s, top_y = 66 * s;
    int n = 0;
    for (int i = 0; i < nrows; i++)
        n += rows[i].kind != K_ACTION;
    float ph = top_y + (float)n * rh + 60 * s + help_h, px = hud_panel_right ? w - pw - 24 * s : 24 * s, py = (h - ph) / 2;
    hud_panel = (HudBox){px, py, pw, ph};
    ovl_rect(px + 5 * s, py + 5 * s, pw, ph, OVL_RGBA(0, 0, 0, 90));
    ovl_rect(px, py, pw, ph, AIR_(244));
    ovl_rect(px, py + ph - help_h, pw, help_h, NIGHT);
    ovl_rect(hud_panel_right ? px : px + pw - 5 * s, py, 5 * s, ph, SEA);
    ovl_game_font(1);
    const char *title = ui_text("Frame rate display");
    plate(px + 18 * s, py + 10 * s, ovl_text_w(30 * s, title) + 70 * s, 44 * s, 14 * s, NIGHT, NIGHT);
    ovl_letter_shadow(0);
    ovl_text(px + 52 * s, py + 15 * s, 30 * s, SKY, title);
    ovl_letter_shadow(1);
    ovl_game_font(2);
    float x0 = px + 22 * s, rw0 = pw - 44 * s;
    for (int i = 0, k = 0, a = 0; i < nrows; i++)
    {
        const Row *r = &rows[i];
        int on = i == sel[page];
        float x = x0, y = py + top_y + (float)k * rh, rw = rw0;
        if (r->kind == K_ACTION)
        {
            rw = (rw0 - 14 * s) / 2;
            x = x0 + (float)a++ * (rw + 14 * s);
            y = py + top_y + (float)n * rh + 6 * s;
        }
        else
            k++;
        const Hit *over = hit_at(NULL);
        pill(x, y, rw, rh - 7 * s, s, on, over && over->kind == HIT_ROW && over->a == r->id);
        Hit *t = hit_add(x, y - 3 * s, rw, rh, HIT_ROW, r->id, 0);
        snprintf(t->label, sizeof t->label, "%s", r->label);
        ovl_game_font(1);
        if (r->kind == K_ACTION)
        {
            pill_text(x, y, rw, rh - 7 * s, size, s, on, r->label);
            ovl_game_font(2);
            continue;
        }
        float vx = x + rw * 0.5f, ty = y + (rh - 7 * s - size) / 2 - 2 * s;
        char v[340];
        snprintf(v, sizeof v, on ? "< %s >" : "%s", r->value);
        t->value_x = vx;
        t->value_mid = vx + ovl_text_w(size, v) / 2;
        if (on)
        {
            edged(x + 16 * s, ty, size, 1.6f * s, SNOW, r->label);
            edged(vx, ty, size, 1.6f * s, gold, v);
        }
        else
        {
            ovl_text(x + 16 * s, ty, size, INK, r->label);
            ovl_text(vx, ty, size, INK, v);
        }
        ovl_game_font(2);
    }
    const char *help = sel[page] < nrows ? rows[sel[page]].help : NULL;
    if (help)
    {
        char wrapped[1000];
        float hs = 23 * s;
        int lines;
        ovl_game_font(3);
        for (;; hs -= s)
        {
            lines = 1;
            wrap_w(help, hs, pw - 40 * s, wrapped, sizeof wrapped);
            for (const char *c = wrapped; *c; c++)
                lines += *c == '\n';
            if (lines <= 4 || hs <= 13 * s)
                break;
        }
        ovl_text(px + 20 * s, py + ph - help_h / 2 - (float)lines * hs / 2, hs, SNOW, wrapped);
        ovl_game_font(2);
    }
}

/* ---- the main menu's NEWS tab ---------------------------------------------------------------- */
/* news_tab = always | once | off. Once: it comes with news it has not shown yet, and NEWS_TAB_SHOWN after it is down - or as
 * the main menu is left, or the news opened - goes up again and is remembered (news_tab_seen, a number made of the newest
 * post's id): it stays away until there is a newer one. */
#ifndef NEWS_TAB_SHOWN
#define NEWS_TAB_SHOWN 6000
#endif
#define NEWS_TAB_GOES 350
static int news_tab_m = -1;
static u32 news_tab_seen;
static void news_tab_set(int m) { news_tab_m = m; }
static int news_tab_mode(void)
{
    if (news_tab_m < 0)
    {
        char v[24] = "";
        settings_ini_get(display_ini_path(), NULL, "news_tab_seen", v, sizeof v);
        news_tab_seen = (u32)strtoul(v, NULL, 16);
        v[0] = 0;
        settings_ini_get(display_ini_path(), NULL, "news_tab", v, sizeof v);
        news_tab_m = !_stricmp(v, "once") ? 1 : !_stricmp(v, "off") ? 2 : 0;
    }
    return news_tab_m;
}
static u32 news_tab_id(const News *n)
{
    u32 k = 2166136261u;
    for (const char *c = n->post[0].id; *c; c++)
        k = (k ^ (u8)*c) * 16777619u;
    return k ? k : 1;
}
static int news_tab_away(const News *n)
{
    int m = news_tab_mode();
    return m == 2 || (m == 1 && news_tab_seen == news_tab_id(n));
}
static void news_tab_was_seen(const News *n)
{
    char v[16];
    news_tab_seen = news_tab_id(n);
    snprintf(v, sizeof v, "%08x", news_tab_seen);
    set_display("news_tab_seen", v);
    fprintf(stderr, "[news] the tab has been seen: away until there is newer news\n");
}
/* (each time the menu is drawn; k: how far down it is) how much of that is left: 1, going to 0 as it goes up again */
static float news_tab_seen_step(int on_menu, float k)
{
    static ULONGLONG down_at;
    const News *n = news_now();
    if (news_tab_mode() != 1 || !n || !n->n || news_tab_away(n))
    {
        down_at = 0;
        return 1;
    }
    if (!on_menu || news_open_)
    { /* (left, or opened: seen, if it had come down) */
        if (down_at)
            news_tab_was_seen(n);
        down_at = 0;
        return 1;
    }
    if (open_)
        return 1;
    if (!down_at && k >= 1)
        down_at = GetTickCount64();
    ULONGLONG t = down_at ? GetTickCount64() - down_at : 0;
    if (t < NEWS_TAB_SHOWN)
        return 1;
    if (t >= NEWS_TAB_SHOWN + NEWS_TAB_GOES)
    {
        news_tab_was_seen(n);
        down_at = 0;
        return 0;
    }
    float u = 1 - (float)(t - NEWS_TAB_SHOWN) / NEWS_TAB_GOES;
    return u * u * (3 - 2 * u);
}
