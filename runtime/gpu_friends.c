/* The friends screen in the game (gpu_friends.h). Everything is flat shapes and letters of the overlay's (gpu_overlay.h),
 * laid out for 1920 x 1080 and scaled: nothing of the game's is in it. What it shows is net_friends.c's list; what it does
 * goes to the friends server through friends_do, and into an arena through hle_arena.c.
 *
 * - opens the friends screen; with an invite on screen it opens the invite's card instead, so that A pressed for the game
 * never accepts one. Accept, Join and Invite put the cover up until the arena is there.
 * SSBU_FRIENDS_KEYS="<seconds>:<key>,..." presses keys here (tests). */
#define _CRT_SECURE_NO_WARNINGS
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "gpu_overlay.h"
#include "gpu_menu.h"
#include "gpu_news.h"
#include "gpu_friends.h"
#include "net_friends.h"
#include "hle_arena.h"

#ifdef _WIN32
#define T menu_text

#define C OVL_RGBA
#define INK C(28, 38, 46, 255)
#define SLATE C(38, 52, 61, 255)
#define WHITE C(255, 255, 255, 255)
#define BLACK C(0, 0, 0, 255)
#define ORANGE C(232, 116, 0, 255)
#define AMBER C(255, 176, 46, 255)
#define RED C(236, 52, 52, 255)
#define GREEN C(112, 214, 92, 255)
enum { BLACKFACE, SEMI };
enum { T_FRIENDS, T_REQUESTS, T_BLOCKED, TABS };
enum { CARD_NONE, CARD_OPTIONS, CARD_REMOVE, CARD_BLOCK, CARD_REQUEST, CARD_INVITE, CARD_ELSEWHERE };
enum { ACT_INVITE, ACT_REMOVE, ACT_BLOCK, ACT_BACK, ACT_ACCEPT, ACT_DECLINE, ACT_YES };
#define ROWS 5
#define SLIDE_MS 260

int menu_osk_run(const char *title, const char *guide, const char *initial, int min_len, int max_len, char *out, size_t cap);   /* (gpu_menu.c) */

static Friends fr;
static unsigned fr_version;
static int state, where_at;
static char my_arena[8];
static int up, tab, sel[TABS], top[TABS];
static ULONGLONG up_at, down_at;
static int card, card_sel, card_n, card_act[4];
static Friend card_of;
static FriendInvite invite;                  /* CARD_INVITE's, CARD_ELSEWHERE's */
static char dismissed[8][40];                /* invites answered here: not shown again while the server still lists them */
static int ndismissed;
static int covering;                         /* the cover: 1 up, 2 leaving */
static ULONGLONG cover_at, cover_end;
static char cover_name[40], invite_after[40], invite_after_name[40];
static ULONGLONG invite_wait;
static ULONGLONG invite_seen;                /* (when fr.invites was read: its seconds run on) */
static int tab_on;
static float W, S;                           /* the picture's width in units, pixels a unit */

/* ---- pieces ---------------------------------------------------------------------------- */
static void box(float x, float y, float w, float h, unsigned c) { ovl_rect(x * S, y * S, w * S, h * S, c); }
/* a panel whose left / right edges lean: their top is that much further right than their foot */
static void lean(float x, float y, float w, float h, float l, float r, unsigned c) {
    float q[8] = {(x + l) * S, y * S, (x + w + r) * S, y * S, (x + w) * S, (y + h) * S, x * S, (y + h) * S};
    ovl_quad_soft(q, c);
}
static void disc(float x, float y, float r, unsigned c) {
    enum { N = 24 };
    for (int i = 0; i < N; i += 2) {
        float a = 6.2831853f / N, p[8] = {x * S, y * S};
        for (int k = 0; k < 3; k++) { p[2 + 2 * k] = (x + r * cosf(a * (float)(i + k))) * S; p[3 + 2 * k] = (y + r * sinf(a * (float)(i + k))) * S; }
        ovl_quad(p, c);
    }
}
static void stripes(float x, float y, float w, float h, unsigned c) {   /* (all leaning as the panels do: never past the edges) */
    for (float at = x; at + 16 <= x + w; at += 14) lean(at, y, 5, h, h * 0.42f, h * 0.42f, c);
}
static float wide(const char *s, float size, int face) { return ovl_face_width(s, size * S, face) / S; }
static float put(float x, float y, float size, unsigned c, const char *s, int face) { return ovl_face_text(x * S, y * S, size * S, c, s, face) / S; }
static void mid(float x, float y, float size, unsigned c, const char *s, int face) { put(x - wide(s, size, face) / 2, y, size, c, s, face); }
static void ringed(float x, float y, float size, const char *s) {   /* white with a black edge, as the game's chosen buttons */
    float o = size * 0.09f;
    for (int i = 0; i < 12; i++) put(x + o * cosf(0.5236f * (float)i), y + o * sinf(0.5236f * (float)i), size, BLACK, s, BLACKFACE);
    put(x, y, size, WHITE, s, BLACKFACE);
}
static void fit(char *out, size_t cap, const char *s, float size, int face, float room) {
    snprintf(out, cap, "%s", s);
    size_t n = strlen(out);
    while (n > 3 && wide(out, size, face) > room) {
        do n--; while (n > 0 && ((unsigned char)out[n] & 0xc0) == 0x80);
        snprintf(out + n, cap - n, "...");
        if (n < 2) break;
    }
}
static void key(float x, float y, float r, const char *s, unsigned back, unsigned front) {
    disc(x, y, r, back);
    if (*s == '-') box(x - r * 0.5f, y - r * 0.1f, r, r * 0.22f, front);
    else mid(x, y, r * 1.25f, front, s, BLACKFACE);
}
static void person(float x, float y, float k, unsigned c) { disc(x, y - 14 * k, 9 * k, c); disc(x, y + 2 * k, 10 * k, c); box(x - 10 * k, y + 2 * k, 20 * k, 20 * k, c); }
static void ring_icon(float x, float y, float k, unsigned c) {   /* an arena: a floor and three ropes round it */
    for (int i = 0; i < 3; i++) {
        float d = (float)i * 8 * k, t = 3 * k;
        float a[8] = {(x - 22 * k) * S, (y - 8 * k + d) * S, x * S, (y + 2 * k + d) * S, x * S, (y + 2 * k + d + t) * S, (x - 22 * k) * S, (y - 8 * k + d + t) * S};
        float b[8] = {x * S, (y + 2 * k + d) * S, (x + 22 * k) * S, (y - 8 * k + d) * S, (x + 22 * k) * S, (y - 8 * k + d + t) * S, x * S, (y + 2 * k + d + t) * S};
        ovl_quad(a, c); ovl_quad(b, c);
    }
    box(x - 24 * k, y - 12 * k, 4 * k, 26 * k, c); box(x + 20 * k, y - 12 * k, 4 * k, 26 * k, c); box(x - 2 * k, y - 2 * k, 4 * k, 26 * k, c);
}
static void gold(float x, float y, float w, float h, float t) {   /* the frame round what is chosen: yellow to orange */
    enum { N = 16 };
    for (int i = 0; i < N; i++) {
        float u = (float)i / (N - 1);
        unsigned c = C(255, (unsigned)(226 - 92 * u), 0, 255);
        box(x - t + (w + 2 * t) * (float)i / N, y - t, (w + 2 * t) / N + 0.6f, h + 2 * t, c);
    }
}

static SRWLOCK say_lock = SRWLOCK_INIT;
static char said[160];
static int said_good;
static ULONGLONG said_until;
void friends_ui_say(const char *text, int good) {
    AcquireSRWLockExclusive(&say_lock);
    snprintf(said, sizeof said, "%s", text);
    said_good = good;
    said_until = GetTickCount64() + 4500;
    ReleaseSRWLockExclusive(&say_lock);
}
static int saying(void) { return GetTickCount64() < said_until; }
static void draw_said(void) {
    char t[160];
    AcquireSRWLockShared(&say_lock);
    memcpy(t, said, sizeof t);
    int good = said_good;
    ReleaseSRWLockShared(&say_lock);
    float w = wide(t, 36, BLACKFACE) + 200, x = (W - w) / 2, y = 106;
    if (w < 700) { w = 700; x = (W - w) / 2; }
    lean(x, y, w, 88, 26, 26, C(10, 10, 10, 245));
    stripes(x + 104, y, w - 108, 88, C(255, 255, 255, 14));
    lean(x, y, 98, 88, 26, 26, good ? C(240, 150, 20, 255) : C(200, 44, 40, 255));
    if (good) {
        float a[8] = {(x + 40) * S, (y + 44) * S, (x + 48) * S, (y + 36) * S, (x + 64) * S, (y + 52) * S, (x + 56) * S, (y + 60) * S};
        float b[8] = {(x + 56) * S, (y + 60) * S, (x + 50) * S, (y + 52) * S, (x + 82) * S, (y + 24) * S, (x + 90) * S, (y + 32) * S};
        ovl_quad_soft(a, WHITE); ovl_quad_soft(b, WHITE);
    } else mid(x + 62, y + 44, 50, WHITE, "!", BLACKFACE);
    put(x + 144, y + 44, 36, WHITE, t, BLACKFACE);
}

/* ---- what can be clicked --------------------------------------------------------------- */
enum { H_ROW = 1, H_TAB, H_CARD, H_KEY };
static struct { float x, y, w, h; int kind, a; } hit[24];
static int nhit;
static float ptr_x = -1, ptr_y = -1;
static void hit_box(float x, float y, float w, float h, int kind, int a) {
    if (nhit < 24) { hit[nhit].x = x; hit[nhit].y = y; hit[nhit].w = w; hit[nhit].h = h; hit[nhit].kind = kind; hit[nhit++].a = a; }
}

/* ---- what the lists and cards do ------------------------------------------------------- */
static int count(int t) { return t == T_FRIENDS ? fr.nfriends : t == T_REQUESTS ? fr.nrequests : fr.nblocked; }
static Friend *row(int t, int i) { return i < 0 || i >= count(t) ? NULL : t == T_FRIENDS ? &fr.friends[i] : t == T_REQUESTS ? &fr.requests[i] : &fr.blocked[i]; }
static int here(const Friend *f) { return where_at == AT_ARENA && my_arena[0] && !strcmp(f->arena, my_arena); }   /* in the arena this player is in */
static void bare(char *out, size_t cap, const char *name) { snprintf(out, cap, "%s", name); char *h = strrchr(out, '#'); if (h && h != out) *h = 0; }
static void window(int on) {
    if (up == on) return;
    up = on;
    if (on) { up_at = GetTickCount64(); friends_look(); }
    else { down_at = GetTickCount64(); card = CARD_NONE; menu_let_go(); }
}
static void card_up(int kind, const Friend *f) {
    card = kind;
    card_sel = card_n = 0;
    if (f) card_of = *f;
    switch (kind) {
    case CARD_OPTIONS:
        if (card_of.state >= FRIEND_MENUS && !here(&card_of)) card_act[card_n++] = ACT_INVITE;
        card_act[card_n++] = ACT_REMOVE; card_act[card_n++] = ACT_BLOCK; card_act[card_n++] = ACT_BACK;
        break;
    case CARD_REMOVE: case CARD_BLOCK: card_act[0] = ACT_BACK; card_act[1] = ACT_YES; card_n = 2; break;
    case CARD_REQUEST: card_act[0] = ACT_ACCEPT; card_act[1] = ACT_DECLINE; card_act[2] = ACT_BLOCK; card_n = 3; break;
    case CARD_INVITE: card_act[0] = ACT_ACCEPT; card_act[1] = ACT_DECLINE; card_n = 2; break;
    case CARD_ELSEWHERE: card_act[0] = ACT_BACK; card_n = 1; break;
    }
}
static void card_down(void) { card = CARD_NONE; if (!up) menu_let_go(); }

static void cover(const char *name) {
    covering = 1;
    cover_at = GetTickCount64();
    bare(cover_name, sizeof cover_name, name);
    up = 0;
    card = CARD_NONE;
}
static void go_join(const char *name, const char *arena, const char *region) {
    char me[64];
    if (strcmp(region, friends_region())) { card_up(CARD_ELSEWHERE, NULL); return; }
    if (where_at == AT_ARENA && !strcmp(arena, my_arena)) { bare(me, sizeof me, name); char t[90]; snprintf(t, sizeof t, T("You are in %s's arena"), me); friends_ui_say(t, 1); return; }
    if (arena_join(arena)) cover(name);
    else card_up(CARD_ELSEWHERE, NULL);
}
static void go_invite(const Friend *f) {
    char n[40], t[100];
    bare(n, sizeof n, f->name);
    if (where_at == AT_ARENA && my_arena[0]) {
        friends_do("invite", f->id, my_arena);
        snprintf(t, sizeof t, T("Invite sent to %s"), n);
        friends_ui_say(t, 1);
    } else if (arena_open()) {
        snprintf(invite_after, sizeof invite_after, "%s", f->id);
        snprintf(invite_after_name, sizeof invite_after_name, "%s", n);
        cover("");
    } else friends_ui_say(T("Go to the main menu first, then invite"), 0);
}
static void act(int a) {
    char t[120], n[40];
    bare(n, sizeof n, card == CARD_INVITE || card == CARD_ELSEWHERE ? invite.name : card_of.name);
    switch (a) {
    case ACT_INVITE: { Friend f = card_of; card_down(); go_invite(&f); break; }
    case ACT_REMOVE: card_up(CARD_REMOVE, NULL); break;
    case ACT_BLOCK:
        if (card == CARD_REQUEST) { friends_do("block", card_of.id, NULL); card_down(); }
        else card_up(CARD_BLOCK, NULL);
        break;
    case ACT_YES:
        friends_do(card == CARD_REMOVE ? "remove" : "block", card_of.id, NULL);
        snprintf(t, sizeof t, T(card == CARD_REMOVE ? "%s is no longer your friend" : "%s is blocked"), n);
        friends_ui_say(t, 1);
        card_down();
        break;
    case ACT_ACCEPT: case ACT_DECLINE:
        if (card == CARD_REQUEST) { friends_do(a == ACT_ACCEPT ? "accept" : "decline", card_of.id, NULL); card_down(); break; }
        if (a == ACT_ACCEPT && where_at == AT_ARENA) { card_up(CARD_ELSEWHERE, NULL); break; }   /* (the invite stays: leaving is the player's) */
        friends_do(a == ACT_ACCEPT ? "answer-yes" : "answer-no", invite.id, NULL);
        snprintf(dismissed[ndismissed++ % 8], 40, "%s", invite.id);
        card_down();
        if (a == ACT_ACCEPT) go_join(invite.name, invite.arena, invite.region);
        break;
    default: if (card == CARD_REMOVE || card == CARD_BLOCK) card_up(CARD_OPTIONS, NULL); else card_down();
    }
}
static const FriendInvite *waiting(void) {   /* the invite to show, if any */
    int gone = (int)((GetTickCount64() - invite_seen) / 1000);
    for (int i = 0; i < fr.ninvites; i++) {
        int seen = 0;
        for (int k = 0; k < 8; k++) seen |= !strcmp(dismissed[k], fr.invites[i].id);
        if (!seen && fr.invites[i].left > gone) return &fr.invites[i];
    }
    return NULL;
}
static int left(const FriendInvite *v) { int n = v->left - (int)((GetTickCount64() - invite_seen) / 1000); return n < 0 ? 0 : n; }

static DWORD WINAPI add_thread(void *unused) {   /* (the text grid waits for the player: not on the present thread) */
    char name[48];
    (void)unused;
    if (menu_osk_run(T("Add a friend: name and number, like Kestrel0412"), "", "", 6, 30, name, sizeof name) == 1) {
        char fixed[56];
        size_t n = strlen(name);
        while (n && name[n - 1] == ' ') name[--n] = 0;
        if (!strchr(name, '#') && n > 4) {               /* (the text grid has no '#': the last four are the number) */
            snprintf(fixed, sizeof fixed, "%.*s#%s", (int)(n - 4), name, name + n - 4);
            snprintf(name, sizeof name, "%s", fixed);
        }
        if (friends_name_ok(name)) friends_do("add", name, NULL);
        else friends_ui_say(T("A name ends in its number, like Kestrel0412"), 0);
    }
    return 0;
}

static void press(unsigned k) {
    if (covering) {
        if (k & FK_B && covering == 1 && arena_cancel()) { covering = 0; invite_after[0] = 0; menu_let_go(); }
        return;
    }
    if (card) {
        if (k & (FK_UP | FK_LEFT)) card_sel = (card_sel + card_n - 1) % card_n;
        if (k & (FK_DOWN | FK_RIGHT)) card_sel = (card_sel + 1) % card_n;
        if (k & FK_A) act(card_act[card_sel]);
        else if (k & FK_B) act(ACT_BACK);
        return;
    }
    if (!up) return;
    if (k & (FK_B | FK_MINUS)) { window(0); return; }
    if (k & FK_L) tab = (tab + TABS - 1) % TABS;
    if (k & FK_R) tab = (tab + 1) % TABS;
    int n = count(tab);
    if (n && k & FK_UP) sel[tab] = (sel[tab] + n - 1) % n;
    if (n && k & FK_DOWN) sel[tab] = (sel[tab] + 1) % n;
    Friend *f = row(tab, sel[tab]);
    if (k & FK_X && state == FRIENDS_ON) { HANDLE t = CreateThread(NULL, 0, add_thread, NULL, 0, NULL); if (t) CloseHandle(t); }
    else if (k & FK_Y && f && tab == T_FRIENDS) card_up(CARD_OPTIONS, f);
    else if (k & FK_A && f) {
        if (tab == T_REQUESTS) card_up(CARD_REQUEST, f);
        else if (tab == T_BLOCKED) friends_do("unblock", f->id, NULL);
        else if (here(f)) friends_ui_say(T("You are in the same arena"), 1);
        else if (f->state == FRIEND_ARENA && f->arena[0]) {
            memset(&invite, 0, sizeof invite);
            snprintf(invite.name, sizeof invite.name, "%s", f->name);
            memcpy(invite.arena, f->arena, sizeof invite.arena);
            memcpy(invite.region, f->region, sizeof invite.region);
            go_join(f->name, f->arena, f->region);
        } else if (f->state >= FRIEND_MENUS) go_invite(f);
        else friends_ui_say(T(f->state == FRIEND_LAUNCHER ? "They have only the launcher open" : f->state == FRIEND_BUSY ? "They are in another part of the game" : "They are offline"), 0);
    }
}

static unsigned scripted(void) {
    static struct { double at; unsigned k; } step[64];
    static int n = -1, next;
    static const struct { const char *s; unsigned k; } NAMES[] = {{"UP", FK_UP}, {"DOWN", FK_DOWN}, {"LEFT", FK_LEFT}, {"RIGHT", FK_RIGHT}, {"A", FK_A}, {"B", FK_B},
                                                                {"L", FK_L}, {"R", FK_R}, {"X", FK_X}, {"Y", FK_Y}, {"MINUS", FK_MINUS}};
    if (n < 0) {
        const char *s = getenv("SSBU_FRIENDS_KEYS");
        char name[8];
        int used;
        n = 0;
        while (s && n < 64 && sscanf(s, "%lf:%7[A-Z]%n", &step[n].at, name, &used) == 2) {
            for (u32 i = 0; i < sizeof NAMES / sizeof *NAMES; i++) if (!strcmp(name, NAMES[i].s)) { step[n++].k = NAMES[i].k; break; }
            s += used;
            if (*s++ != ',') break;
        }
    }
    return next < n && rt_now_ns() / 1e9 >= step[next].at ? step[next++].k : 0;
}

int friends_ui_open(void) { return up || card || covering == 1; }
int friends_ui_visible(void) {
    return friends_ui_open() || covering || (state != FRIENDS_OFF && (tab_on || where_at == AT_ARENA || waiting() || saying() || (down_at && GetTickCount64() - down_at < SLIDE_MS)));
}

void friends_ui_frame(unsigned pressed, int free, int tab_up) {
    friends_start();
    state = friends_state();
    if (state == FRIENDS_OFF) return;
    news_watch_menu();
    if (friends_get(&fr, &fr_version)) {
        static int note = -1;
        invite_seen = GetTickCount64();
        if (note >= 0 && fr.note_id != note && fr.note[0]) friends_ui_say(fr.note, 1);
        if (state == FRIENDS_ON) note = fr.note_id;
        for (int t = 0; t < TABS; t++) if (sel[t] >= count(t)) sel[t] = count(t) ? count(t) - 1 : 0;
    }
    where_at = friends_at(my_arena);
    tab_on = tab_up;
    if (covering) {
        int joining, s = arena_status(&joining);
        ULONGLONG now = GetTickCount64();
        if (covering == 1 && s >= ARENA_DONE) {
            covering = 2;
            cover_end = now + (s == ARENA_DONE ? 600 : 0);
            arena_status_clear();
            menu_let_go();
            if (s == ARENA_NOT_FOUND) friends_ui_say(T("That arena has closed. Press B to go back."), 0);
            else if (s == ARENA_FAILED) friends_ui_say(joining ? T("Could not join that arena. Press B to go back.") : T("Could not open an arena. Press B to go back."), 0);
            if (s != ARENA_DONE) invite_after[0] = 0;
            else if (invite_after[0]) invite_wait = now + 15000;
        } else if (covering == 2 && now >= cover_end + 350) covering = 0;
    }
    if (invite_after[0] && !covering && where_at == AT_ARENA && my_arena[0]) {   /* (its ID is known: now the invite) */
        char t[100];
        friends_do("invite", invite_after, my_arena);
        snprintf(t, sizeof t, T("Invite sent to %s"), invite_after_name);
        friends_ui_say(t, 1);
        invite_after[0] = 0;
    } else if (invite_after[0] && invite_wait && !covering && GetTickCount64() > invite_wait) { invite_after[0] = 0; friends_ui_say(T("Could not send the invite: this arena's ID is not known"), 0); }
    pressed |= scripted();
    const FriendInvite *v = waiting();
    if (!free) return;
    if (friends_ui_open()) { if (pressed) press(pressed); return; }
    if (pressed & FK_MINUS && where_at != AT_MATCH) {
        if (v && (tab_up || where_at == AT_ARENA || arena_can_start())) { invite = *v; card_up(CARD_INVITE, NULL); }
        else if (tab_up || where_at == AT_ARENA) { tab = T_FRIENDS; window(1); }
    }
}

void friends_ui_pointer(float x, float y, int click) {
    ptr_x = x * W; ptr_y = y * 1080;
    if (covering) return;
    for (int i = nhit - 1; i >= 0; i--) {
        if (ptr_x < hit[i].x || ptr_x >= hit[i].x + hit[i].w || ptr_y < hit[i].y || ptr_y >= hit[i].y + hit[i].h) continue;
        if (hit[i].kind == H_CARD) { card_sel = hit[i].a; if (click) press(FK_A); }
        else if (card) return;
        else if (hit[i].kind == H_ROW) { sel[tab] = hit[i].a; if (click) press(FK_A); }
        else if (hit[i].kind == H_TAB && click) tab = hit[i].a;
        else if (hit[i].kind == H_KEY && click) press((unsigned)hit[i].a);
        return;
    }
}

/* ---- drawing --------------------------------------------------------------------------- */
static void name_at(float x, float y, float size, unsigned c, unsigned c2, const char *full, float room) {
    char n[40], shown[48];
    const char *h = strrchr(full, '#');
    bare(n, sizeof n, full);
    float num = h ? wide(h, size * 0.62f, SEMI) + 8 : 0;
    fit(shown, sizeof shown, n, size, BLACKFACE, room - num);
    float e = put(x, y, size, c, shown, BLACKFACE);
    if (h) put(e + 8, y + size * 0.1f, size * 0.62f, c2, h, SEMI);
}
static void draw_row(int i, float y, float x, float w) {
    static const char *const WORDS[] = {"Offline", "In the launcher", "In the game", "In the menus", "In an arena", "In a match"};
    const Friend *f = row(tab, i);
    int on = i == sel[tab] && !card, st = tab == T_FRIENDS ? f->state : FRIEND_MENUS;
    float h = 86, mx = x + w * 0.475f;
    int join = tab == T_FRIENDS && st == FRIEND_ARENA && f->arena[0];
    const char *does = T(tab == T_REQUESTS ? "Answer" : tab == T_BLOCKED ? "Unblock" : here(f) ? NULL : join ? "Join" : st >= FRIEND_MENUS ? "Invite" : NULL);
    if (on) { gold(x - 5, y - 5, w + 10, h + 10, 9); box(x - 5, y - 5, w + 10, h + 10, BLACK); }
    else box(x + 4, y + 5, w, h, C(0, 0, 0, 40));
    unsigned body = st == FRIEND_OFFLINE ? C(140, 142, 143, 255) : on ? C(12, 12, 12, 255) : SLATE;
    box(x, y, w, h, st == FRIEND_OFFLINE ? C(211, 214, 212, 255) : on ? WHITE : C(217, 227, 234, 255));
    float q[8] = {x * S, y * S, (mx + 42) * S, y * S, mx * S, (y + h) * S, x * S, (y + h) * S};
    ovl_quad_soft(q, body);
    stripes(x, y, mx - x, h, C(255, 255, 255, st == FRIEND_OFFLINE ? 16 : 12));
    unsigned grey = C(232, 232, 232, 255);
    if (st == FRIEND_ARENA) ring_icon(x + 56, y + 38, 1.15f, AMBER);
    else if (st == FRIEND_MATCH) mid(x + 56, y + 43, 34, RED, "VS", BLACKFACE);
    else person(x + 56, y + 40, 1.15f, st == FRIEND_OFFLINE ? C(190, 192, 193, 255) : st == FRIEND_LAUNCHER ? C(150, 162, 170, 255) : C(132, 150, 255, 255));
    name_at(x + 108, y + 43, 40, st == FRIEND_OFFLINE ? grey : WHITE, C(200, 208, 214, 255), f->name, mx - x - 118);
    const char *words = T(tab == T_REQUESTS ? "wants to be friends" : tab == T_BLOCKED ? "Blocked" : here(f) ? "In this arena" : WORDS[st]);
    float right = on && does ? x + w - 276 : x + w;
    mid((mx + 21 + right) / 2 + (on && does ? 6 : 0), y + 43, 32, st == FRIEND_OFFLINE ? C(110, 114, 116, 255) : INK, words, SEMI);
    if (on && does) {
        float b[8] = {(x + w - 236) * S, y * S, (x + w) * S, y * S, (x + w) * S, (y + h) * S, (x + w - 276) * S, (y + h) * S};
        ovl_quad_soft(b, ORANGE);
        key(x + w - 214, y + 43, 19, "A", WHITE, BLACK);
        ringed(x + w - 104 - wide(does, 34, BLACKFACE) / 2, y + 43, 34, does);
    }
}
static float hint(float x, float y, const char *k, const char *s, unsigned press_) {
    float w = 24 + wide(s, 30, SEMI);
    key(x - w - 14, y, 17, k, SLATE, WHITE);
    put(x - w + 12, y, 30, SLATE, s, SEMI);
    hit_box(x - w - 34, y - 26, w + 40, 52, H_KEY, (int)press_);
    return x - w - 66;
}
/* The window's ground from y to y1: to the right edge, or on the main menu to its bar's (which bulges to the right). */
static void back(float dy, float y, float y1, unsigned c) {
    static const float EDGE[][2] = {{0, 201}, {120, 193}, {300, 177}, {540, 161}, {800, 169}, {966, 178}, {1080, 185}};
    if (where_at == AT_ARENA) { box(0, dy + y, W, y1 - y, c); return; }
    for (int i = 0; i < 6; i++) {
        if (EDGE[i][0] < y || EDGE[i + 1][0] > y1) continue;
        float q[8] = {0, (dy + EDGE[i][0]) * S, (W - EDGE[i][1]) * S, (dy + EDGE[i][0]) * S, (W - EDGE[i + 1][1]) * S, (dy + EDGE[i + 1][0]) * S, 0, (dy + EDGE[i + 1][0]) * S};
        ovl_quad(q, c);
    }
}
static void draw_window(float dy) {
    const char *const NAMES[TABS] = {T("Friends"), T("Requests"), T("Blocked")};
    float pw = where_at == AT_ARENA ? W : W - 202;   /* (the main menu's own bar at the right stays) */
    float x = pw * 0.123f, w = pw * 0.754f, y0 = dy;
    back(y0, 0, 1080, C(238, 239, 238, 255));
    lean(pw * 0.03f, y0 + 90, pw * 0.94f, 875, 40, -40, C(246, 246, 245, 255));
    { float q[8] = {0, y0 * S, pw * S, y0 * S, pw * S, (y0 + 10) * S, 0, (y0 + 104) * S}; ovl_quad_soft(q, C(170, 54, 8, 255)); }
    { float q[8] = {0, y0 * S, 700 * S, y0 * S, 250 * S, (y0 + 80) * S, 0, (y0 + 106) * S}; ovl_quad_soft(q, BLACK); }
    { float q[8] = {0, y0 * S, 134 * S, y0 * S, 92 * S, (y0 + 104) * S, 0, (y0 + 88) * S}; ovl_quad_soft(q, ORANGE); }
    key(58, y0 + 46, 26, "B", AMBER, C(120, 50, 0, 255));
    hit_box(0, y0, 130, 100, H_KEY, FK_B);
    ringed(148, y0 + 48, 46, T("Friends"));
    if (state == FRIENDS_ON) {
        float r = hint(x + w, y0 + 92, "X", T("Add friend"), FK_X);
        if (tab == T_FRIENDS && fr.nfriends) hint(r, y0 + 92, "Y", T("Options"), FK_Y);
        float tx = x + 40;
        for (int i = 0; i < TABS; i++) {
            char c[24] = "";
            if (i == T_FRIENDS) snprintf(c, sizeof c, "%d/%d", friends_online(&fr), fr.nfriends);
            else if (count(i)) snprintf(c, sizeof c, "%d", count(i));
            float tw = wide(NAMES[i], 29, BLACKFACE) + (c[0] ? wide(c, 27, SEMI) + 14 : 0) + 72;
            lean(tx, y0 + 128, tw, 50, 20, 20, i == tab ? BLACK : C(203, 209, 212, 255));
            if (i == tab) box(tx + 2, y0 + 173, tw - 2, 5, ORANGE);
            float e = put(tx + 44, y0 + 152, 29, i == tab ? WHITE : SLATE, NAMES[i], BLACKFACE);
            if (c[0]) put(e + 14, y0 + 152, 27, i == tab ? AMBER : C(90, 104, 112, 255), c, SEMI);
            if (i == T_REQUESTS && fr.nrequests) disc(tx + tw + 12, y0 + 130, 9, RED);
            hit_box(tx, y0 + 124, tw + 16, 56, H_TAB, i);
            tx += tw + 14;
        }
        key(x + 18, y0 + 153, 19, "L", SLATE, WHITE);
        key(tx + 36, y0 + 153, 19, "R", SLATE, WHITE);
    }
    int n = state == FRIENDS_ON ? count(tab) : 0;
    if (sel[tab] < top[tab]) top[tab] = sel[tab];
    if (sel[tab] >= top[tab] + ROWS) top[tab] = sel[tab] - ROWS + 1;
    if (top[tab] > 0 && top[tab] > n - ROWS) top[tab] = n > ROWS ? n - ROWS : 0;
    for (int pass = 0; pass < 2; pass++)                 /* (the chosen one last: its frame is over the others) */
        for (int i = top[tab]; i < n && i < top[tab] + ROWS; i++) {
            if ((i == sel[tab]) != pass) continue;
            float y = y0 + 222 + (float)(i - top[tab]) * 116;
            draw_row(i, y, x, w);
            hit_box(x, y, w, 86, H_ROW, i);
        }
    if (n > ROWS) {
        box(x + w + 26, y0 + 222, 10, 550, C(205, 210, 212, 255));
        box(x + w + 26, y0 + 222 + 550 * (float)top[tab] / (float)n, 10, 550 * (float)ROWS / (float)n, ORANGE);
    }
    if (!n) {
        const char *big = state == FRIENDS_SIGNED_OUT ? "Not signed in" : state == FRIENDS_UNREACHABLE ? "Can't reach the friends server" : state == FRIENDS_WAITING ? "Loading..."
                          : tab == T_FRIENDS ? "No friends yet" : tab == T_REQUESTS ? "No requests" : "Nobody is blocked";
        const char *more = state == FRIENDS_SIGNED_OUT ? "Sign in to your OpenSmash account in the launcher, then start the game from it."
                            : state == FRIENDS_UNREACHABLE ? "Trying again soon." : state == FRIENDS_ON && tab == T_FRIENDS ? "Press X and enter a name with its number." : "";
        person(pw / 2, y0 + 420, 2.6f, C(180, 188, 192, 255));
        mid(pw / 2, y0 + 530, 44, SLATE, T(big), BLACKFACE);
        mid(pw / 2, y0 + 590, 30, SLATE, T(more), SEMI);
    }
    back(y0, 966, 1080, BLACK);
    stripes(0, y0 + 966, pw - 60, 114, C(255, 255, 255, 9));
    person(60, y0 + 1020, 1.2f, AMBER);
    put(92, y0 + 1004, 29, WHITE, fr.me[0] ? fr.me : "OpenSmash", BLACKFACE);
    char s[160], b[40];
    if (where_at == AT_ARENA && my_arena[0]) snprintf(s, sizeof s, T("In arena %s"), my_arena); else snprintf(s, sizeof s, "%s", T(where_at == AT_ARENA ? "In an arena" : "Not in an arena"));
    put(92, y0 + 1042, 26, C(190, 196, 200, 255), s, SEMI);
    lean(420, y0 + 980, 3, 86, 24, 24, C(110, 110, 110, 255));
    const Friend *f = n ? row(tab, sel[tab]) : NULL;
    s[0] = 0;
    if (f) {
        bare(b, sizeof b, f->name);
        const char *says = tab == T_REQUESTS ? "%s wants to be your friend." : tab == T_BLOCKED ? "%s cannot send you requests or invites."
                           : here(f) ? "%s is in this arena." : f->state == FRIEND_ARENA && f->arena[0] ? "Join %s's arena."
                           : f->state >= FRIEND_MENUS ? where_at == AT_ARENA ? "Invite %s to this arena." : "Open an arena and invite %s."
                           : f->state == FRIEND_LAUNCHER ? "%s has only the launcher open." : f->state == FRIEND_BUSY ? "%s is in another part of the game." : "%s is offline.";
        snprintf(s, sizeof s, T(says), b);
    }
    mid((pw + 420) / 2, y0 + 1022, 36, WHITE, s, SEMI);
}
static void draw_card(void) {
    static const char *const ACTS[] = {"Invite", "Remove friend", "Block", "Back", "Accept", "Decline", ""};
    char line[2][140] = {"", ""}, b[40];
    const char *who = card == CARD_INVITE || card == CARD_ELSEWHERE ? invite.name : card_of.name;
    int in = card == CARD_INVITE || card == CARD_ELSEWHERE, list_ = card == CARD_OPTIONS || card == CARD_REQUEST, nl = 1;
    bare(b, sizeof b, who);
    switch (card) {
    case CARD_REMOVE: snprintf(line[0], 140, T("Remove %s from your friends?"), b); break;
    case CARD_BLOCK: snprintf(line[0], 140, T("Block %s?"), b); nl = 2;
        snprintf(line[1], 140, "%s", T("They can no longer send you requests or invites."));
        break;
    case CARD_REQUEST: snprintf(line[0], 140, T("%s wants to be your friend."), b); break;
    case CARD_INVITE: snprintf(line[0], 140, T("%s invites you to their arena."), b); break;
    case CARD_ELSEWHERE:
        snprintf(line[0], 140, T(strcmp(invite.region, friends_region()) ? "%s plays on another server region." : where_at == AT_ARENA ? "Leave this arena first, then join %s." : "Go to the main menu first, then join %s."), b);
        snprintf(line[1], 140, T(strcmp(invite.region, friends_region()) ? "Change yours in Settings > Online, then enter arena ID %s." : "Their arena ID is %s."), invite.arena);
        nl = 2;
        break;
    default: nl = 0;
    }
    float w = 1100, head = 112, body = 34 + (float)nl * 48 + 24, h = head + body + (list_ ? (float)card_n * 88 : 110) + 26;
    float pw = where_at == AT_ARENA ? W : W - 202, x = (pw - w) / 2, y = (1000 - h) / 2;
    box(0, 0, W, 1080, C(235, 235, 235, 120));
    { float q[8] = {(x + 12) * S, (y + 22) * S, (x + w + 14) * S, (y + 14) * S, (x + w + 14) * S, (y + h + 8) * S, (x - 4) * S, (y + h + 26) * S}; ovl_quad_soft(q, C(0, 0, 0, 110)); }
    box(x - 3, y - 3, w + 6, h + 6, BLACK);
    box(x, y, w, h, C(239, 240, 234, 255));
    box(x, y, w, head, C(180, 179, 168, 255));
    box(x + 34, y + 22, w - 68, 68, WHITE);
    box(x + 34, y + 22, 214, 68, BLACK);
    if (in) ring_icon(x + 72, y + 53, 1.0f, AMBER); else person(x + 72, y + 53, 1.0f, AMBER);
    put(x + 104, y + 56, 30, AMBER, T(in ? "Invite" : "Friend"), BLACKFACE);
    mid(x + 248 + (w - 282) / 2, y + 56, 38, BLACK, who, BLACKFACE);
    for (int i = 0; i < nl; i++) mid(x + w / 2, y + head + 58 + (float)i * 48, 33, INK, line[i], SEMI);
    float bw = list_ ? 560 : 420, bh = list_ ? 64 : 80, by = y + head + body;
    for (int i = 0; i < card_n; i++) {
        float gap = 38, bx = list_ ? x + (w - bw) / 2 : x + (w - (float)card_n * bw - (float)(card_n - 1) * gap) / 2 + (float)i * (bw + gap), yy = by + (list_ ? (float)i * 88 : 0);
        const char *s = T(card_act[i] == ACT_YES ? (card == CARD_REMOVE ? "Remove" : "Block") : card == CARD_ELSEWHERE ? "OK" : ACTS[card_act[i]]);
        if (i == card_sel) {
            gold(bx - 6, yy - 6, bw + 12, bh + 12, 8);
            box(bx - 6, yy - 6, bw + 12, bh + 12, BLACK);
            box(bx, yy, bw, bh, ORANGE);
            ringed(bx + (bw - wide(s, 34, BLACKFACE)) / 2, yy + bh / 2, 34, s);
        } else {
            box(bx, yy, bw, bh, C(132, 132, 122, 255));
            mid(bx + bw / 2, yy + bh / 2, 34, WHITE, s, BLACKFACE);
        }
        hit_box(bx, yy, bw, bh, H_CARD, i);
    }
}
static void draw_notice(const FriendInvite *v) {
    char b[40], s[120], t[16];
    bare(b, sizeof b, v->name);
    int sec = left(v);
    snprintf(t, sizeof t, "%d:%02d", sec / 60, sec % 60);
    if (where_at == AT_MATCH) {   /* (small, and nothing answers it: the full one comes after the match) */
        snprintf(s, sizeof s, T("%s invites you - answer after the match"), b);
        float w = wide(s, 26, SEMI) + 90;
        lean(W - w - 30, 1024, w, 42, 12, 12, C(0, 0, 0, 190));
        ring_icon(W - w + 14, 1042, 0.7f, AMBER);
        put(W - w + 44, 1045, 26, WHITE, s, SEMI);
        return;
    }
    int arena = where_at == AT_ARENA;
    float w = arena ? 900 : W - 330, x = arena ? 40 : 30, y = arena ? 760 : 978;
    lean(x, y, w, 86, 28, 28, C(10, 10, 10, 255));
    stripes(x + 120, y, w - 124, 86, C(255, 255, 255, 14));
    lean(x, y, 104, 86, 28, 28, C(240, 150, 20, 255));
    ring_icon(x + 66, y + 38, 1.2f, WHITE);
    snprintf(s, sizeof s, T("%s invites you to their arena."), b);
    put(x + 156, y + 42, 36, WHITE, s, BLACKFACE);
    float r = x + w - 24;
    r -= wide(t, 28, SEMI); put(r, y + 43, 28, C(210, 210, 210, 255), t, SEMI);
    r -= wide(T("Answer"), 34, BLACKFACE) + 14; put(r, y + 42, 34, AMBER, T("Answer"), BLACKFACE);
    key(r - 30, y + 43, 18, "-", WHITE, BLACK);
    float whole = (w - 124) * (sec > 120 ? 1 : (float)sec / 120);
    box(x + 104, y + 82, whole, 4, AMBER);
}
static void tab_button(float slide, int after_news) {
    int on = friends_online(&fr), light = fr.nrequests > 0;
    char n[8];
    snprintf(n, sizeof n, "%d", on);
    if (where_at == AT_ARENA) {
        lean(W - 372, 138, 340, 54, 18, 0, C(10, 10, 10, 230));
        lean(W - 372, 138, 8, 54, 18, 18, ORANGE);
        key(W - 322, 165, 17, "-", WHITE, BLACK);
        float e = put(W - 294, 165, 31, WHITE, T("Friends"), BLACKFACE);
        disc(e + 20, 167, 7, on ? GREEN : C(130, 130, 130, 255));
        put(e + 34, 166, 29, WHITE, n, SEMI);
        if (light) disc(W - 50, 165, 8, RED);
        return;
    }
    if (!after_news) box(0, 0, 920, 95, C(0, 0, 0, (unsigned)(255 * slide)));
    float x = after_news ? 318 : 32, y = -(1 - slide) * 70, w = 330;
    float q[8] = {x * S, y * S, (x + w) * S, y * S, (x + w - 24) * S, (y + 65) * S, (x + 24) * S, (y + 65) * S};
    ovl_quad_soft(q, C(14, 16, 24, 255));
    box(x + 3, y, w - 6, 5, C(225, 60, 60, 255));
    disc(x + 57, y + 35, 21, C(150, 152, 160, 255));
    key(x + 57, y + 35, 18, "-", C(30, 32, 40, 255), WHITE);
    float e = put(x + 92, y + 36, 33, WHITE, T("FRIENDS"), BLACKFACE);
    disc(e + 20, y + 37, 7, on ? GREEN : C(130, 130, 130, 255));
    e = put(e + 33, y + 36, 30, WHITE, n, SEMI);
    if (light) disc(e + 18, y + 37, 7, C(240, 50, 50, 90 + (unsigned)(160 * (0.5f + 0.5f * sinf((float)(GetTickCount64() % 1200) / 191)))));
}
static void draw_cover(void) {
    ULONGLONG now = GetTickCount64();
    float a = covering == 2 ? now < cover_end ? 1 : 1 - (float)(now - cover_end) / 350 : (float)(now - cover_at) / 160;
    a = a < 0 ? 0 : a > 1 ? 1 : a;
    int joining, s = arena_status(&joining);
    if (covering == 2) s = ARENA_DONE;
    char t[100];
    box(0, 0, W, 1080, C(188, 86, 0, (unsigned)(255 * a)));
    if (a < 1) return;                                   /* (its words once it is whole) */
    { float q[8] = {0, 0, 640 * S, 0, 180 * S, 1080 * S, 0, 1080 * S}; ovl_quad_soft(q, C(170, 74, 0, 255)); }
    { float q[8] = {980 * S, 0, (W - 200) * S, 0, W * S, 640 * S, W * S, 1080 * S}; ovl_quad_soft(q, C(198, 96, 6, 255)); }
    { float q[8] = {0, 366 * S, W * S, 338 * S, W * S, 700 * S, 0, 736 * S}; ovl_quad_soft(q, C(120, 48, 0, 255)); }
    { float q[8] = {0, 376 * S, W * S, 348 * S, W * S, 690 * S, 0, 726 * S}; ovl_quad_soft(q, C(12, 12, 12, 255)); }
    { float q[8] = {0, 376 * S, 430 * S, 370 * S, 326 * S, 720 * S, 0, 726 * S}; ovl_quad_soft(q, C(236, 148, 6, 255)); }
    ring_icon(196, 540, 4.6f, WHITE);
    if (cover_name[0]) snprintf(t, sizeof t, T("Joining %s's arena"), cover_name); else snprintf(t, sizeof t, "%s", T("Opening your arena"));
    ringed(500, 492, 78, t);
    /* two steps: what is under way moves, what is over is full */
    const char *first = cover_name[0] ? T("Finding the arena") : T("Leaving the menu"), *second = T("Connecting");
    int at_ = s >= ARENA_DONE ? 2 : s == ARENA_CONNECTING ? 1 : 0;
    for (int i = 0; i < 2; i++) {
        float x = 500 + (float)i * 470, w = 440;
        lean(x, 588, w, 26, 14, 14, i < at_ ? C(255, 222, 0, 255) : C(66, 62, 56, 255));
        if (i == at_) {
            float p = (float)(now % 1100) / 1100, l = x + (w + 120) * p - 120, r = l + 120;
            l = l < x ? x : l; r = r > x + w ? x + w : r;
            if (r > l) lean(l, 588, r - l, 26, 14, 14, C(255, 222, 0, 255));
        }
        put(x, 654, 33, i <= at_ ? WHITE : C(120, 120, 120, 255), i ? second : first, SEMI);
    }
    box(0, 966, W, 114, BLACK);
    if (!cover_name[0]) mid(W / 2, 1022, 36, WHITE, T("Your arena opens with the rules you last saved."), SEMI);
    if (s == ARENA_LEAVING) { key(W - 260, 1022, 20, "B", WHITE, BLACK); put(W - 226, 1022, 36, WHITE, T("Cancel"), BLACKFACE); }
}

void friends_ui_draw(float w, float h, float slide, int after_news) {
    if (state == FRIENDS_OFF) return;
    S = h / 1080;
    W = w / S;
    nhit = 0;
    if (covering == 1) { draw_cover(); return; }
    const FriendInvite *v = waiting();
    ULONGLONG now = GetTickCount64();
    int in_arena = where_at == AT_ARENA;
    if (!up && !card && (in_arena || (tab_on && slide > 0))) tab_button(slide, after_news);
    float u = up ? (float)(now - up_at) / SLIDE_MS : down_at && now - down_at < SLIDE_MS ? 1 - (float)(now - down_at) / SLIDE_MS : 0;
    u = u > 1 ? 1 : u < 0 ? 0 : u;
    if (u > 0) draw_window(-(1 - u * u * (3 - 2 * u)) * 1090);
    if (v && !card && (!up || in_arena) && u == 0 && (in_arena || where_at == AT_MATCH || arena_can_start())) draw_notice(v);
    if (card) draw_card();
    if (saying()) draw_said();
    if (covering) draw_cover();
}
#else   /* (net_friends.c has no friends here) */
int friends_ui_open(void) { return 0; }
int friends_ui_visible(void) { return 0; }
void friends_ui_frame(unsigned pressed, int free, int tab_up) { (void)pressed; (void)free; (void)tab_up; }
void friends_ui_pointer(float x, float y, int click) { (void)x; (void)y; (void)click; }
void friends_ui_draw(float w, float h, float slide, int after_news) { (void)w; (void)h; (void)slide; (void)after_news; }
void friends_ui_say(const char *text, int good) { (void)text; (void)good; }
#endif
