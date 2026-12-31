/* The friends list's data (net_friends_core.h). A small JSON reader: values it does not know are skipped, strings are cut
 * to their field, and anything that is not JSON ends the reading. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "net_friends_core.h"

typedef struct { const char *p; int bad, depth; } J;
static void ws(J *j) { while (*j->p == ' ' || *j->p == '\t' || *j->p == '\r' || *j->p == '\n') j->p++; }
static int eat(J *j, char c) { ws(j); if (*j->p != c) return 0; j->p++; return 1; }
static void need(J *j, char c) { if (!eat(j, c)) j->bad = 1; }

static void put(char *out, int cap, int *n, unsigned c) {   /* a character as UTF-8, whole or not at all */
    char u[4];
    int k = 0;
    if (c < 0x20 || c == 0x7f) return;                     /* (nothing that could move or hide text) */
    if (c < 0x80) u[k++] = (char)c;
    else if (c < 0x800) { u[k++] = (char)(0xc0 | c >> 6); u[k++] = (char)(0x80 | (c & 63)); }
    else { u[k++] = (char)(0xe0 | c >> 12); u[k++] = (char)(0x80 | (c >> 6 & 63)); u[k++] = (char)(0x80 | (c & 63)); }
    if (*n + k >= cap) { *n = cap; return; }
    memcpy(out + *n, u, (size_t)k);
    *n += k;
}
static void text(J *j, char *out, int cap) {
    int n = 0, end = 0;
    need(j, '"');
    while (!j->bad && *j->p != '"') {
        unsigned char c = (unsigned char)*j->p;
        if (!c) { j->bad = 1; break; }
        j->p++;
        unsigned v = c;
        int raw = c >= 0x80;
        if (c == '\\') {
            char e = *j->p;
            if (!e) { j->bad = 1; break; }
            j->p++;
            v = e == 'n' || e == 't' || e == 'r' ? ' ' : e == 'b' || e == 'f' ? 0 : (unsigned char)e;
            if (e == 'u') {
                char h[5] = "";
                for (int i = 0; i < 4 && *j->p; i++) h[i] = *j->p++;
                v = (unsigned)strtoul(h, NULL, 16);
                if (v >= 0xd800 && v < 0xe000) v = '?';
            }
        }
        if (!out || end) continue;
        if (raw) { if (n + 1 < cap) out[n++] = (char)c; else end = 1; }
        else { put(out, cap, &n, v); if (n >= cap) { n = cap - 1; end = 1; } }
        if (!end) out[n] = 0;
    }
    if (!j->bad) j->p++;
    if (out && cap) {
        out[n < cap ? n : cap - 1] = 0;
        int k = (int)strlen(out), b = k;                   /* (a character cut in two at the end: left out) */
        while (b > 0 && ((unsigned char)out[b - 1] & 0xc0) == 0x80) b--;
        if (b > 0 && (unsigned char)out[b - 1] >= 0xc0) {
            unsigned char l = (unsigned char)out[b - 1];
            if (k - b + 1 < (l >= 0xf0 ? 4 : l >= 0xe0 ? 3 : 2)) out[b - 1] = 0;
        }
    }
}
static void skip(J *j) {
    ws(j);
    if (++j->depth > 24) j->bad = 1;
    if (j->bad) return;
    if (*j->p == '"') text(j, NULL, 0);
    else if (*j->p == '{' || *j->p == '[') {
        char close = *j->p++ == '{' ? '}' : ']';
        if (!eat(j, close))
            for (;;) {
                if (close == '}') { ws(j); text(j, NULL, 0); need(j, ':'); }
                skip(j);
                if (j->bad || eat(j, close)) break;
                need(j, ',');
                if (j->bad) break;
            }
    } else {
        const char *s = j->p;
        while ((*j->p >= '0' && *j->p <= '9') || (*j->p >= 'a' && *j->p <= 'z') || *j->p == '-' || *j->p == '+' || *j->p == '.' || *j->p == 'E') j->p++;
        if (s == j->p) j->bad = 1;
    }
    j->depth--;
}
static int number(J *j) { ws(j); char *e; long v = strtol(j->p, &e, 10); if (e == j->p) j->bad = 1; j->p = e; return v < 0 ? 0 : v > 1000000000 ? 1000000000 : (int)v; }
static void str_or_skip(J *j, char *out, int cap) { ws(j); if (*j->p == '"') text(j, out, cap); else skip(j); }

static int state_of(const char *s) {
    return !strcmp(s, "launcher") ? FRIEND_LAUNCHER : !strcmp(s, "busy") ? FRIEND_BUSY : !strcmp(s, "menus") ? FRIEND_MENUS :
           !strcmp(s, "arena") ? FRIEND_ARENA : !strcmp(s, "match") ? FRIEND_MATCH : FRIEND_OFFLINE;
}
/* one object of a list; as an invite too (its "from" the friend's id) */
static void person(J *j, Friend *f, FriendInvite *v) {
    memset(f, 0, sizeof *f);
    need(j, '{');
    if (j->bad || eat(j, '}')) return;
    do {
        char key[24], s[16];
        ws(j);
        text(j, key, sizeof key);
        need(j, ':');
        if (j->bad) return;
        if (!strcmp(key, "id")) str_or_skip(j, f->id, sizeof f->id);
        else if (!strcmp(key, "name")) str_or_skip(j, f->name, sizeof f->name);
        else if (!strcmp(key, "arena")) str_or_skip(j, f->arena, sizeof f->arena);
        else if (!strcmp(key, "region")) str_or_skip(j, f->region, sizeof f->region);
        else if (!strcmp(key, "state")) { s[0] = 0; str_or_skip(j, s, sizeof s); f->state = state_of(s); }
        else if (v && !strcmp(key, "from")) str_or_skip(j, v->from, sizeof v->from);
        else if (v && !strcmp(key, "left")) v->left = number(j);
        else skip(j);
    } while (!j->bad && eat(j, ','));
    need(j, '}');
}
static int people(J *j, Friend *out, FriendInvite *inv, int max) {
    int n = 0;
    need(j, '[');
    if (j->bad || eat(j, ']')) return 0;
    do {
        Friend f;
        FriendInvite v;
        memset(&v, 0, sizeof v);
        person(j, &f, inv ? &v : NULL);
        if (j->bad) return 0;
        if (!f.id[0] || !f.name[0] || n == max) continue;
        if (inv) {
            if (!v.from[0] || !f.arena[0]) continue;
            memcpy(v.id, f.id, sizeof v.id); memcpy(v.name, f.name, sizeof v.name);
            memcpy(v.arena, f.arena, sizeof v.arena); memcpy(v.region, f.region, sizeof v.region);
            inv[n++] = v;
        } else out[n++] = f;
    } while (eat(j, ','));
    need(j, ']');
    return n;
}
static int lower(int c) { return c >= 'A' && c <= 'Z' ? c + 32 : c; }
static int by_presence(const void *a, const void *b) {
    const Friend *x = a, *y = b;
    int ox = x->state != FRIEND_OFFLINE, oy = y->state != FRIEND_OFFLINE;
    if (ox != oy) return oy - ox;
    const char *p = x->name, *q = y->name;
    while (*p && lower((unsigned char)*p) == lower((unsigned char)*q)) p++, q++;
    return lower((unsigned char)*p) - lower((unsigned char)*q);
}

int friends_parse(const char *json, Friends *out, int *next) {
    J j = {json, 0, 0};
    int have = 0, same = 0, after = 0;
    Friends *f = calloc(1, sizeof *f);
    if (!f || !json) { free(f); return FRIENDS_NO_ANSWER; }
    need(&j, '{');
    if (!j.bad && !eat(&j, '}')) {
        do {
            char key[24];
            ws(&j);
            text(&j, key, sizeof key);
            need(&j, ':');
            if (j.bad) break;
            ws(&j);
            if (!strcmp(key, "me")) str_or_skip(&j, f->me, sizeof f->me);
            else if (!strcmp(key, "rev")) str_or_skip(&j, f->rev, sizeof f->rev);
            else if (!strcmp(key, "same")) { same = *j.p == 't'; skip(&j); }
            else if (!strcmp(key, "next")) after = number(&j);
            else if (!strcmp(key, "friends") && *j.p == '[') { f->nfriends = people(&j, f->friends, NULL, FRIENDS_MAX); have = 1; }
            else if (!strcmp(key, "requests") && *j.p == '[') f->nrequests = people(&j, f->requests, NULL, FRIENDS_MAX);
            else if (!strcmp(key, "sent") && *j.p == '[') f->nsent = people(&j, f->sent, NULL, FRIENDS_MAX);
            else if (!strcmp(key, "blocked") && *j.p == '[') f->nblocked = people(&j, f->blocked, NULL, FRIENDS_MAX);
            else if (!strcmp(key, "invites") && *j.p == '[') f->ninvites = people(&j, NULL, f->invites, FRIENDS_INVITES);
            else if (!strcmp(key, "note")) str_or_skip(&j, f->note, sizeof f->note);
            else if (!strcmp(key, "note_id")) f->note_id = number(&j);
            else skip(&j);
        } while (!j.bad && eat(&j, ','));
        need(&j, '}');
        ws(&j);
    }
    int what = j.bad || *j.p ? FRIENDS_NO_ANSWER : have ? FRIENDS_LIST : same ? FRIENDS_SAME : FRIENDS_NO_ANSWER;
    if (what == FRIENDS_LIST) {
        qsort(f->friends, (size_t)f->nfriends, sizeof f->friends[0], by_presence);
        *out = *f;
    }
    if (what && next) *next = !after ? FRIENDS_NEXT : after < 2 ? 2 : after > 300 ? 300 : after;
    free(f);
    return what;
}

unsigned friends_wait(int next, int fails, unsigned random) {
    unsigned s = next < 2 ? 2 : next > 300 ? 300 : (unsigned)next;
    if (fails <= 0) return s * 1000;
    for (int i = 1; i < fails && s < 200; i++) s *= 2;
    if (s > 200) s = 200;
    return s * 1000 + random % (s * 500);   /* (up to half as long again: 5 minutes at most) */
}

int friends_online(const Friends *f) {
    int n = 0;
    for (int i = 0; i < f->nfriends; i++) n += f->friends[i].state != FRIEND_OFFLINE;
    return n;
}

void friends_quote(const char *s, char *out, int cap) {
    int n = 0;
    for (; *s; s++) {
        unsigned char c = (unsigned char)*s;
        char e[8];
        int k = c == '"' || c == '\\' ? snprintf(e, sizeof e, "\\%c", c) : c < 0x20 ? snprintf(e, sizeof e, "\\u%04x", c) : snprintf(e, sizeof e, "%c", c);
        if (n + k >= cap) break;
        memcpy(out + n, e, (size_t)k);
        n += k;
    }
    if (cap) out[n] = 0;
}

int friends_name_ok(const char *s) {
    const char *h = strrchr(s, '#');
    if (!h || h == s || strlen(s) >= 40 || strlen(h + 1) != 4) return 0;
    for (int i = 1; i <= 4; i++) if (h[i] < '0' || h[i] > '9') return 0;
    return 1;
}
