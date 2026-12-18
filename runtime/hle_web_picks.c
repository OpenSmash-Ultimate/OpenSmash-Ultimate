/* A plugin's offline web page that is a list of switches (hle_web_picks.h): read from its HTML and the script beside it,
 * and the URL the page itself would go to made from what was picked. No game, no host: tests/test_web_picks.py builds it
 * on its own. Pages as HDR (HewDraw Remix) 0.50 writes them: hle_applet.c says how that was found. */
#include "hle_web_picks.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* the JavaScript string at p (after its opening quote q) into out, its \n, \' and \" read; the end past it */
static const char *js_string(const char *p, char q, char *out, size_t cap) {
    size_t n = 0;
    while (*p && *p != q) {
        char ch = *p++;
        if (ch == '\\' && *p) { ch = *p++; if (ch == 'n') ch = ' '; }   /* (a new line: the menu's help wraps by itself) */
        if (n + 1 < cap) out[n++] = ch;
    }
    out[n] = 0;
    return *p ? p + 1 : p;
}

/* the value of "key: '...'" from p, before limit */
static int js_field(const char *p, const char *limit, const char *key, char *out, size_t cap) {
    char pat[40];
    snprintf(pat, sizeof pat, "%s:", key);
    const char *f = strstr(p, pat);
    if (!f || f >= limit) return 0;
    f += strlen(pat);
    while (*f == ' ') f++;
    if (*f != '\'' && *f != '"') return 0;
    js_string(f + 1, *f, out, cap);
    return 1;
}

static int starts_ci(const char *s, const char *with) {
    for (; *with; s++, with++)
        if ((*s | 0x20) != (*with | 0x20)) return 0;
    return 1;
}

/* A page of switches: its title, switches, overhauls and maximum read from the page (and toggles.js beside it). */
int web_picks_read(const char *html, const char *js, WebPicks *w) {
    memset(w, 0, sizeof *w);
    for (const char *t = strstr(html, "toggle('"); t && w->n < MENU_PICKS; t = strstr(t + 1, "toggle('")) {
        MenuPick *m = &w->toggles[w->n];
        js_string(t + 8, '\'', m->id, sizeof m->id);
        const char *h2 = strstr(t, "<h2>"), *next = strstr(t + 1, "toggle('");
        if (!h2 || (next && h2 > next)) continue;
        h2 += 4;
        size_t len = strcspn(h2, "<");
        snprintf(m->label, sizeof m->label, "%.*s", (int)(len < sizeof m->label ? len : sizeof m->label - 1), h2);
        const char *f = strstr(t, "textFocus('");
        if (f && f < h2) js_string(f + 11, '\'', m->help, sizeof m->help);
        if (!m->id[0] || starts_ci(m->id, "todo") || starts_ci(m->label, "todo")) continue;   /* (placeholders: unknown to HDR) */
        int dup = 0;
        for (int k = 0; k < w->n; k++) dup |= !strcmp(w->toggles[k].id, m->id);
        if (!dup) w->n++;
    }
    if (!w->n) return 0;
    w->max_on = 3;   /* (toggles.js's maxModes, below; 3 in HDR 0.50) */
    const char *mx = js ? strstr(js, "maxModes") : NULL;
    if (mx && (mx = strchr(mx, '='))) w->max_on = atoi(mx + 1);
    const char *ov = js ? strstr(js, "overhauls") : NULL;
    const char *end = ov ? strstr(ov, "];") : NULL;
    for (const char *e = ov ? strstr(ov, "{") : NULL; e && end && e < end && w->ncycle < 8; e = strstr(e + 1, "{")) {
        MenuPick *m = &w->cycle[w->ncycle];
        const char *close = strchr(e, '}');
        if (!close || close > end) break;
        if (!js_field(e, close, "id", m->id, sizeof m->id) || !js_field(e, close, "name", m->label, sizeof m->label)) continue;
        js_field(e, close, "desc", m->help, sizeof m->help);
        if ((w->ncycle == 0) != (m->id[0] == 0)) continue;   /* (the first is "none", with an empty id; the rest have one) */
        w->ncycle++;
    }
    if (w->ncycle < 2) w->ncycle = 0;
    const char *bc = strstr(html, "class=\"breadcrumb-list");   /* (the page's heading) */
    const char *sp = bc ? strstr(bc, "</span") : NULL;   /* (HDR breaks the line inside "</span\n>") */
    if (sp) {
        const char *a = sp;
        while (a > bc && a[-1] != '>') a--;
        while (a < sp && (*a == ' ' || *a == '\n' || *a == '\r')) a++;
        snprintf(w->title, sizeof w->title, "%.*s", (int)(sp - a), a);
    }
    if (!w->title[0]) snprintf(w->title, sizeof w->title, "Custom Game Modes");
    return 1;
}

size_t web_picks_url(const WebPicks *w, int play, const int *on, int cycle_at, char *url, size_t cap) {
    static const char base[] = "http://localhost/";
    size_t len = (size_t)snprintf(url, cap, "%s", base);
    if (len >= cap) return cap ? cap - 1 : 0;
    if (!play) return len;
    if (w->ncycle && cycle_at > 0 && cycle_at < w->ncycle)
        len += (size_t)snprintf(url + len, cap - len, "%s", w->cycle[cycle_at].id);
    for (int k = 0; k < w->n && len + sizeof w->toggles[k].id + 2 < cap; k++)
        if (on && on[k]) len += (size_t)snprintf(url + len, cap - len, "%s%s", len > sizeof base - 1 ? "-" : "", w->toggles[k].id);
    return len;
}

size_t web_picks_names(const WebPicks *w, const int *on, int cycle_at, char *out, size_t cap) {
    if (!cap) return 0;
    size_t len = 0;
    out[0] = 0;
    if (w->ncycle && cycle_at > 0 && cycle_at < w->ncycle) len = (size_t)snprintf(out, cap, "%s", w->cycle[cycle_at].label);
    for (int k = 0; k < w->n && len < cap; k++)
        if (on && on[k]) len += (size_t)snprintf(out + len, cap - len, "%s%s", len ? ", " : "", w->toggles[k].label);
    return len < cap ? len : cap - 1;
}
