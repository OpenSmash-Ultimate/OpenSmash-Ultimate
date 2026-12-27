/* HDR's custom modes and online play (runtime/hle_applet.c), for tests/test_web_picks.py: hle_applet.c itself, with a made-up
 * HDR (its three functions, and Minus at the character select asking for its page) and a made-up character select screen.
 *   Windows: clang-cl /O1 <cc.CFLAGS> tools/dev/webmodestest.c runtime/hle_web_picks.c
 * Prints a line for each check that fails and "N checks, M failed". */
#define _CRT_SECURE_NO_WARNINGS
#include "../../runtime/hle_applet.c"

static int checks, failed;
#define CHECK(ok, ...) do { checks++; if (!(ok)) { failed++; printf("FAILED line %d: ", __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

/* ---- the made-up HDR ---- */
enum { IS_ON = 0x1000, RESET = 0x2000, SCREEN = 0x3000 };
static int hdr_here = 1, reset_here = 1, hdr_on, resets, minus, screens;
static char answered[0x1000], toast_last[200];
static u8 answer[0x2000], arg_page[0x2000], screen[0xe00];
static u64 at(void *p) { return (u64)(uintptr_t)p - RT_MEMBASE; }

static void ask_page(void) {
    Cpu c = {0};
    c.x[0] = at(answer); c.x[1] = at(arg_page);
    memset(answer, 0, sizeof answer);
    hle__ZN2nn3web19ShowOfflineHtmlPageEPNS0_26OfflineHtmlPageReturnValueERKNS0_22ShowOfflineHtmlPageArgE(&c);
    snprintf(answered, sizeof answered, "%s", (char *)answer + 8);
    hdr_on = strcmp(answered, "http://localhost/") && answered[0];   /* (as HDR's open_modes_session) */
}
u64 rt_symbol(const char *name) {
    if (!hdr_here) return 0;
    return !strcmp(name, "hdr__game_modes__is_custom_mode") ? IS_ON : !strcmp(name, "hdr__game_modes__reset_custom_mode") && reset_here ? RESET : 0;
}
void rt_call(Cpu *c, u64 fn) {
    if (fn == IS_ON) c->x[0] = 0xabcd00 | hdr_on;   /* (a bool: the low byte only) */
    else if (fn == RESET) { hdr_on = 0; resets++; c->x[0] = 0xdead; }
    else if (fn == SCREEN) { screens++; if (minus) { minus = 0; ask_page(); } }
}
void menu_toast(const char *text) { snprintf(toast_last, sizeof toast_last, "%s", text); }

/* ---- the made-up screen ---- */
static int button = -1;
void menu_corner(const char *modes, int lit) { (void)lit; button = modes != NULL; }
int menu_corner_hit(float x, float y) { (void)x; (void)y; return 0; }
static void frame(u32 kind, u32 wireless) {
    Cpu c = {0};
    *(u32 *)(screen + 0x16c) = kind; *(u32 *)(screen + 0x170) = wireless;
    c.x[0] = at(screen); c.x[5] = 77;
    button = -1;
    css_loop(&c);
    CHECK(c.x[0] == at(screen) && c.x[5] == 77, "the screen's own registers stay");
}

/* ---- the settings menu's page of switches ---- */
static int opened, ran, picked = -1;   /* (picked: what the list is left with: -1 open still, 0 backed out, 1 Done with the first mode on) */
int menu_picks_busy(void) { return 0; }
int menu_picks_open(const char *title, const MenuPick *toggles, int n, int max_on, const MenuPick *cycle, int nc, const int *on, int at_, int live) {
    (void)title; (void)toggles; (void)n; (void)max_on; (void)cycle; (void)nc; (void)on; (void)at_; (void)live;
    opened++;
    return 1;
}
int menu_picks_done(int *on, int *cycle_at) { int ok = picked; picked = -1; if (ok == 1) { on[0] = 1; *cycle_at = 0; } return ok; }
int menu_picks_run(const char *title, const MenuPick *toggles, int n, int max_on, const MenuPick *cycle, int nc, int *on, int *cycle_at) {
    (void)title; (void)toggles; (void)n; (void)max_on; (void)cycle; (void)nc;
    ran++; on[0] = 1; *cycle_at = 0;
    return 1;
}

/* ---- the rest of what hle_applet.c asks of the runtime, not used here ---- */
const char *rt_data_dir;
u64 rt_native(GuestFn *fn, const char *name) { (void)fn; (void)name; return 0x4000; }
u64 rt_hook_function(u64 target, u64 with) { (void)target; (void)with; return SCREEN; }
void watchdog_pause(int on) { (void)on; }
void *gfx_window_handle(void) { return NULL; }
int menu_osk_run(const char *t, const char *g, const char *i, int a, int b, char *o, size_t n) { (void)t; (void)g; (void)i; (void)a; (void)b; (void)o; (void)n; return -1; }

static void poll_now(void) { Sleep(60); web_modes_poll(); }
static void pad(void) { u64 b = 0; web_modes_pad(0, &b); minus = (b >> 11) & 1; }
static void pick(void) {   /* the player at an offline character select: the list, the first mode, Done */
    int was = opened;
    minus = 1; frame(0, 0);
    CHECK(opened == was + 1, "Minus opens the list offline");
    picked = 1; poll_now(); pad();
    CHECK(minus, "Done presses Minus for HDR");
    frame(0, 0);
    CHECK(hdr_on && !strcmp(answered, "http://localhost/alpha"), "the mode is on: %s", answered);
}

int main(int argc, char **argv) {
    if (argc < 2) { fprintf(stderr, "webmodestest DATA_DIR\n"); return 2; }
    rt_data_dir = argv[1];
    strcpy((char *)arg_page + 0x40, "made.htdocs/index.html");
    poll_now();
    CHECK(css_next == SCREEN, "the screen's loop is hooked");
    /* offline: as before */
    pick();
    frame(0, 0); frame(0xb, 0); for (int i = 0; i < 20; i++) frame(0, 0);
    CHECK(hdr_on && !resets && css_up, "Smash and Training keep it, with the button");
    /* an arena's and Local Wireless's character select: off from the first frame, before HDR's own code runs */
    static const u32 AT[][2] = {{0x13, 0}, {0, 1}, {0xb, 1}, {0x13, 1}};
    for (int i = 0; i < 4; i++) {
        if (!hdr_on) pick();
        int was = resets, lists = opened;
        toast_last[0] = 0;
        frame(AT[i][0], AT[i][1]);
        CHECK(!hdr_on && resets == was + 1 && *toast_last, "kind %#x, wireless %u: off, and said", AT[i][0], AT[i][1]);
        CHECK(!css_up, "no button there");
        frame(AT[i][0], AT[i][1]);
        CHECK(resets == was + 1, "once");
        minus = 1; frame(AT[i][0], AT[i][1]);
        CHECK(!hdr_on && opened == lists && !strcmp(answered, "http://localhost/"), "Minus there turns none on: %s", answered);
        poll_now(); pad();
        CHECK(!minus, "nothing left waiting for HDR");
    }
    /* a list that no character select sees (held R at a ruleset, a room's d-pad): off as the networked match is set up */
    ask_page();
    CHECK(ran == 1 && hdr_on, "a page outside the character select is asked for as before");
    int was = resets;
    Cpu c = {0}, keep;
    c.x[0] = 5; c.x[1] = 0; c.x[30] = 9; keep = c;
    web_modes_online(&c);
    CHECK(!hdr_on && resets == was + 1 && !memcmp(&c, &keep, sizeof c), "off at the set-up, the game's registers as they were");
    web_modes_online(&c);
    CHECK(resets == was + 1, "none on: nothing done");
    pick();   /* (and offline afterwards they can be had again) */
    /* without HDR, or an HDR without the way to reset: no crash */
    reset_here = 0; web_modes_online(&c);
    CHECK(hdr_on, "said in the log only");
    hdr_here = 0; web_modes_online(&c); frame(0x13, 0);
    CHECK(resets == was + 1, "no HDR: nothing");
    printf("%d checks, %d failed\n", checks, failed);
    return failed != 0;
}
