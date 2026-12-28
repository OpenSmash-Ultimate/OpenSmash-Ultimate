/* The frame rate display's settings and layout (gpu_overlay.c draws it and includes this; tools/dev/lobbymenutest.c tests
 * it without a renderer). Its parts, place and sizes are the player's (display.ini overlay_*; the settings menu's page of it, gpu_menu_hud.h:
 * 2026-12-24). Everything in it is laid out in its own units - a letter 12 x 24 - times scale;
 * its place is how far along the room left beside it, so in a corner it stays there whatever its size. */
HudCfg hud_cfg = {0, 1, 1, 1, 1, 1, 1, 1, 0, 0, 1, 2 * HISTORY, 100};
static const HudCfg HUD_DEFAULTS = {0, 1, 1, 1, 1, 1, 1, 1, 0, 0, 1, 2 * HISTORY, 100};
static const struct { const char *key; int off, is_float; float lo, hi; } HUD_KEYS[] = {
#define HK(k, f, fl, lo, hi) {"overlay_" k, (int)offsetof(HudCfg, f), fl, lo, hi}
    HK("minimal", minimal, 0, 0, 1), HK("name", name, 0, 0, 1), HK("connection", net, 0, 0, 1), HK("time", ms, 0, 0, 1), HK("range", range, 0, 0, 1), HK("graph", graph, 0, 0, 1),
    HK("help", help, 0, 0, 1), HK("background", back, 0, 0, 1), HK("x", x, 1, 0, 1), HK("y", y, 1, 0, 1), HK("scale", scale, 1, HUD_SCALE_MIN, HUD_SCALE_MAX),
    HK("graph_width", gw, 1, HUD_GW_MIN, HUD_GW_MAX), HK("graph_height", gh, 1, HUD_GH_MIN, HUD_GH_MAX)};
#undef HK
#define HUD_NKEYS (sizeof HUD_KEYS / sizeof *HUD_KEYS)
static HudCfg hud_was;   /* (as display.ini has it) */
void hud_load(void) {
    static int done;
    if (done) return;
    done = 1;
    for (unsigned i = 0; i < HUD_NKEYS; i++) {
        char v[32] = "", *end;
        if (!settings_ini_get(display_ini_path(), NULL, HUD_KEYS[i].key, v, sizeof v) || !*v) continue;
        double d = strtod(v, &end);
        if (end == v || !(d >= HUD_KEYS[i].lo && d <= HUD_KEYS[i].hi)) { fprintf(stderr, "[display] %s = %s: not from %g to %g, left as it was\n", HUD_KEYS[i].key, v, HUD_KEYS[i].lo, HUD_KEYS[i].hi); continue; }
        char *at = (char *)&hud_cfg + HUD_KEYS[i].off;
        if (HUD_KEYS[i].is_float) *(float *)at = (float)d; else *(int *)at = d != 0;
    }
    hud_was = hud_cfg;
}
void hud_save(void) {   /* (only what changed since it was last written) */
    hud_load();
    for (unsigned i = 0; i < HUD_NKEYS; i++) {
        const char *now = (const char *)&hud_cfg + HUD_KEYS[i].off, *old = (const char *)&hud_was + HUD_KEYS[i].off;
        char v[32];
        if (!memcmp(now, old, 4)) continue;
        if (HUD_KEYS[i].is_float) snprintf(v, sizeof v, "%.4g", *(const float *)now); else snprintf(v, sizeof v, "%d", *(const int *)now);
        settings_ini_set(display_ini_path(), NULL, HUD_KEYS[i].key, v);
    }
    hud_was = hud_cfg;
}
void hud_reset(void) { hud_cfg = HUD_DEFAULTS; }

static struct { float w, h; } hud_screen;           /* (the picture it was last laid out for) */
static char hud_under[1500];                         /* (the lines under it then) */
static HudBox hud_box_, hud_graph_;
/* its size for these settings, and where its graph is in it, all from its own top left corner */
static void hud_measure(const HudCfg *c, const char *under, float *w, float *h, HudBox *graph) {
    const float S = c->scale;
    float wide, y = 6;
    int n1 = c->minimal ? 7 : 9 + (c->ms ? 10 : 0), uw = 0;   /* (letters in the first line) */
    wide = (float)n1 * TEXT_W;
    y += TEXT_H;
    *graph = (HudBox){0, 0, 0, 0};
    if (!c->minimal) {
        if (c->range) { y += TEXT_H; if (wide < 28 * TEXT_W) wide = 28 * TEXT_W; }
        if (c->graph) {
            y += 6;
            *graph = (HudBox){8 * S, y * S, c->gw * S, c->gh * S};
            y += c->gh + 6;
            if (c->gw > wide) wide = c->gw;
        }
    }
    if (under && *under) { y += (float)lines_of(under, &uw) * TEXT_H; if ((float)uw * TEXT_W > wide) wide = (float)uw * TEXT_W; }
    *w = (wide + 16) * S;
    *h = (y + (c->minimal ? 4 : 0)) * S;
}
#define HUD_EDGE 8.0f
static void hud_spot(const HudCfg *c, float pw, float ph, float *x, float *y) {
    float rx = hud_screen.w - 2 * HUD_EDGE - pw, ry = hud_screen.h - 2 * HUD_EDGE - ph;
    *x = HUD_EDGE + (rx > 0 ? floorf(c->x * rx + 0.5f) : 0);
    *y = HUD_EDGE + (ry > 0 ? floorf(c->y * ry + 0.5f) : 0);
}
int hud_boxes(HudBox *whole, HudBox *graph) { *whole = hud_box_; *graph = hud_graph_; return hud_box_.w > 0; }
/* put (settings changed or not) with its top left corner there, as near as the picture allows */
void hud_put(float x, float y) {
    float w, h;
    HudBox g;
    hud_measure(&hud_cfg, hud_under, &w, &h, &g);
    float rx = hud_screen.w - 2 * HUD_EDGE - w, ry = hud_screen.h - 2 * HUD_EDGE - h, u = rx > 0 ? (x - HUD_EDGE) / rx : 0, v = ry > 0 ? (y - HUD_EDGE) / ry : 0;
    hud_cfg.x = u < 0 ? 0 : u > 1 ? 1 : u;
    hud_cfg.y = v < 0 ? 0 : v > 1 ? 1 : v;
}
/* the size it would have so (to be asked before hud_put) */
void hud_size(float *w, float *h) { HudBox g; hud_measure(&hud_cfg, hud_under, w, h, &g); }

/* laid out for a picture of that size, over what the renderers say (the keys' help or F2's details): hud_box_, hud_graph_,
 * and in hud_under the lines under it - F2's details always; else the keys' help and, online, the connection: only the
 * connection with the help off, nothing in the minimal one */
static void hud_lay(const char *detail, float sw, float sh) {
    int is_help = detail && !strncmp(detail, "F2 details", 10);
    const char *under = detail;
    float pw, ph, x, y;
    HudBox g;
    hud_load();
    if (is_help && hud_cfg.minimal) under = NULL;
    else if (is_help && !hud_cfg.help) { under = strchr(detail, '\n'); if (under) under++; }
    snprintf(hud_under, sizeof hud_under, "%s", under ? under : "");
    if (is_help && !hud_cfg.net) {   /* (the help's line at most) */
        char *nl = strchr(hud_under, '\n');
        if (!hud_cfg.help) hud_under[0] = 0; else if (nl) *nl = 0;
    }
    if (!hud_cfg.name) {   /* (net_relay.c's net_status: "... - you are NAME, ping 40 ms") */
        char *me = strstr(hud_under, " - you are "), *ping = NULL, *end = me ? me + strcspn(me, "\n") : NULL;
        for (char *at = me; at && (at = strstr(at, ", ping ")) != NULL && at < end; at++) ping = at;   /* (the last: a name may hold one) */
        if (ping) memmove(me + 3, ping + 2, strlen(ping + 2) + 1);
        /* (a room with a code: "Netplay: room X, 2 players, NAME 10.13.4.5, ping 40 ms") */
        char *room = strstr(hud_under, "Netplay: "), *who = room ? strstr(room, " player") : NULL, *ip = who ? strstr(who, " 10.13.") : NULL;
        if (ip && (who = strstr(who, ", ")) != NULL && who + 1 < ip) memmove(who + 1, ip, strlen(ip) + 1);
    }
    hud_screen.w = sw; hud_screen.h = sh;
    hud_measure(&hud_cfg, hud_under, &pw, &ph, &g);
    hud_spot(&hud_cfg, pw, ph, &x, &y);
    hud_box_ = (HudBox){x, y, pw, ph};
    hud_graph_ = g.w > 0 ? (HudBox){x + g.x, y + g.y, g.w, g.h} : g;
}
