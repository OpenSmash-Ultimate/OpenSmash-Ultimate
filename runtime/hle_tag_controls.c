/* A name's own controls changed on the character select (2026-12-24; as Project M and newer
 * platform fighters have it): a gear beside each name in a panel's list of names, and a small window with that name's
 * buttons - the game's own button settings of the name (Options > Controls), not a copy. tag_controls.h.
 *
 * What the game has (13.0.5; main.reloc.bin read):
 *   - The names: a list of 0xF7D8-byte places, the first the controls of a player with no name, 1 to 60 the names
 *     (P = **0x7105314510, the list ***(P + 0x58): hle_rb_core.c has the same). A place: + 0 used, + 8 the name's
 *     length, + 0xc the name (UTF-16), + 0x24 the controls: TC_BYTES of them as FIELDS says (checked on a save against
 *     the Controls screen; HewDraw Remix's source names them the same).
 *   - Which actions a button may have, as the Controls screen offers them (main+0x1d30e10): Attack, Special, Jump, Shield and
 *     Grab; the d-pad's three also each its taunt; the right stick also Smash, its Attack shown as Tilt Attack; a Joy-Con's
 *     own L and ZL, held sideways, also nothing. With HewDraw Remix running, its own on every button but the d-pad's and the
 *     stick, as it adds them there (its controls.rs).
 *   - A panel's list of names: the menu at the panel's +0x608 (hle_cursor_mouse.c has the panels). +0xdc it is closed, +0xd4
 *     its letters are up, +0x70 the list (its rows as hle_cursor_mouse.c's fx_list reads them; row 0 a new name, row k the
 *     k-th of the names there are: a deque of their numbers at +0x10 / +0x28 / +0x30). main+0x19f9b50 its update while it is
 *     open, main+0x19fa730 it opens, main+0x19f67b0 (x0 the menu, w1 the row) a row is written.
 *     HewDraw Remix puts its own text menu in the same rows (Y on a name): it writes them itself then and does not come to the game's
 *     main+0x19f67b0, so a list opened and no row written by the game has no gears.
 * The controller: while a player has the window open its buttons are the window's and the game sees none of them pressed; the others go
 * on as ever. Right on a name goes to its gear, A opens it. The mouse is player 1's, as in all the screen's menus.
 * Nothing here knows of the PC but tagc_buttons and tagc_mouse, which bring a controller's buttons and a pointer. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "frame_hooks.h"
#include "host.h"
#include "tag_controls.h"
#ifdef _WIN32
#include <windows.h>
static SRWLOCK lock_ = SRWLOCK_INIT;
#define LOCK() AcquireSRWLockExclusive(&lock_)
#define UNLOCK() ReleaseSRWLockExclusive(&lock_)
#else
#include <pthread.h>
static pthread_mutex_t lock_ = PTHREAD_MUTEX_INITIALIZER;
#define LOCK() pthread_mutex_lock(&lock_)
#define UNLOCK() pthread_mutex_unlock(&lock_)
#endif

/* ==== the window: what is on it, going round it, what it changes ================================== */
typedef struct { const char *name; int at; float x, y, w; int kind; } Field;   /* (kind: 0 a button, 1 a d-pad's, 2 the right stick, 3 may have nothing) */
enum { F_PLAIN, F_DPAD, F_STICK, F_SHOULDER };
#define COL0 14.0f
#define COL1 596.0f
#define COLW 250.0f
#define ROW(n) (52.0f + 36.0f * (n))
static const Field FIELDS[TC_TYPES][12] = {
    {{"ZL", 17, COL0, ROW(0), COLW, F_PLAIN}, {"L", 15, COL0, ROW(1), COLW, F_PLAIN}, {"D-pad up", 19, COL0, ROW(2.5f), COLW, F_DPAD},
     {"D-pad side", 20, COL0, ROW(3.5f), COLW, F_DPAD}, {"D-pad down", 21, COL0, ROW(4.5f), COLW, F_DPAD},
     {"ZR", 18, COL1, ROW(0), COLW, F_PLAIN}, {"R", 16, COL1, ROW(1), COLW, F_PLAIN}, {"X", 25, COL1, ROW(2), COLW, F_PLAIN},
     {"Y", 26, COL1, ROW(3), COLW, F_PLAIN}, {"A", 22, COL1, ROW(4), COLW, F_PLAIN}, {"B", 23, COL1, ROW(5), COLW, F_PLAIN},
     {"Right stick", 24, 290, ROW(5), 280, F_STICK}},
    {{"L", 0, COL0, ROW(0), COLW, F_PLAIN}, {"D-pad up", 3, COL0, ROW(2.5f), COLW, F_DPAD}, {"D-pad side", 4, COL0, ROW(3.5f), COLW, F_DPAD},
     {"D-pad down", 5, COL0, ROW(4.5f), COLW, F_DPAD}, {"R", 1, COL1, ROW(0), COLW, F_PLAIN}, {"Z", 2, COL1, ROW(1), COLW, F_PLAIN},
     {"X", 10, COL1, ROW(2), COLW, F_PLAIN}, {"Y", 9, COL1, ROW(3), COLW, F_PLAIN}, {"A", 6, COL1, ROW(4), COLW, F_PLAIN},
     {"B", 7, COL1, ROW(5), COLW, F_PLAIN}, {"C-stick", 8, 290, ROW(5), 280, F_STICK}, {0}},
    {{"SL", 33, COL0, ROW(0), COLW, F_PLAIN}, {"L / R", 31, COL0, ROW(2.5f), COLW, F_SHOULDER}, {"ZL / ZR", 32, COL0, ROW(3.5f), COLW, F_SHOULDER},
     {"SR", 34, COL1, ROW(0), COLW, F_PLAIN}, {"Up", 35, COL1, ROW(2), COLW, F_PLAIN}, {"Left", 37, COL1, ROW(3), COLW, F_PLAIN},
     {"Right", 36, COL1, ROW(4), COLW, F_PLAIN}, {"Down", 38, COL1, ROW(5), COLW, F_PLAIN}, {0}},
};
static const u8 SWITCHES[TC_TYPES] = {27, 11, 39};   /* (rumble, A + B smash, tap jump, how soon a stick's push is a smash, one after the other) */
static const u8 FROM[TC_TYPES] = {15, 0, 31};       /* (where each controller's begin) */
static const u8 DEFAULTS[TC_BYTES] = {3, 3, 4, 10, 11, 12, 0, 1, 5, 2, 2, 1, 1, 1, 1,  4, 4, 3, 3, 10, 11, 12, 0, 1, 5, 2, 2, 1, 1, 1, 1,
                                      13, 13, 4, 3, 2, 0, 2, 1, 1, 1, 1, 1};   /* (what the game writes in an empty place) */
static const char *const TYPE_NAMES[TC_TYPES] = {"Pro Controller", "GameCube", "Joy-Con"};

static struct {
    int open, slot, player, hdr, type, sel, pick, dirty, ask;   /* pick: the button whose list is open, -1; ask: 1 to be opened (the game's thread fills it) */
    float x;
    u8 map[TC_BYTES], was[TC_BYTES];
    char name[48];
} ed = {.pick = -1, .player = -1};
static TagView vw;       /* (made again after every change; under the lock) */

static const char *action_name(int a, int stick) {
    switch (a) {
    case TC_ATTACK: return stick ? "Tilt Attack" : "Attack";
    case TC_SPECIAL: return "Special";
    case TC_JUMP: return "Jump";
    case TC_SHIELD: return "Shield";
    case TC_GRAB: return "Grab";
    case TC_SMASH: return "Smash Attack";
    case TC_TAUNT_UP: return "Up Taunt";
    case TC_TAUNT_SIDE: return "Side Taunt";
    case TC_TAUNT_DOWN: return "Down Taunt";
    case TC_NONE: return "Not set";
    case TC_SHORT_HOP: return "Short Hop";
    case TC_TILT: return "Tilt Attack";
    case TC_PARRY: return "Parry";
    }
    return "?";
}
static int actions(int type, const Field *f, u8 out[16]) {
    int n = 0;
    (void)type;
    if (f->kind == F_SHOULDER) out[n++] = TC_NONE;
    if (f->kind == F_STICK) out[n++] = TC_SMASH;
    for (int a = TC_ATTACK; a <= TC_GRAB; a++) out[n++] = (u8)a;
    if (f->kind == F_DPAD) out[n++] = f->at == FROM[type] + (type == TC_PRO ? 4 : 3) ? TC_TAUNT_UP : f->at == FROM[type] + (type == TC_PRO ? 5 : 4) ? TC_TAUNT_SIDE : TC_TAUNT_DOWN;
    else if (f->kind != F_STICK && ed.hdr) { out[n++] = TC_PARRY; out[n++] = TC_SHORT_HOP; out[n++] = TC_TILT; out[n++] = TC_SMASH; out[n++] = TC_TAUNT_UP; }
    return n;
}
static TagBox *put(int kind, int id, float x, float y, float w, float h, const char *label, const char *value) {
    if (vw.n >= TC_BOXES) return &vw.box[TC_BOXES - 1];
    TagBox *b = &vw.box[vw.n++];
    memset(b, 0, sizeof *b);
    b->kind = kind; b->id = id; b->x = x; b->y = y; b->w = w; b->h = h;
    snprintf(b->label, sizeof b->label, "%s", label);
    snprintf(b->value, sizeof b->value, "%s", value);
    return b;
}
static int find(int kind, int id) {
    for (int i = 0; i < vw.n; i++) if (vw.box[i].kind == kind && vw.box[i].id == id) return i;
    return 0;
}
static void lay(void) {
    static const char *const SW[6] = {"Rumble", "A+B Smash", "Tap Jump", "Stick Sensitivity", "Parry", "Wall Jump"};
    static const char *const SENS[3] = {"low", "medium", "high"};
    const Field *F = FIELDS[ed.type];
    const u8 *s = ed.map + SWITCHES[ed.type];
    vw.n = 0;
    vw.open = ed.ask ? 0 : ed.open;
    vw.type = ed.type;
    vw.x = ed.x;
    memcpy(vw.name, ed.name, sizeof vw.name);
    vw.changed = memcmp(ed.map, ed.was, TC_BYTES) != 0;
    for (int t = 0; t < TC_TYPES; t++) put(TB_TAB, t, 440 + 136.0f * (float)t, 8, 130, 32, TYPE_NAMES[t], "")->on = t == ed.type;
    unsigned have = 0;
    for (int i = 0; i < 12 && F[i].name; i++) {
        int a = ed.map[F[i].at];
        if (a < 32) have |= 1u << a;
        put(TB_BUTTON, i, F[i].x, F[i].y, F[i].w, 32, F[i].name, action_name(a, F[i].kind == F_STICK));
    }
    vw.missing[0] = 0;
    for (int a = TC_ATTACK; a <= TC_GRAB; a++)
        if (!(have >> a & 1) && !(a == TC_JUMP && s[2]) && !(a == TC_JUMP && have >> TC_SHORT_HOP & 1))   /* (a push up jumps too) */
            snprintf(vw.missing + strlen(vw.missing), sizeof vw.missing - strlen(vw.missing), "%s%s", vw.missing[0] ? ", " : "", action_name(a, 0));
    float w = (TC_W - 28 - 18) / 4;
    static const u8 ORDER[4] = {2, 1, 3, 0};
    for (int k = 0; k < 4; k++) {
        int i = ORDER[k];
        put(TB_SWITCH, i, COL0 + (w + 6) * (float)k, 276, w, 32, SW[i], i == 3 ? SENS[s[3] > 2 ? 2 : s[3]] : (i == 1 ? s[1] & 1 : s[i]) ? "on" : "off");
    }
    if (ed.hdr) {   /* (its own two, kept beside A + B smash) */
        put(TB_SWITCH, 4, COL0, 312, w, 32, SW[4], s[1] & 2 ? "taunt" : "special");
        put(TB_SWITCH, 5, COL0 + w + 6, 312, w, 32, SW[5], s[1] & 4 ? "button" : "flick");
    }
    float dx = COL0 + 2 * (w + 6), dw = (TC_W - 14 - dx - 12) / 3;
    put(TB_DO, TC_DO_DEFAULT, dx, 312, dw, 32, "Default", "");
    put(TB_DO, TC_DO_UNDO, dx + dw + 6, 312, dw, 32, "Undo", "");
    put(TB_DO, TC_DO_CLOSE, dx + 2 * (dw + 6), 312, dw, 32, "Done", "");
    vw.over = vw.n;
    vw.over_what[0] = 0;
    if (ed.pick >= 0) {
        u8 a[16];
        const Field *f = &F[ed.pick];
        int n = actions(ed.type, f, a);
        snprintf(vw.over_what, sizeof vw.over_what, "%s", f->name);
        float ow = 210, y0 = 104, x0 = TC_W / 2 - ow - 4;
        for (int i = 0; i < n; i++) put(TB_ACTION, a[i], x0 + (float)(i & 1) * (ow + 8), y0 + 38.0f * (float)(i / 2), ow, 34, action_name(a[i], f->kind == F_STICK), "")->on = ed.map[f->at] == a[i];
    }
    if (ed.sel >= vw.n) ed.sel = vw.n - 1;
    if (ed.pick >= 0 && ed.sel < vw.over) ed.sel = vw.over;
    vw.sel = ed.sel;
}
static void changed(void) { ed.dirty = 1; }
static void unpick(void) {
    int f = ed.pick;
    ed.pick = -1;
    lay();
    ed.sel = find(TB_BUTTON, f);
}
static void to_type(int t) {
    ed.type = (t + TC_TYPES) % TC_TYPES;
    ed.pick = -1;
    lay();
    ed.sel = find(TB_TAB, ed.type);
}
static void press(int i) {
    if (i < 0 || i >= vw.n) return;
    const TagBox b = vw.box[i];
    u8 *s = ed.map + SWITCHES[ed.type];
    switch (b.kind) {
    case TB_TAB: to_type(b.id); break;
    case TB_BUTTON: {
        ed.pick = b.id;
        lay();
        ed.sel = vw.over;
        for (int k = vw.over; k < vw.n; k++) if (vw.box[k].on) ed.sel = k;
        break;
    }
    case TB_SWITCH:
        if (b.id == 1) s[1] ^= 1;   /* (HewDraw Remix keeps its own two in the same byte) */
        else if (b.id == 3) s[3] = (u8)(s[3] >= 2 ? 0 : s[3] + 1);
        else if (b.id > 3) s[1] ^= b.id == 4 ? 2 : 4;
        else s[b.id] = !s[b.id];
        changed();
        break;
    case TB_DO:
        if (b.id == TC_DO_DEFAULT) { memcpy(ed.map + FROM[ed.type], DEFAULTS + FROM[ed.type], ed.type == TC_PRO ? 16 : ed.type == TC_GC ? 15 : 12); changed(); }
        else if (b.id == TC_DO_UNDO) { memcpy(ed.map, ed.was, TC_BYTES); changed(); }
        else ed.open = 0;
        break;
    case TB_ACTION:
        if (ed.pick >= 0 && ed.map[FIELDS[ed.type][ed.pick].at] != b.id) { ed.map[FIELDS[ed.type][ed.pick].at] = (u8)b.id; changed(); }
        unpick();
        break;
    }
}
static void go(int dx, int dy) {   /* (to the nearest box that way) */
    int from = ed.pick >= 0 ? vw.over : 0, to = ed.pick >= 0 ? vw.n : vw.over, best = -1;
    const TagBox *a = &vw.box[ed.sel];
    float ax = a->x + a->w / 2, ay = a->y + a->h / 2, bd = 1e12f;
    for (int i = from; i < to; i++) {
        const TagBox *b = &vw.box[i];
        if (i == ed.sel) continue;
        /* (apart: how far its near edge is that way, and how far beside, none where the two overlap) */
        float along = dx ? (float)dx * (b->x + b->w / 2 - ax) : (float)dy * (b->y + b->h / 2 - ay);
        float ahead = dx > 0 ? b->x - (a->x + a->w) : dx < 0 ? a->x - (b->x + b->w) : dy > 0 ? b->y - (a->y + a->h) : a->y - (b->y + b->h);
        if (along <= 1 || ahead < -1) continue;
        float beside = dx ? fmaxf(0, fmaxf(b->y - (a->y + a->h), a->y - (b->y + b->h))) : fmaxf(0, fmaxf(b->x - (a->x + a->w), a->x - (b->x + b->w)));
        float middle = dx ? fabsf(b->y + b->h / 2 - ay) : fabsf(b->x + b->w / 2 - ax);
        float d = ahead + beside * 3 + (beside > 0 ? 250 : 0) + middle * 0.2f;   /* (one straight that way first, however far) */
        if (d < bd) { bd = d; best = i; }
    }
    if (best >= 0) ed.sel = best;
}
static void key(int k) {
    if (!ed.open || ed.ask) return;
    switch (k) {
    case TC_KEY_UP: go(0, -1); break;
    case TC_KEY_DOWN: go(0, 1); break;
    case TC_KEY_LEFT: go(-1, 0); break;
    case TC_KEY_RIGHT: go(1, 0); break;
    case TC_KEY_OK: press(ed.sel); break;
    case TC_KEY_BACK: if (ed.pick >= 0) unpick(); else ed.open = 0; break;
    case TC_KEY_PREV: to_type(ed.type - 1); break;
    case TC_KEY_NEXT: to_type(ed.type + 1); break;
    }
    lay();
}
static int box_at(float x, float y) {
    for (int i = ed.pick >= 0 ? vw.over : 0; i < (ed.pick >= 0 ? vw.n : vw.over); i++) {
        const TagBox *b = &vw.box[i];
        if (x >= b->x && x < b->x + b->w && y >= b->y - 2 && y < b->y + b->h + 2) return i;
    }
    return -1;
}
int tagc_view(TagView *v) {
    LOCK();
    *v = vw;
    v->open = ed.ask ? 0 : ed.open;
    UNLOCK();
    return v->open;
}
void tagc_key(int k) { LOCK(); key(k); UNLOCK(); }
int tagc_point(float x, float y) {
    LOCK();
    int i = ed.open && !ed.ask ? box_at(x, y) : -1;
    if (i >= 0) vw.sel = ed.sel = i;
    UNLOCK();
    return i;
}
int tagc_click(float x, float y) {
    LOCK();
    int i = ed.open && !ed.ask ? box_at(x, y) : -1;
    if (i >= 0) { ed.sel = i; press(i); lay(); }
    else if (ed.open && ed.pick >= 0) { unpick(); lay(); }   /* (beside the list: it closes) */
    UNLOCK();
    return i >= 0;
}
void tagc_close(void) { LOCK(); ed.open = 0; ed.pick = -1; UNLOCK(); }
int tagc_is_open(void) { return ed.open; }
int tagc_player(void) { return ed.open == 1 ? ed.player : -1; }

/* ==== the game's side ============================================================================= */
#define TAG_ROOT 0x7105314510ull
#define TAG_STRIDE 0xF7D8ull
#define TAG_LAST 60
#define SEEN_NS 250000000ull
static int guest(u64 v) { return (v >= ALIAS_BASE && v < ALIAS_BASE + ALIAS_SIZE) || (v >= HEAP_BASE && v < HEAP_BASE + HEAP_LIMIT); }
static float ldf(u64 a) { u32 v = ld32(a); float f; memcpy(&f, &v, 4); return f; }
static float mtx(u64 p, int i) { return ldf(p + 0x70 + 4 * (u64)i); }
int net_match_now(void);
int hdr_running(void);        /* (host.c) */
int hid_slot_is_gc(u32 id);   /* (hle_hid.c) */

static u64 place(int slot) {   /* (0: the game has not made its list yet) */
    u64 p = ld64(TAG_ROOT);
    if (!guest(p) || !guest(p = ld64(p)) || !guest(p = ld64(p + 0x58)) || !guest(p = ld64(p)) || !guest(p = ld64(p)) || slot < 0 || slot > TAG_LAST) return 0;
    return p + TAG_STRIDE * (u64)slot;
}
static void name_out(u64 a, char *out, size_t cap) {   /* (UTF-16 to UTF-8) */
    u32 n = ld32(a + 8);
    size_t k = 0;
    for (u32 i = 0; i < n && i < 10 && k + 4 < cap; i++) {
        u32 c = ld8(a + 12 + 2 * i) | (u32)ld8(a + 13 + 2 * i) << 8;
        if (c < 0x80) out[k++] = (char)c;
        else if (c < 0x800) { out[k++] = (char)(0xC0 | c >> 6); out[k++] = (char)(0x80 | (c & 63)); }
        else { out[k++] = (char)(0xE0 | c >> 12); out[k++] = (char)(0x80 | (c >> 6 & 63)); out[k++] = (char)(0x80 | (c & 63)); }
    }
    out[k] = 0;
}
/* (under the lock, on the game's thread) the window's opening and what it changed */
static void tick(void) {
    if (ed.open && ed.ask) {
        u64 a = place(ed.slot);
        int filled = 0;
        if (a) for (int i = 0; i < 16; i++) filled |= ld8(a + 0x24 + (u64)i);
        if (!filled) { ed.open = ed.ask = 0; return; }
        for (int i = 0; i < TC_BYTES; i++) ed.map[i] = ed.was[i] = ld8(a + 0x24 + (u64)i);
        name_out(a, ed.name, sizeof ed.name);
        if (!ed.slot) snprintf(ed.name, sizeof ed.name, "No Name");
        ed.hdr = hdr_running();
        ed.pick = -1;
        ed.dirty = 0;
        ed.ask = 0;
        lay();
        ed.sel = find(TB_BUTTON, 0);
        lay();
        fprintf(stderr, "[controls] place %d's controls open (%s)\n", ed.slot, ed.open == 1 ? "character select" : "settings");
    }
    if (!ed.dirty) return;
    ed.dirty = 0;
    u64 a = place(ed.slot);
    if (!a || net_match_now()) return;   /* (an online match: every PC plays with what was sent at its start) */
    for (int i = 0; i < TC_BYTES; i++) if (ld8(a + 0x24 + (u64)i) != ed.map[i]) st8(a + 0x24 + (u64)i, ed.map[i]);
}
static void open_(int how, int slot, int player, float x) {
    ed.ask = 1;
    ed.slot = slot;
    ed.player = player;
    ed.x = x;
    ed.type = hid_slot_is_gc((u32)(player < 0 ? 0 : player)) ? TC_GC : TC_PRO;
    ed.open = how;
}
int tagc_open_noname(void) {
    if (net_match_now()) return 0;
    LOCK();
    int ok = place(0) != 0;
    if (ok) open_(2, 0, -1, 0);
    UNLOCK();
    return ok;
}

/* the lists of names that are open: up to 8, a player's each */
typedef struct { u64 menu, at; int player, rows, off, on_gear, n; float x; struct { float x, y, size; int tag, row; } g[16]; int focus, over; } List;   /* (off: open, but its names not in sight or not the game's; over: the row whose gear the pointer is on, 0 none) */
static List lists[8];
/* A place is an open list's only: the game updates every panel's list at every frame, the closed ones too, and once those took
 * places as well, the one just opened - not drawn yet, so with no time of its own - lost its place to the next panel before
 * its first gear (2026-12-25: none was ever seen in the game). A new one: a free place, else the one longest unseen. */
static List *list_of(u64 menu, int make) {
    List *old = NULL;
    for (int i = 0; i < 8; i++) {
        if (lists[i].menu == menu) return &lists[i];
        if (!old || (old->menu && (!lists[i].menu || lists[i].at < old->at))) old = &lists[i];
    }
    if (!make) return NULL;
    memset(old, 0, sizeof *old);
    old->menu = menu;
    old->at = rt_now_ns();
    old->player = -1;
    return old;
}
static int up(const List *l) { return l->menu && !l->off && rt_now_ns() - l->at < SEEN_NS; }

void tagc_scene(u64 scene) {   /* (whose panel has which list: as hle_cursor_mouse.c reads the panels) */
    u64 b = guest(scene) ? ld64(scene + 0x250) : 0, e = b ? ld64(scene + 0x258) : 0, o;
    if (!guest(b) || e < b || e - b > 16 * 16) return;
    LOCK();
    for (u64 at = b; at < e; at += 16) {
        u64 p = ld64(at + 8), m;
        if (!guest(p) || ld8(p + 0x6bc) || !guest(m = ld64(p + 0x608)) || !guest(o = ld64(p + 0x688)) || !guest(o = ld64(o + 8))) continue;
        List *l = list_of(m, 0);
        if (l) l->player = (i32)ld32(o + 0x28);
    }
    UNLOCK();
}
static int name_at(u64 m, u64 k) {   /* (the k-th of the names there are: its place) */
    u64 n = ld64(m + 0x30), i = ld64(m + 0x28) + k, b = ld64(m + 0x10);
    if (k >= n || n > 256 || !guest(b) || !guest(b = ld64(b + (i >> 10) * 8))) return -1;
    return (i32)ld32(b + (i & 0x3ff) * 4);
}
static int seen(u64 p) {   /* (it and every pane over it shown) */
    for (int d = 0; p && d < 32; d++, p = ld64(p + 0x18)) {
        if (!guest(p) || !(ld8(p + 0x58) & 1)) return 0;
        if (!ld64(p + 0x18)) return 1;
    }
    return 0;
}
static int said_gears;
static void look(u64 m) {
    if (ld8(m + 0xdc)) {   /* (closed) */
        List *was = list_of(m, 0);
        if (was) memset(was, 0, sizeof *was);
        return;
    }
    List *l = list_of(m, 0);
    if (!l) { l = list_of(m, 1); l->rows = !hdr_running(); }   /* (open, and its opening not seen: the game's own rows, but for HewDraw Remix's) */
    u64 w = ld64(m + 0x70);
    l->n = 0;
    l->at = rt_now_ns();
    l->off = ld8(m + 0xd4) || !guest(w) || !l->rows;
    if (l->off) { l->on_gear = l->over = 0; return; }
    if (!said_gears) { said_gears = 1; fprintf(stderr, "[controls] a panel's names are open: %d of them\n", (int)ld64(m + 0x30) - 1); }
    l->focus = (i32)ld32(w + 0x2a0);
    u64 v = ld64(w + 0x168), e = ld64(w + 0x170);
    for (int guard = 64; guest(v) && v < e && guard-- > 0; v += 8) {
        u64 it = ld64(v), b, hit, tag;
        if (!guest(it) || !guest(b = ld64(it + 0x28)) || !guest(hit = ld64(b + 0x68)) || !seen(hit)) continue;
        int row = (i32)ld32(it + 0x30);
        if (row < 1 || row >= (i32)ld32(w + 0x288)) continue;
        int t = name_at(m, (u64)row - 1);
        if (t < 1 || t > TAG_LAST || !(tag = place(t)) || ld8(tag) != 1 || !ld32(tag + 8)) continue;   /* (no name: that one's in the settings menu) */
        float bw = ldf(hit + 0x50) * fabsf(mtx(hit, 0)), bh = ldf(hit + 0x54) * fabsf(mtx(hit, 5)), x = mtx(hit, 3), y = mtx(hit, 7);
        l->x = x;
        if (540 - y < ldf(w + 0x210) - 2 || 540 - y > ldf(w + 0x214) + 2 || bh < 8 || l->n >= 16) continue;   /* (scrolled out of the list) */
        l->g[l->n].x = x + bw / 2 + bh * 0.62f + bh * 0.4f;   /* (past the list's own bar) */
        l->g[l->n].y = y;
        l->g[l->n].size = bh * 0.8f;
        l->g[l->n].tag = t;
        l->g[l->n++].row = row;
    }
}
static int gear_of(const List *l, int row) { for (int i = 0; i < l->n; i++) if (l->g[i].row == row) return i; return -1; }
int tagc_gears(TagGear *g, int max) {
    int n = 0;
    LOCK();
    for (int i = 0; i < 8 && !ed.open; i++)
        for (int k = 0; up(&lists[i]) && k < lists[i].n && n < max; k++)
            g[n++] = (TagGear){lists[i].g[k].x, lists[i].g[k].y, lists[i].g[k].size, (lists[i].on_gear && lists[i].g[k].row == lists[i].focus) || lists[i].g[k].row == lists[i].over};
    UNLOCK();
    return n;
}
static void open_gear(List *l, int k) {
    float half = 960 - TC_W / 2 - 6;
    l->on_gear = 0;
    l->over = 0;
    open_(1, l->g[k].tag, l->player < 0 ? 0 : l->player, fminf(half, fmaxf(-half, l->x)));
}

static GuestFn *update_orig, *opens_orig, *row_orig;
static void names_update(Cpu *c) {
    u64 m = c->x[0];
    update_orig(c);
    LOCK();
    if (guest(m)) look(m);
    if (ed.open == 1) { int any = 0; for (int i = 0; i < 8; i++) any |= up(&lists[i]) && lists[i].player == ed.player; if (!any && !ed.ask) ed.open = 0; }
    tick();
    UNLOCK();
}
static void names_open(Cpu *c) {
    u64 m = c->x[0];
    LOCK();
    if (guest(m)) list_of(m, 1)->rows = 0;   /* (until the game writes one) */
    UNLOCK();
    opens_orig(c);
}
static void names_row(Cpu *c) {
    u64 m = c->x[0];
    LOCK();
    if (guest(m)) list_of(m, 1)->rows = 1;
    UNLOCK();
    row_orig(c);
}

/* the pointer: player 1's list, or its window */
int tagc_mouse(float x, float y, int moved, int click, int back) {
    int r = 0;
    LOCK();
    if (ed.open == 1 && !ed.player) {
        float wx = x - (ed.x - TC_W / 2), wy = -(y - (-528 + TC_H));
        int i = ed.ask ? -1 : box_at(wx, wy);
        r = i >= 0 ? 2 : 1;
        if (i >= 0 && (moved || click)) vw.sel = ed.sel = i;   /* (a pointer left lying there does not hold a controller up) */
        if (back) key(TC_KEY_BACK);
        else if (click && i >= 0) { press(i); lay(); }
        else if (click && ed.pick >= 0) { unpick(); lay(); }
        tick();
    } else if (!ed.open)
        for (int i = 0; i < 8 && !r; i++) {
            List *l = &lists[i];
            if (!up(l) || l->player) continue;
            int on = -1;
            for (int k = 0; k < l->n; k++) if (fabsf(x - l->g[k].x) <= l->g[k].size * 0.6f && fabsf(y - l->g[k].y) <= l->g[k].size * 0.6f) on = k;
            l->over = on >= 0 ? l->g[on].row : 0;
            if (on >= 0) { r = 2; if (click) open_gear(l, on); }
        }
    UNLOCK();
    return r;
}

/* a controller's buttons on their way to the game (player id's): the window's while it is that player's, and a gear's */
enum { B_A = 0, B_B = 1, B_L = 6, B_R = 7, B_PLUS = 10, B_LEFT = 12, B_UP = 13, B_RIGHT = 14, B_DOWN = 15 };
u64 tagc_buttons(u32 id, u64 buttons, int *lx, int *ly, int *rx, int *ry, int *lt, int *rt) {
    static struct { u64 was, next; int hold; } st[8];
    if (id >= 8) return buttons;
    u64 all = buttons & 0xffff, now = rt_now_ns();
    if (*lx < -16384) all |= 1ull << B_LEFT; else if (*lx > 16384) all |= 1ull << B_RIGHT;
    if (*ly > 16384) all |= 1ull << B_UP; else if (*ly < -16384) all |= 1ull << B_DOWN;
    u64 down = all & ~st[id].was, dirs = 15ull << B_LEFT;
    if (down & dirs) st[id].next = now + 350000000ull;
    else if ((all & dirs) && now >= st[id].next) { down |= all & dirs; st[id].next = now + 90000000ull; }   /* (held: on and on) */
    st[id].was = all;
    LOCK();
    int mine = ed.open == 1 && ed.player == (int)id;
    if (mine) {
        static const struct { int bit, key; } K[] = {{B_UP, TC_KEY_UP}, {B_DOWN, TC_KEY_DOWN}, {B_LEFT, TC_KEY_LEFT}, {B_RIGHT, TC_KEY_RIGHT},
                                                     {B_L, TC_KEY_PREV}, {B_R, TC_KEY_NEXT}, {B_A, TC_KEY_OK}, {B_B, TC_KEY_BACK}};
        for (int i = 0; i < 8 && ed.open == 1; i++) if (down >> K[i].bit & 1) key(K[i].key);
        if (ed.open == 1 && (down >> B_PLUS & 1)) ed.open = 0;
        tick();
        st[id].hold = 1;
    } else if (!ed.open)
        for (int i = 0; i < 8; i++) {
            List *l = &lists[i];
            if (!up(l) || l->player != (int)id) continue;
            int k = gear_of(l, l->focus);
            if (k < 0) { l->on_gear = 0; continue; }
            if (!l->on_gear && (down >> B_RIGHT & 1)) l->on_gear = 1;
            else if (l->on_gear && (down & (1ull << B_LEFT | 1ull << B_B))) { l->on_gear = 0; st[id].hold = 1; }
            else if (l->on_gear && (down >> B_A & 1)) { open_gear(l, k); st[id].hold = 1; }
        }
    UNLOCK();
    if (st[id].hold) {   /* (till all is let go: the press that closed it is not the game's) */
        if (!mine && !all) st[id].hold = 0;
        *lx = *ly = *rx = *ry = *lt = *rt = 0;
        return 0;
    }
    return buttons;
}

/* (the settings menu's: what it changes is written on the game's thread too) */
static void each_frame(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    if (ed.open != 2 && !ed.dirty) return;
    LOCK();
    tick();
    UNLOCK();
}
void tagc_install(void) {
    u64 a = rt_hook_function(0x71019f9b50ull, rt_native(names_update, "a panel's names: the gears")), b = rt_hook_function(0x71019fa730ull, rt_native(names_open, "a panel's names open")),
        d = rt_hook_function(0x71019f67b0ull, rt_native(names_row, "a panel's names: a row"));
    if (a) update_orig = rt_lookup(a);
    if (b) opens_orig = rt_lookup(b);
    if (d) row_orig = rt_lookup(d);
    frame_hook_add(FRAME_HOOK_END, 430, NULL, each_frame, NULL);
    fprintf(stderr, "[controls] the names' gears: %s\n", a && b && d ? "on" : "NOT hooked");
}
