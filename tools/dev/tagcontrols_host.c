/* A panel's list of names as hle_tag_controls.c finds it, made in memory without the game: the game's list of names with
 * their controls, the menu, its rows (tests/test_tag_controls.py; tools/dev/menushot.sh with FAKE_NAMES=<how many>).
 * hle_tag_controls.c is taken in whole, for its hooks to be called as the game would.
 *
 * Commands, one a line: names <n>, frames <n>, row <the list's focus>, player <0..7>, hdr <0|1>, gc <0|1>, online <0|1>,
 * hdrmenu (HewDraw Remix's text menu over the rows), letters <0|1>, pad <id> <A+LEFT+..|-> [polls], mouse <x> <y> [click|back|still],
 * gears, view, place <k> (its controls), noname, key <0..7>, point <x> <y>, press <x> <y>. */
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include "../../runtime/hle_tag_controls.c"

#define BASE2 (ALIAS_BASE + 0x20000000ull)
static u64 at2, list0, menu, wid, hits[64];
static u64 room2(u64 n) { u64 r = at2; at2 += (n + 63) & ~63ull; return r; }
static void qf(u64 a, float v) { memcpy((void *)a, &v, 4); }
static void qq(u64 a, u64 v) { memcpy((void *)a, &v, 8); }
static int nnames, fake_hdr, fake_gc, fake_net, fake_focus, fake_letters, fake_theirs;
int hdr_running(void) { return fake_hdr; }
int hid_slot_is_gc(u32 id) { (void)id; return fake_gc; }
#ifndef MENU_PICTURE
int net_match_now(void) { return fake_net; }
static u64 now_ = 1000000000ull;
u64 rt_now_ns(void) { return now_; }
u64 rt_hook_function(u64 fn, u64 with) { (void)with; return fn; }
u64 rt_native(GuestFn *fn, const char *name) { (void)fn; (void)name; return 1; }
static void nothing(Cpu *c) { (void)c; }
GuestFn *rt_lookup(u64 a) { (void)a; return nothing; }
#else
static void nothing(Cpu *c) { (void)c; }
#endif
int frame_hook_add(int point, int order, FrameHookFn *b, FrameHookFn *a, void *ctx) { (void)point; (void)order; (void)b; (void)a; (void)ctx; return 1; }

static void map2(u64 a, u64 n) { if (mmap((void *)a, n, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0) != (void *)a) { perror("mmap"); exit(2); } }
static u64 scene;
static void fake_names(int n, float px, float py, float size) {
    static const char *const N[] = {"MARC", "Zig", "J\303\211R\303\224ME", "STEVEMAIN1", "aV", "TWELVE"};
    nnames = n;
    static int mapped;   /* (again: the screen made anew, its menus elsewhere) */
    if (!mapped++) { map2(BASE2, 32 << 20); map2(0x7105314000ull, 4096); at2 = BASE2 + 64; }
    list0 = room2(TAG_STRIDE * 61);
    u64 a = room2(8), b = room2(0x60), d = room2(8), e = room2(8), f = room2(8);
    qq(TAG_ROOT, a); qq(a, b); qq(b + 0x58, d); qq(d, e); qq(e, list0); (void)f;
    for (int i = 0; i <= 60; i++) {
        u64 t = list0 + TAG_STRIDE * (u64)i;
        memcpy((void *)(t + 0x24), DEFAULTS, TC_BYTES);
        *(u32 *)(t + 4) = 0x811c9dc5;
        if (i < 1 || i > n) continue;
        *(u32 *)t = 1;
        int k = 0;
        for (const u8 *s = (const u8 *)N[(i - 1) % 6]; *s; k++) {
            u16 c = *s < 0x80 ? *s : (u16)((*s & 31) << 6 | (s[1] & 63));
            s += *s < 0x80 ? 1 : 2;
            *(u16 *)(t + 12 + 2 * (u64)k) = c;
        }
        *(u32 *)(t + 8) = (u32)k;
    }
    menu = room2(0x100); wid = room2(0x400);
    u64 blocks = room2(16), block = room2(0x1000);
    qq(menu + 0x10, blocks); qq(blocks, block); qq(menu + 0x28, 3); qq(menu + 0x30, (u64)n + 1);
    for (int i = 0; i <= n; i++) *(u32 *)(block + 4 * (u64)(3 + i)) = (u32)i;   /* (no name first) */
    qq(menu + 0x70, wid);
    *(i32 *)(wid + 0x288) = n + 2;
    qf(wid + 0x210, 540 - py - size * 170); qf(wid + 0x214, 540 - py + size * 190);
    u64 v = room2(8 * 16);
    qq(wid + 0x168, v); qq(wid + 0x170, v + 8 * (u64)(n + 2));
    for (int i = 0; i < n + 2; i++) {
        u64 it = room2(0x40), bt = room2(0x200), hit = room2(0x100);
        qq(v + 8 * (u64)i, it); qq(it + 0x28, bt); qq(bt + 0x68, hit); *(i32 *)(it + 0x30) = i;
        *(u8 *)(hit + 0x58) = 1;
        qf(hit + 0x50, 310); qf(hit + 0x54, 60); qf(hit + 0x70, size); qf(hit + 0x70 + 20, size);
        qf(hit + 0x70 + 12, px); qf(hit + 0x70 + 28, py + size * (150 - 60.0f * (float)i));
        hits[i] = hit;
    }
    scene = room2(0x300);
    u64 pv = room2(16), p = room2(0x800), h = room2(16), o = room2(0x40);
    qq(scene + 0x250, pv); qq(scene + 0x258, pv + 16); qq(pv + 8, p); qq(p + 0x608, menu); qq(p + 0x688, h); qq(h + 8, o);
    update_orig = opens_orig = row_orig = nothing;
    Cpu *c = calloc(1, sizeof *c);
    c->x[0] = menu;
    names_open(c);
    names_row(c);
    free(c);
}
/* (the screen's other panels: each has its own names' menu, closed, updated by the game at every frame as the open one is) */
static u64 fake_others[16];
static int fake_other_n;
static void fake_panels(int n) {
    fake_other_n = n;
    for (int i = 0; i < n; i++) { fake_others[i] = room2(0x100); *(u8 *)(fake_others[i] + 0xdc) = 1; qq(fake_others[i] + 0x70, wid); }
}
static void fake_open(void) {   /* (closed and opened again, by a panel updated before the others) */
    Cpu *c = calloc(1, sizeof *c);
    c->x[0] = menu; *(u8 *)(menu + 0xdc) = 1; names_update(c);
    c->x[0] = menu; names_open(c); names_row(c); *(u8 *)(menu + 0xdc) = 0;
    for (int i = 0; i < fake_other_n; i++) { c->x[0] = fake_others[i]; names_update(c); }
    free(c);
}
static void fake_player(int k) { *(i32 *)(ld64(ld64(ld64(ld64(scene + 0x250) + 8) + 0x688) + 8) + 0x28) = k; }
void fake_names_frame(void) {
    static Cpu *c;
    if (!menu) return;
    if (!c) c = calloc(1, sizeof *c);
    *(i32 *)(wid + 0x2a0) = fake_focus;
    *(u8 *)(menu + 0xd4) = (u8)fake_letters;
    c->x[0] = menu;
    if (fake_theirs == 1) { fake_theirs = 2; names_open(c); }   /* (its rows written by the other's code: names_row not called) */
    names_update(c);
    for (int i = 0; i < fake_other_n; i++) { c->x[0] = fake_others[i]; names_update(c); }
    tagc_scene(scene);
    each_frame(c, NULL, NULL);
}
#ifndef MENU_PICTURE
int main(void) {
    char line[200], w[80];
    while (fgets(line, sizeof line, stdin)) {
        int a = 0, n = 1;
        float x, y;
        if (sscanf(line, "names %d", &a) == 1) fake_names(a, -300, -330, 1);
        else if (sscanf(line, "frames %d", &a) == 1) while (a-- > 0) { now_ += 16666667; fake_names_frame(); }
        else if (sscanf(line, "gone %d", &a) == 1) now_ += (u64)a * 1000000;
        else if (sscanf(line, "row %d", &a) == 1) fake_focus = a;
        else if (sscanf(line, "panels %d", &a) == 1) fake_panels(a);
        else if (!strncmp(line, "open", 4)) fake_open();
        else if (sscanf(line, "player %d", &a) == 1) fake_player(a);
        else if (sscanf(line, "hdr %d", &a) == 1) fake_hdr = a;
        else if (sscanf(line, "gc %d", &a) == 1) fake_gc = a;
        else if (sscanf(line, "online %d", &a) == 1) fake_net = a;
        else if (sscanf(line, "letters %d", &a) == 1) fake_letters = a;
        else if (!strncmp(line, "hdrmenu", 7)) fake_theirs = 1;
        else if (!strncmp(line, "noname", 6)) printf("noname %d\n", tagc_open_noname());
        else if (sscanf(line, "key %d", &a) == 1) tagc_key(a);
        else if (sscanf(line, "point %f %f", &x, &y) == 2) printf("point %d\n", tagc_point(x, y));
        else if (sscanf(line, "press %f %f", &x, &y) == 2) printf("press %d\n", tagc_click(x, y));
        else if (sscanf(line, "pad %d %79s %d", &a, w, &n) >= 2) {
            static const struct { const char *s; int b; } B[] = {{"A", 0}, {"B", 1}, {"L", 6}, {"R", 7}, {"PLUS", 10}, {"LEFT", 12}, {"UP", 13}, {"RIGHT", 14}, {"DOWN", 15}};
            u64 b = 0;
            for (char *t = strtok(w, "+"); t; t = strtok(NULL, "+")) for (int k = 0; k < 9; k++) if (!strcmp(t, B[k].s)) b |= 1ull << B[k].b;
            u64 out = 0;
            for (int k = 0; k < n; k++) { int s[6] = {0}; now_ += 5000000; out = tagc_buttons((u32)a, b, s, s + 1, s + 2, s + 3, s + 4, s + 5); fake_names_frame(); }
            printf("pad %llx\n", (unsigned long long)out);
        } else if (sscanf(line, "mouse %f %f %79s", &x, &y, w) >= 2) {
            if (sscanf(line, "mouse %*f %*f %79s", w) < 1) w[0] = 0;
            printf("mouse %d\n", tagc_mouse(x, y, strcmp(w, "still") != 0, !strcmp(w, "click"), !strcmp(w, "back")));
            fake_names_frame();
        } else if (!strncmp(line, "gears", 5)) {
            TagGear g[16];
            n = tagc_gears(g, 16);
            printf("gears %d", n);
            for (a = 0; a < n; a++) printf(" %.0f,%.0f,%.0f%s", g[a].x, g[a].y, g[a].size, g[a].lit ? "*" : "");
            printf("\n");
        } else if (!strncmp(line, "view", 4)) {
            static TagView v;
            tagc_view(&v);
            printf("view %d type %d name [%s] changed %d list %d [%s] missing [%s] at %.0f sel [%s|%s]\n", v.open, v.type, v.name, v.changed, v.n - v.over, v.over_what, v.missing, v.x,
                   v.box[v.sel].label, v.box[v.sel].value);
            for (a = 0; a < v.n; a++) printf("box %d %d %g %g %g %g %d [%s] [%s]\n", v.box[a].kind, v.box[a].id, v.box[a].x, v.box[a].y, v.box[a].w, v.box[a].h, v.box[a].on, v.box[a].label, v.box[a].value);
        } else if (sscanf(line, "place %d", &a) == 1) {
            printf("place %d:", a);
            for (n = 0; n < 0x50; n++) printf(" %d", ld8(list0 + TAG_STRIDE * (u64)a + 0x24 + (u64)n));
            printf("\n");
        } else printf("? %s", line);
    }
    return 0;
}
#else
static void *names_run(void *x) {
    (void)x;
    const char *k = getenv("FAKE_NAMES_KEYS");   /* (what the pad does, 100 ms each: RIGHT,A,..) */
    char keys[400];
    snprintf(keys, sizeof keys, "%s", k ? k : "");
    char *p = keys;
    for (int f = 0;; f++) {
        int s[6] = {0};
        u64 b = 0;
        fake_names_frame();
        if (f > 20 && f % 12 < 4 && *p) {
            static const struct { const char *s; int b; } B[] = {{"A", 0}, {"B", 1}, {"L", 6}, {"R", 7}, {"LEFT", 12}, {"UP", 13}, {"RIGHT", 14}, {"DOWN", 15}};
            size_t n = strcspn(p, ",");
            for (int i = 0; i < 8; i++) if (strlen(B[i].s) == n && !strncmp(p, B[i].s, n)) b = 1ull << B[i].b;
        }
        tagc_buttons(0, b, s, s + 1, s + 2, s + 3, s + 4, s + 5);
        if (f > 20 && f % 12 == 5 && *p) { p += strcspn(p, ","); if (*p) p++; }
        usleep(6000);
    }
    return NULL;
}
__attribute__((constructor)) static void names_start(void) {
    pthread_t t;
    const char *n = getenv("FAKE_NAMES");
    if (!n) return;
    fake_hdr = getenv("FAKE_HDR") != NULL;
    fake_gc = getenv("FAKE_GC") != NULL;
    fake_focus = 3;
    fake_names(atoi(n), getenv("FAKE_NAMES_X") ? (float)atof(getenv("FAKE_NAMES_X")) : -506, -330, 1);
    pthread_create(&t, NULL, names_run, NULL);
}
#endif
