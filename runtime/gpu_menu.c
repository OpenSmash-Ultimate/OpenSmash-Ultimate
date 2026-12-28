/* The settings menu (gpu_menu.h): display.ini, controllers.ini and the online_*.txt files,
 * changed from inside the game. Every change is saved at once (hle_settings.c keeps the files'
 * comments); the ones the game can take while running take effect at once, the others at its
 * next start, which the menu can do (Game > Restart).
 *
 * It runs on the vsync thread, inside the renderer's present: menu_frame reads the pads (their
 * console buttons, as the game would get them) and the keys the window queued, menu_draw
 * draws it over the picture with the overlay's quads. Pages: Display, Controllers (with a page
 * of a pad's buttons), Online, Game, Lobby (the online lobby's room browser and matchmaking, in
 * netplay version 3: net.h).
 *
 * The pages are tabs across the top, switched with L / R (Q / E, Page Up / Page Down, Tab); a page's
 * rows are a list under them, scrolled when they don't fit, and under the list Restart game and Quit
 * game, which the cursor reaches past a page's last row (or above its first).
 *
 * Tests: SSBU_MENU_AT=<seconds> opens it then; SSBU_MENU_KEYS="<seconds>:<key>,..." presses
 * UP DOWN LEFT RIGHT ENTER ESC TAB BKSP DEL, the pad's A B Y L R PLUS, SHOT (a screenshot with
 * the menu), or types =<text>; SSBU_MENU_OSK="<seconds>:<title>" opens the software keyboard
 * then as the game would (what is typed is logged, nobody waits for it). */
#define _CRT_SECURE_NO_WARNINGS
#include <math.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "config_folder.h"
#include "display.h"
#include "gpu_backend.h"   /* (ShaderPrep) */
#include "gpu_menu.h"
#include "gpu_news.h"
#include "audio.h"
#include "gpu_overlay.h"
#include "select_screens.h"
static const char *const ONLINE_STAGES[SEL_ONLINE_MODES] = {"tournament legal", "all stages", "your own list"};
#include "tag_controls.h"
int net_match_now(void); /* (host.c) */
#include "gpu_renderer.h"
#include "language.h"
#include "ui_locale.h"
#include "ui_utf8.h"
#include "mod_switch.h"
#include "net.h"
#include "pad.h"
#include "padusb.h"
#include "game_audio.h"
#include "settings.h"
#include "sim_version.h"

int gfx_window_focused(void);
void gfx_closing(void); /* (gpu_d3d11.c) the game is about to end */
#ifdef _WIN32
#define D3D11_WORDS "Direct3D 11"
#else
#define D3D11_WORDS "DXVK"
#endif
#ifdef _WIN32
int gfx_adapter_names(char names[][64], int max); /* (gpu_d3d11.c) the graphics cards, fastest first */
#endif


static volatile int open_, releasing;
static volatile int news_open_;   /* the news window (below) */
static volatile int wait_on;      /* the wait for the shaders before the first picture (menu_shader_wait) */
int menu_is_open(void) { return open_ || news_open_ || wait_on; }   /* (the window's keys and pointer come here: the news window's too) */
int menu_blocks_input(void) { return open_ || news_open_ || wait_on || releasing; }

/* ---- messages ------------------------------------------------------------------------- */
static SRWLOCK toast_lock = SRWLOCK_INIT;
static char toast[480];
static ULONGLONG toast_until; /* 1: not shown yet (its time starts at the first draw) */
static ULONGLONG toast_ms;

static void toast_for(const char *text, unsigned ms)
{
    AcquireSRWLockExclusive(&toast_lock);
    snprintf(toast, sizeof toast, "%s", text);
    toast_until = 1;
    toast_ms = ms;
    ReleaseSRWLockExclusive(&toast_lock);
}

void menu_toast(const char *text) { toast_for(text, 4000); }

static char corner[240]; /* (menu_corner; toast_lock) */
static volatile LONG corner_on, corner_lit, corner_w; /* (corner_w: its width as drawn last, in 1080p pixels) */
#define CORNER_X 40 /* right of the character select's title, in the green strip (1080p pixels from the middle, and from the top) */
#define CORNER_Y 10
#define CORNER_H 58
#define CORNER_MOST 880
void menu_corner(const char *modes, int lit)
{
    AcquireSRWLockExclusive(&toast_lock);
    snprintf(corner, sizeof corner, "%s%s%s", ui_text("Custom Modes"), modes && *modes ? ": " : "", modes ? modes : "");
    InterlockedExchange(&corner_lit, lit);
    InterlockedExchange(&corner_on, modes != NULL);
    ReleaseSRWLockExclusive(&toast_lock);
}
int menu_corner_hit(float x, float y)
{
    float top = 540 - y;
    return corner_on && x >= CORNER_X && x <= CORNER_X + corner_w && top >= CORNER_Y && top <= CORNER_Y + CORNER_H;
}
void menu_toast_for(const char *text, unsigned ms) { toast_for(text, ms); }   /* (a longer message: hle_rb_core.c quit_watch) */

int game_fight_on(void);      /* (hle_fight_test.c) */
int game_fight_stale(void);
int menu_too_old(void)
{
    char why[300], t[480];
    if (!net_too_old(why, sizeof why))
        return 0;
    if (!ui_locale_initialized) ui_locale_load(display_ini_path());   /* (it can come before the menu's first frame) */
    snprintf(t, sizeof t, "%s\n%s", ui_text("Your OpenSmash is too old to play online. Close the game and update it in the launcher."), why);
    toast_for(t, 12000);
    fprintf(stderr, "[net] said on screen: this OpenSmash is too old to play online (%s)\n", why);
    return 1;
}

int menu_lobby_refused(void)
{
    char why[300], t[480];
    if (menu_too_old())
        return 1;
    if (!net_sign_in_first(why, sizeof why))
        return 0;
    if (!ui_locale_initialized) ui_locale_load(display_ini_path());
    /* (the lobby's own words below, where they are not these) */
    snprintf(t, sizeof t, "%s%s%s", ui_text("Sign in to OpenSmash in the launcher to play online."), strncmp(why, "sign in to OpenSmash", 20) ? "\n" : "",
             strncmp(why, "sign in to OpenSmash", 20) ? why : "");
    toast_for(t, 12000);
    fprintf(stderr, "[net] said on screen: not signed in (%s)\n", why);
    return 1;
}

static void copy_room_code(void)
{
    char code[12];
    int kind = net_share_code(code);
    if (!kind)
        toast_for("No room code yet", 4000);
    else if (!display_clipboard_copy(code))
#ifdef _WIN32
        toast_for("Could not copy the room code: it is in netplay_address.txt", 8000);
#else
        toast_for("Your room code is in netplay_address.txt", 8000);   /* (no clipboard here) */
#endif
    else if (kind == 2)
        toast_for("Room code copied. Only people on this network can join.", 10000);
    else
        toast_for("Room code copied", 6000);
}

/* The launcher's Host / Join: its notices, looked for a few times a second (menu_visible, every present). */
static void private_play_notices(void)
{
    static ULONGLONG next, said;
    static int copied, connected, old;
    ULONGLONG now = GetTickCount64();
    if (now < next)
        return;
    next = now + 250;
    int kind = net_private_play();
    if (!kind)
        return;
    char why[480], old_why[300];   /* (net_too_old empties its own when this game is not the old one) */
    int state = net_join_state(why, sizeof why);
    if (kind == 1)
    {
        char code[12];
        if (!copied && net_share_code(code))
        {
            copied = 1;
            copy_room_code();
        }
        else if (state == NET_JOIN_REFUSED && !said)
        { /* (the port in use: another game hosts already; once, only a new start of the game helps) */
            said = now;
            toast_for(why, 10000);
        }
        return;
    }
    if (state == NET_JOIN_JOINED)
    {
        if (!connected)
        {
            connected = 1;
            toast_for("Connected to host", 4000);
        }
        said = 0;
        old = 0;
    }
    else if (state == NET_JOIN_REFUSED && (old || net_too_old(old_why, sizeof old_why)))
    { /* (once, as only an update helps; not over a fight on this PC that goes on meanwhile: after it) */
        if (!old && !(game_fight_on() && !game_fight_stale()))
            old = menu_too_old();
    }
    else if ((state == NET_JOIN_REFUSED || state == NET_JOIN_UNREACHABLE) && (!said || now - said >= 30000))
    {
        said = now;
        if (state == NET_JOIN_UNREACHABLE)
            toast_for("Can't reach the host, still trying", 6000);
        else
        {
            char t[480];
            snprintf(t, sizeof t, "%s\n%s", ui_text("The host refused the connection:"), why);
            toast_for(t, 10000);
        }
    }
}

int menu_visible(void)
{
    private_play_notices();
    return open_ || news_open_ || wait_on || sel_any_up() || (toast_until && (toast_until == 1 || GetTickCount64() < toast_until)); }

/* ---- keys from the window's thread ---------------------------------------------------- */
static volatile LONG q[64], q_head, q_tail;

static void push(LONG v)
{
    LONG h = q_head;
    if (h - q_tail >= 64)
        return;
    q[h & 63] = v;
    InterlockedExchange(&q_head, h + 1);
}

void menu_key(int key) { push(key); }
void menu_char(unsigned ch)
{
    if (ch >= 32 && ch < 127)
        push((LONG)(0x10000 | ch));
}

/* The pointer's place in the picture (bars and scaling left out): x << 16 | y, each 0..65534 of the
 * picture's width and height; -1 outside it. Only a real move counts: a window can repeat its last. */
static volatile LONG mouse_at = -1, mouse_moved;

void menu_mouse_move(int x, int y, int w, int h) {
    if (!(open_ || news_open_ || wait_on) || w <= 0 || h <= 0) return;
    unsigned fx, fy, fw, fh;
    display_fit((unsigned)w, (unsigned)h, &fx, &fy, &fw, &fh);
    x -= (int)fx;
    y -= (int)fy;
    LONG at = -1;
    if (x >= 0 && y >= 0 && x < (int)fw && y < (int)fh)
        at = (LONG)((u32)((u64)(unsigned)x * 65534 / fw) << 16 | (u32)((u64)(unsigned)y * 65534 / fh));
    if (at != mouse_at) { InterlockedExchange(&mouse_at, at); InterlockedExchange(&mouse_moved, 1); }
}

/* ---- what can be pressed ---------------------------------------------------------------- */
enum
{ /* (from keys, pads or the test script) */
    EV_UP = 1,
    EV_DOWN,
    EV_LEFT,
    EV_RIGHT,
    EV_ENTER,
    EV_A,
    EV_BKSP,
    EV_B,
    EV_DEL,
    EV_NEXT,
    EV_PREV,
    EV_DONE,
    EV_ESC,
    EV_CHAR
};

/* ---- the rows of a page ------------------------------------------------------------------ */
enum
{
    P_DISPLAY,
    P_PADS,
    P_ONLINE,
    P_GAME,
    P_AUDIO,
    P_LOBBY,
    P_MODS,
    P_EXP,
    P_THEME,
    P_REMAP,
    P_KEYS,
    P_STICKS,
    P_RUMBLE,
    P_INPUTS,
    P_CUSTOM,
    P_ASSIGN,
    P_CTRLS,
    P_PICKS, /* the game's page of switches (menu_picks_run): no tab, L / R and the page keys do nothing there */
    P_CSS, /* (the character select's arrangement: from its own button, and from the Theme page) */
    P_NONAME, /* (the controls of a player without a name: gpu_menu_tags.h; from the Controllers page) */
    P_HUD, /* (the frame rate display's looks, over the game: from the Display page) */
    PAGES = P_REMAP
}; /* (the pad's buttons, the keyboard's keys, the pad's sticks: no key of their own) */
#define SUB_PAGE(p) ((p) == P_REMAP || (p) == P_KEYS || (p) == P_STICKS || (p) == P_RUMBLE || (p) == P_INPUTS || (p) == P_CUSTOM || (p) == P_ASSIGN || (p) == P_CTRLS) /* (a page of the Controllers page's) */
/* Where B / Backspace and the Back rows go from a page of the Controllers page's: Buttons, Sticks and Rumble are inside Customize controller. */
#define PARENT_PAGE(p) ((p) == P_REMAP || (p) == P_STICKS || (p) == P_RUMBLE || (p) == P_INPUTS ? P_CUSTOM : (p) == P_CUSTOM ? P_CTRLS : P_PADS)
static const char *const PAGE_NAMES[PAGES] = {"Display", "Controllers", "Online", "Game", "Audio", "Lobby", "Mods", "Experimental", "Theme"};
enum { K_INFO, K_CHOICE, K_ACTION, K_TEXT };
enum { W_NONE, W_NOW, W_RESTART };
enum {
    R_NONE, R_WINDOW, R_PACING, R_LATENCY, R_CURSOR, R_MOUSE_CURSOR, R_MOUSE_LOCK, R_OVERLAY, R_SIZE, R_SCALE, R_ASPECT, R_VIEW, R_TIMER, R_GPU,
    R_PAD_LAYOUT, R_PAD_DEADZONE, R_PAD_RUMBLE, R_PAD_TRIGGER, R_PAD_DPAD, R_PAD_STICKTAUNT, R_PAD_REMAP, R_PAD_TEST, R_PAD_RESET,
    R_PAD_STICKS, R_PAD_RECAL, R_PAD_CAL, R_STICKS_BACK, R_PAD_RUMBLEPAGE, R_PAD_INPUTS, R_RUMBLE_BACK, R_INPUTS_BACK, R_CUSTOM_BACK,
    R_RUMBLE, R_GC_SWITCH, R_KEYBOARD, R_BACKGROUND, R_PADS_FILE,
    R_NET_STATUS, R_NET_COPY_CODE, R_NET_MODE, R_NET_CODE, R_NET_SERVER, R_NET_NAME, R_NET_DIRECT, R_NET_PROTOCOL,
    R_LOBBY, R_MATCH_FIND, R_MATCH_CANCEL, R_ROOMS,
    R_UI_LANGUAGE, R_LANGUAGE, R_VOLUME, R_UW_ONLINE, R_OPEN_LOGS, R_RESTART, R_QUIT, R_REMAP_BACK, R_MODS_STATE, R_MOD_CODE, R_MODS_OFF, R_LAN_ROOMS,
    R_KEYS, R_KEYS_BACK, R_KEYS_RESET, R_RENDERER, R_ROOMS_PREV, R_ROOMS_NEXT, R_ROOMS_GAME_PAGE, R_RUNAHEAD, R_NET_ROLLBACK, R_NET_DELAY, R_NET_REGION,
    R_FRAMERATE, R_KB_MOVE, R_MOTION, R_MOTION_LEAD, R_MOTION_FIGHTERS, R_MOTION_REPLAY, R_FRAME_PREVIEW, R_ONLINE_HIGH_FPS, R_ONLINE_HOLD_RATE, R_ONLINE_OMEGA_FD, R_ONLINE_ONLY_TWO, R_ONLINE_STAGES, R_ONLINE_LEAVE, R_LOOK, R_LOOK_COLOR, R_LOOK_BACK, R_LOOK_OPACITY, R_MENU_BG, R_MENU_TEXT,
    R_SND_MUSIC, R_SND_EFFECTS, R_SND_VOICES, R_SND_EQ,
    R_PADSEL_FIRST = 300, /* + the controller's place (PAD_SLOTS at most): opens its settings */
    R_REMAP_FIRST = 100,  /* + console button */
    R_MOD_FIRST = 200,    /* + the mod's place in mods.json (MENU_MODS at most) */
    R_KEY_FIRST = 400,    /* + the keyboard binding (PAD_KEYS) */
    R_OSK = 500,          /* the game's own text box (menu_osk_run) */
    /* (after the ranges above) */
    R_ASSIGN, R_ASSIGN_BACK, R_ASSIGN_WAIT, R_REMAP_RESET, R_STICKS_RESET, R_RUMBLE_RESET, R_CTRLS, R_CTRLS_BACK,
    R_NONAME, R_NONAME_BOX,
    R_CSS_OPEN = 700, R_SSS_OPEN, R_CSS_MODE, R_CSS_REACH, R_CSS_ROW, R_CSS_GAP, R_CSS_BLACK, R_CSS_SHARP, R_CSS_ONLINE, R_CSS_PART, R_CSS_HUE, R_CSS_WHO, R_CSS_W, R_CSS_H, R_CSS_PLACE, R_CSS_RENDER, R_CSS_CLOSER, R_CSS_PROFS, R_CSS_RESET, R_CSS_SAVE, R_CSS_CANCEL,
    R_PROF_FIRST = 730, R_PROF_KEEP = R_PROF_FIRST + 24, R_PROF_NEW, R_PROF_NAME, R_PROF_DELETE, R_PROF_BACK,
    R_HUD_OPEN, R_HUD_SHOW, R_HUD_MODE, R_HUD_NAMES, R_HUD_NET, R_HUD_MS, R_HUD_RANGE, R_HUD_GRAPH, R_HUD_HELP, R_HUD_BACK, R_HUD_WHERE, R_HUD_SIZE, R_HUD_GW, R_HUD_GH, R_HUD_RESET, R_HUD_DONE, R_NEWS_TAB,
    R_PICK_PLAY, R_PICK_CYCLE, /* (menu_picks_run's page) */
    R_ROOM_FIRST = 600,   /* + the room's place on the page of rooms shown (ROOM_PAGE at most); the plain ids before R_REMAP_FIRST (100) stay under it */
    R_PICK_FIRST = 800    /* + the switch's place on menu_picks_run's page (MENU_PICKS at most) */
};
_Static_assert(R_SND_EQ < R_REMAP_FIRST, "the plain row ids must stay under R_REMAP_FIRST");
#ifdef _WIN32
static void leave_online(const char *from); /* (below, with the pads: the Online page's row and - held) */
#endif
#define IS_KEY(id) ((id) >= R_KEY_FIRST && (id) < R_KEY_FIRST + PAD_KEYS)
#define IS_REMAP(id) ((id) >= R_REMAP_FIRST && (id) < R_REMAP_FIRST + 16)

typedef struct Row
{
    int id, kind, when;
    char label[144], value[336], note[192];
    const char *help;
    int warn;
} Row;
enum
{
    MENU_ROWS = 180,
    MENU_MODS = 150
}; /* (the Mods page: a row a mod, MENU_MODS at most) */
static Row rows[MENU_ROWS];
static int nrows;
#define R_ADVANCED (-9) /* the Display page's switch: the rows few people touch, shown or not */
static int show_advanced;
#define R_HEADER (-8) /* a slim row naming a section of the page (a line beside its name); not a row to choose */
#define R_SPACER (-7) /* an empty row between the rows that can be chosen and those that cannot (a line across it) */

static const char *const EQ_NAMES[3] = {"More Bass", "Normal", "More Treble"};
static Row *add(int id, int kind, int when, const char *label, const char *help)
{
    Row *r = &rows[nrows < MENU_ROWS - 1 ? nrows++ : MENU_ROWS - 1];
    memset(r, 0, sizeof *r);
    r->id = id;
    r->kind = kind;
    r->when = when;
    r->help = ui_text(help);
    snprintf(r->label, sizeof r->label, "%s", id >= R_MOD_FIRST && id < R_KEY_FIRST ? label : ui_text(label));
    return r;
}

/* ---- state ---------------------------------------------------------------------------- */
static int page, sel[P_HUD + 1], top[P_HUD + 1];
static int css_bar;                 /* (gpu_menu_css.h: the colour bar held) */
static int css_docked(void) { return page == P_CSS && sel_css_up(); }   /* (over the screen it is about, its preview) */
static int pad_slot = -1;           /* the pad the Controllers page sets up */
static int confirm;                 /* a row asking yes or no */
static int foot, foot_page;         /* the cursor on Restart game (1) or Quit game (2), under foot_page's rows */
static int editing, grid_r, grid_c; /* a text row being typed */
static char edit_buf[1024];
static int edit_all;                /* (a number being typed: it is highlighted, the next digit takes its place) */
static int snd_drag;                /* (the Audio page: the row whose bar is held) */
/* The rows whose value is a number that can be typed: a click on it, or A / Enter, highlights it in its row. */
static int typed(int id) { return id == R_FRAMERATE || id == R_VOLUME || (id >= R_SND_MUSIC && id <= R_SND_VOICES); }
static int slider(int id) { return id == R_VOLUME || (id >= R_SND_MUSIC && id <= R_SND_VOICES); }
static int typed_least(int id) { return id == R_FRAMERATE ? 60 : 0; }
static int typed_most(int id) { return id == R_FRAMERATE ? 360 : 100; }
static int typed_get(int id);
static void typed_set(int id, int v);
static int capture_button = -1; /* the console button a new control is wanted for */
static u32 capture_held;
static ULONGLONG capture_until;
static int capture_key = -1;     /* the keyboard binding a new key is wanted for */
static int capture_key_held = 1; /* (keys still held from before: they must go first) */
int menu_takes_text(void) { return open_ && capture_key < 0 && capture_button < 0; }   /* (Linux's window: gpu_menu.h) */
static ULONGLONG capture_quiet;  /* until then the window's queued keys are passed over (the key just bound) */
static int restart_pending;
static int *overlay_on;           /* the frame-rate overlay's switch (gpu_d3d11.c) */
static int *overlay_details;      /* and the switch of its details (F2), so that the row can show and set all three steps */
void menu_overlay_details(int *details) { overlay_details = details; }
/* Switch player: the controllers claimed so far, in player order */
static int assign_n = 1, assign_dirty, assign_wait;
static char assign_guid[PAD_SLOTS][100]; /* (each claimed pad's own unit) */
static char assign_name[PAD_SLOTS][96];
static int assign_free(const PadInfo *p); /* (below) */
static int assign_has(const char *guid)
{
    for (int k = 0; k < assign_n - 1; k++)
        if (!strcmp(assign_guid[k], guid))
            return 1;
    return 0;
}
/* an XInput pad is always the player its XInput index names: the page does not offer it */
static int assign_free(const PadInfo *p) { return p->connected && !p->xinput && !assign_has(p->unit); }
#define GC_TRIGGER_DEFAULT 31 /* the game counts a GameCube controller's L / R as pressed past 0x27FF: about 31% */
static int pad_is_gc(const PadInfo *p) { return p->gc || p->usb_port >= 0; }
static int trigger_default(const PadInfo *p) { return pad_is_gc(p) ? GC_TRIGGER_DEFAULT : 25; }
static char pins[PAD_SLOTS][128]; /* controllers.ini's [players], read at the menu's opening and changes */
static int rumble_slot = -1;
static ULONGLONG rumble_stop;
static char version[64], source_version[64], launcher_version[64];   /* (the Info page: the game's, the recomp sources', the launcher's) */
static char gpus[8][64];
static int ngpus;
static int wheel_free_sel = -1, wheel_free_page = -1; /* the wheel moved the view off the cursor: the row it left, so drawing does not pull the view back */
static int rows_page = -1; /* the page the rows[] are of (the cursor of that page counts the empty rows in them) */
static int built_page = -1; /* the page build() made last (-1: none since the menu opened) */
/* The game's software keyboard (nn::swkbd, hle_applet.c) typed on the text grid: asked from the game's
 * thread (menu_osk_run), opened and answered here. 0 none, 1 asked, 2 open, 3 done, 4 cancelled. */
static volatile LONG osk_state;
static char osk_title[160], osk_text[1024];
static int osk_max = 32, osk_min, osk_scripted; /* (osk_scripted: SSBU_MENU_OSK's, nobody waits for it) */
/* The game's page of switches (menu_picks_run, hle_applet.c's web pages): asked from the game's thread, shown as the
 * P_PICKS page and answered here, as the keyboard is. 0 none, 1 asked, 2 open, 3 Play, 4 backed out. */
static volatile LONG picks_state;
static char picks_title[160];
static const MenuPick *picks_toggles, *picks_cycle;
static int picks_n, picks_ncycle, picks_max, picks_cycle_at, picks_back_page;
static int picks_on[MENU_PICKS], picks_live;

static struct { int mode; char custom[128], code[40], name[40], host_room[40]; int direct, protocol, rollback; } net;
enum { NET_PUBLIC, NET_PRIVATE, NET_CUSTOM, NET_OFFLINE, NET_LAN, NET_HOST, NET_MODE_COUNT };
/* (the first choice is the official lobby: relay only, one server a region - net_region.c. OpenSmash 0.5.0: Epic Online
 * Services are gone, and an "eos" line in online_server.txt reads as the official lobby, net_relay.c. The names are the
 * launchers' own: OpenSmash.Launcher/SettingCatalog.cs, lobby) */
static const char *const NET_MODES[NET_MODE_COUNT] = {"Official servers", "Private lobby", "Your own server", "Offline", "LAN", "Host a room"};

static void net_load(void)
{
    char line[256] = "", host[128] = "", code[40] = "";
    settings_line_read(config_path(CONFIG_ONLINE_SERVER), line, sizeof line);
    sscanf(line, "%127s %39s", host, code);
    memset(&net, 0, sizeof net);
    snprintf(net.code, sizeof net.code, "%s", code);
    if (!host[0] || !_stricmp(host, "off"))
        net.mode = NET_OFFLINE;
    else if (!_stricmp(host, "lan"))
        net.mode = NET_LAN; /* (net_relay.c's LAN discovery) */
    else if (!_stricmp(host, "host"))
    {
        net.mode = NET_HOST;
        snprintf(net.host_room, sizeof net.host_room, "%s", code); /* (a room name written by hand: kept) */
        net.code[0] = 0;
    }
    else if (net_means_official_lobby(host)) /* ("auto", the official lobby's name, an older public lobby's, "eos": net_relay.c) */
        net.mode = code[0] ? NET_PRIVATE : NET_PUBLIC; /* (the official lobby; which region's: net_region.c) */
    else
    {
        net.mode = NET_CUSTOM;
        snprintf(net.custom, sizeof net.custom, "%s", host);
    }
    settings_line_read(config_path(CONFIG_ONLINE_NAME), net.name, sizeof net.name);
    char direct[16] = "";
    net.direct = !(settings_line_read(config_path(CONFIG_ONLINE_DIRECT), direct, sizeof direct) && !_strnicmp(direct, "off", 3));
    char rollback[16] = "";   /* (net_relay.c's net_rollback_default reads it the same way) */
    net.rollback = !(settings_line_read(config_path(CONFIG_ONLINE_ROLLBACK), rollback, sizeof rollback) && !_strnicmp(rollback, "off", 3));   /* (on by default: net_relay.c) */
    char protocol[16] = "";   /* (net_relay.c reads it the same way) */
    int v = settings_line_read(config_path(CONFIG_ONLINE_PROTOCOL), protocol, sizeof protocol) ? atoi(protocol) : 0;
    net.protocol = v == NET_PROTOCOL || v == NET_PROTOCOL_V3 ? v : NET_PROTOCOL_DEFAULT;
}

static void net_save_server(void)
{
    char line[256];
    if (net.mode == NET_OFFLINE)
        snprintf(line, sizeof line, "off");
    else if (net.mode == NET_LAN)
        snprintf(line, sizeof line, "lan");
    else if (net.mode == NET_HOST)
        snprintf(line, sizeof line, "host%s%s", net.host_room[0] ? " " : "", net.host_room); /* (not the private lobby's code) */
    else if (net.mode == NET_PUBLIC)
        snprintf(line, sizeof line, "auto");
    else if (net.mode == NET_PRIVATE)
    {
        if (!net.code[0])
            snprintf(net.code, sizeof net.code, "friends");
        snprintf(line, sizeof line, "auto %s", net.code);   /* (v0.5.0: "auto" is the official lobby, net_relay.c) */
    }
    else
        snprintf(line, sizeof line, "%s%s%s", net.custom[0] ? net.custom : "127.0.0.1:39420", net.code[0] ? " " : "", net.code);
    settings_line_write(config_path(CONFIG_ONLINE_SERVER), line);
}

/* the first line of <the port's folder>/<rel>, or "" */
static void first_line(const char *rel, char *out, size_t size)
{
    char path[600];
    snprintf(path, sizeof path, "%s/../../%s", rt_data_dir ? rt_data_dir : ".", rel);
    out[0] = 0;
    FILE *f = fopen(path, "r");
    if (f)
    {
        if (fgets(out, (int)size, f))
            out[strcspn(out, "\r\n")] = 0;
        fclose(f);
    }
}

static int hex40(const char *t)
{
    int n = 0;
    while (n < 40 && ((t[n] >= '0' && t[n] <= '9') || (t[n] >= 'a' && t[n] <= 'f') || (t[n] >= 'A' && t[n] <= 'F'))) n++;
    return n == 40;
}

static void load_version(void)
{
    first_line("version.txt", version, sizeof version);
    /* the recomp's sources: tools/source_version.txt "<commit> <date>" (a release ZIP and the updater write it); in a git
     * checkout (still "$Format..."), .git/HEAD's commit, or its branch's */
    char line[128];
    first_line("tools/source_version.txt", line, sizeof line);
    source_version[0] = 0;
    if (hex40(line))
        snprintf(source_version, sizeof source_version, "%.7s%s", line, line[40] == ' ' ? line + 40 : "");
    else
    {
        first_line(".git/HEAD", line, sizeof line);
        if (hex40(line))
            snprintf(source_version, sizeof source_version, "%.7s (git)", line);
        else if (!strncmp(line, "ref: refs/heads/", 16))
        {
            char ref[160], sha[64];
            snprintf(ref, sizeof ref, ".git/%s", line + 5);
            first_line(ref, sha, sizeof sha);
            if (hex40(sha))
                snprintf(source_version, sizeof source_version, "%.7s (git, %.40s)", sha, line + 16);
            else
                snprintf(source_version, sizeof source_version, "git, %.40s", line + 16);
        }
    }
    const char *lv = getenv("OPENSMASH_LAUNCHER_VERSION");   /* (the launchers set it at Play: OpenSmash.Core.VersionInfo.EnvName) */
    snprintf(launcher_version, sizeof launcher_version, "%s", lv && *lv ? lv : "");
}

static void load_pins(void);

static void open_menu(void)
{
    if (open_)
        return;
    net_load();
    load_pins();
    load_version();
#ifdef _WIN32
    ngpus = gfx_adapter_names(gpus, 8);
#endif
    confirm = editing = 0;
    capture_button = capture_key = -1;
    if (SUB_PAGE(page))
        page = P_PADS;
    if (page == P_CSS)
        page = P_THEME;
    if (page == P_HUD)
        page = P_DISPLAY;
    if (page == P_NONAME)
        page = P_PADS;
    open_ = 1;
    fprintf(stderr, "[menu] open\n");
}

static void cal_close(void);
static void css_drop(void); /* (gpu_menu_css.h) */
static void close_menu(void)
{
    if (!open_)
        return;
    if (page == P_NONAME)
        tagc_close();
    css_drop();
    if (osk_state == 2)
        InterlockedExchange(&osk_state, 4); /* (the game's text box closed with the menu: cancelled) */
    if (picks_state == 2)
        InterlockedExchange(&picks_state, 4); /* (the game's page of switches closed with the menu: backed out) */
    if (page == P_PICKS)
        page = picks_back_page; /* (the menu opens on the page it was on before, next time) */
    confirm = editing = 0;
    cal_close();
    capture_button = capture_key = -1;
    releasing = 1; /* (the game gets input back once nothing is held) */
    open_ = 0;
    built_page = -1; /* (the Lobby page lists the rooms again when it shows next) */
    fprintf(stderr, "[menu] closed\n");
}

/* ---- saving --------------------------------------------------------------------------- */
static void changed(int when)
{
    if (when == W_RESTART && !restart_pending)
    {
        restart_pending = 1;
        menu_toast("Saved: takes effect when the game starts again (Game > Restart)");
    }
}

static void set_display(const char *key, const char *value) { settings_ini_set(display_ini_path(), NULL, key, value); }

/* The [device ...] a pad's settings go in: the most exact one it takes them from now, else its GUID's (that model of pad
 * on any port: a name such as "XInput Controller #1" changes with the port, issue #320; the launcher writes the same). */
static void pad_section(const PadInfo *p, char *out, int size) {
    snprintf(out, (size_t)size, "device %s", p->section[0] ? p->section : p->guid[0] ? p->guid : p->name);
}

static void set_pad(const PadInfo *p, const char *key, const char *value)
{
    char section[128];
    pad_section(p, section, sizeof section);
    settings_ini_set(pad_ini_path(), section, key, value);
    pad_reload();
}

static void load_pins(void)
{
    for (int k = 1; k <= PAD_SLOTS; k++)
    {
        char key[4];
        snprintf(key, sizeof key, "%d", k);
        if (!settings_ini_get(pad_ini_path(), "players", key, pins[k - 1], sizeof pins[k - 1]))
            pins[k - 1][0] = 0;
    }
}

/* ---- the pages -------------------------------------------------------------------------- */
static PadInfo pads[PAD_SLOTS];
static int npads_connected;

/* Calibrate sticks: the pad it measures (its slot + 1), 0 not open. */
static int cal_open;
static const PadInfo *cal_pad(void) { return cal_open && pads[cal_open - 1].connected ? &pads[cal_open - 1] : NULL; }
/* The sticks rolled all the way around: bit 0 the left, bit 1 the right. */
static int cal_done(const PadInfo *p) { return p->cal_phase != PAD_CAL_REACH ? 0 : (p->cal_turn[0] == PAD_CAL_FULL) | (p->cal_turn[1] == PAD_CAL_FULL) << 1; }
static void cal_close(void)
{
    if (cal_open)
        pad_cal_stop((u32)cal_open - 1);
    cal_open = 0;
}
static const char *const CAL_KEYS[2] = {"left_calibration", "right_calibration"};
static void cal_save(void)
{
    const PadInfo *p = cal_pad();
    int done = p ? cal_done(p) : 0;
    if (!done)
        return;
    char section[128];
    snprintf(section, sizeof section, "device %s", p->cal_section);
    for (int k = 0; k < 2; k++)
        if (done >> k & 1)
        { /* (a stick not rolled around keeps what it had) */
            char v[96];
            const i32 *c = p->cal[k];
            snprintf(v, sizeof v, "%d, %d, %d, %d, %d, %d", c[0], c[1], c[2], c[3], c[4], c[5]);
            settings_ini_set(pad_ini_path(), section, CAL_KEYS[k], v);
            fprintf(stderr, "[menu] [%s] %s = %s\n", section, CAL_KEYS[k], v);
        }
    pad_reload();
    cal_close();
    menu_toast(done == 3 ? "Both sticks calibrated" : done == 1 ? "Left stick calibrated" : "Right stick calibrated");
}

static const char *on_off(int v) { return ui_text(v ? "On" : "Off"); }

/* What a row shows, in the launchers' words (OpenSmash.Launcher/SettingCatalog.cs Labels, SettingDefaults.cs); the
 * values written to the files stay as they are. */
static const char *region_name(const NetRegion *r)
{
    return !strcmp(r->id, "eu") ? "Europe" : !strcmp(r->id, "na-east") ? "North America East" : r->label;
}

static const char *language_name(const char *code) /* (SettingDefaults.LanguageLabels, in LANGUAGE_CODES' order) */
{
    static const char *const NAMES[LANGUAGE_COUNT] = {"Japanese", "English (US)", "English (UK)", "French", "French (Canada)", "German", "Italian",
                                                      "Spanish (Spain)", "Spanish (Latin America)", "Chinese (Simplified)", "Chinese (Traditional)",
                                                      "Korean", "Dutch", "Russian"};
    for (int k = 0; k < LANGUAGE_COUNT; k++)
        if (!strcmp(code, LANGUAGE_CODES[k]))
            return NAMES[k];
    return code;
}

/* Settings > Theme (display.ini menu_look, menu_color, menu_backdrop, menu_opacity): the colours as they are now. */
enum { LOOK_LIGHT, LOOK_DARK, LOOK_COLOR, LOOK_CLASSIC, LOOKS };
enum { BACK_SMASH4, BACK_FIGHTERS, BACK_PLAIN, BACKS };
typedef unsigned char Rgb[3];
static struct
{
    int loaded, look, color, back, opacity, low_bar;
    unsigned ink, ink_soft, edge, line, face, face_side, face_over, sea, sea_line, sea_ink, sky, rule;
    Rgb air, info, band_dark, band_lit, band_peak, top, floor_;
} look;
static const char *const LOOK_NAMES[LOOKS] = {"light", "dark", "color", "classic"};
static const char *const BACK_NAMES[BACKS] = {"smash4", "fighters", "plain"};
static const struct { const char *name; float turn; } COLORS[] = {{"blue", 0}, {"purple", 79}, {"pink", 135}, {"red", 164}, {"orange", 197}, {"gold", 214}, {"green", 306}};
enum { NCOLORS = sizeof COLORS / sizeof *COLORS };

/* a colour of the blue set with its hue turned by so many degrees (its lightness and strength kept) */
static void hue_turn(const Rgb in, float turn, Rgb out)
{
    float c[3] = {in[0] / 255.0f, in[1] / 255.0f, in[2] / 255.0f}, hi = fmaxf(c[0], fmaxf(c[1], c[2])), lo = fminf(c[0], fminf(c[1], c[2])), d = hi - lo, h = 0;
    if (d > 1e-4f)
        h = hi == c[0] ? (c[1] - c[2]) / d : hi == c[1] ? 2 + (c[2] - c[0]) / d : 4 + (c[0] - c[1]) / d;
    h = fmodf(h + turn / 60 + 12, 6);
    for (int i = 0; i < 3; i++)
    {
        float k = fmodf((i == 0 ? 5.0f : i == 1 ? 3.0f : 1.0f) + h, 6), m = fminf(k, 4 - k);
        m = m < 0 ? 0 : m > 1 ? 1 : m;
        out[i] = (unsigned char)((hi - d * m) * 255 + 0.5f);
    }
}
static unsigned turned(int r, int g, int b, float turn)
{
    const Rgb in = {(unsigned char)r, (unsigned char)g, (unsigned char)b};
    Rgb o;
    hue_turn(in, turn, o);
    return OVL_RGBA(o[0], o[1], o[2], 255);
}
static int name_at(const char *const *names, int n, const char *v, int otherwise)
{
    for (int i = 0; i < n; i++)
        if (!_stricmp(names[i], v)) return i;
    return otherwise;
}
static void look_load(void)
{
    if (look.loaded) return;
    look.loaded = 1;
    char v[24] = "";
    look.opacity = 95;
    look.look = LOOK_CLASSIC;
    look.low_bar = 1;
    if (settings_ini_get(display_ini_path(), NULL, "menu_look", v, sizeof v)) look.look = name_at(LOOK_NAMES, LOOKS, v, LOOK_CLASSIC);
    if (settings_ini_get(display_ini_path(), NULL, "menu_backdrop", v, sizeof v)) look.back = name_at(BACK_NAMES, BACKS, v, BACK_SMASH4);
    if (settings_ini_get(display_ini_path(), NULL, "menu_color", v, sizeof v))
        for (int i = 0; i < NCOLORS; i++)
            if (!_stricmp(COLORS[i].name, v)) look.color = i;
    if (settings_ini_get(display_ini_path(), NULL, "menu_opacity", v, sizeof v) && *v) look.opacity = atoi(v) < 0 ? 0 : atoi(v) > 100 ? 100 : atoi(v);
    if (settings_ini_get(display_ini_path(), NULL, "main_menu_text", v, sizeof v)) look.low_bar = _stricmp(v, "game") != 0;
}
int menu_bg_speed(void);   /* (hle_menu_bg.c) */
void menu_bg_speed_set(int percent);
int menu_text_bar_low(void) { look_load(); return look.low_bar; }   /* (host.c: the main menu's line of help) */
static void look_set(void)
{
    look_load();
    float t = COLORS[look.color].turn;
#define RGB_(dst, r_, g_, b_, turn_) do { const Rgb in_ = {r_, g_, b_}; hue_turn(in_, turn_, dst); } while (0)
    look.sea = turned(0, 140, 176, t); look.sea_line = turned(0, 128, 162, t); look.sky = turned(17, 190, 236, t);
    RGB_(look.band_dark, 17, 107, 133, t); RGB_(look.band_lit, 30, 170, 214, t); RGB_(look.band_peak, 48, 208, 255, t);
    if (look.look == LOOK_DARK)
    {
        look.ink = OVL_RGBA(230, 235, 239, 255); look.ink_soft = OVL_RGBA(150, 163, 173, 255);
        look.edge = OVL_RGBA(98, 114, 126, 255); look.line = OVL_RGBA(98, 114, 126, 255); look.rule = OVL_RGBA(84, 96, 106, 255);
        look.face = OVL_RGBA(50, 59, 67, 255); look.face_side = OVL_RGBA(39, 47, 54, 255); look.face_over = OVL_RGBA(66, 78, 88, 255);
        look.sea_ink = turned(96, 206, 236, t);
        RGB_(look.air, 27, 31, 36, 0); RGB_(look.info, 36, 42, 48, 0); RGB_(look.top, 14, 58, 74, t); RGB_(look.floor_, 10, 72, 92, t);
        return;
    }
    look.ink = OVL_RGBA(31, 42, 47, 255); look.ink_soft = OVL_RGBA(86, 103, 112, 255);
    look.edge = look.ink; look.line = OVL_RGBA(0, 0, 0, 255); look.rule = OVL_RGBA(150, 162, 170, 255);
    look.face = turned(197, 213, 221, t); look.face_side = turned(178, 201, 214, t); look.face_over = turned(217, 231, 238, t);
    look.sea_ink = turned(0, 78, 105, t);
    RGB_(look.air, 219, 219, 219, 0); RGB_(look.info, 206, 208, 210, 0); RGB_(look.top, 150, 214, 230, t); RGB_(look.floor_, 78, 186, 216, t);
    if (look.look == LOOK_COLOR)
    { /* (the whole screen in the colour) */
        RGB_(look.air, 112, 190, 212, t); RGB_(look.info, 138, 204, 222, t); RGB_(look.top, 58, 158, 190, t); RGB_(look.floor_, 30, 132, 168, t);
        look.ink_soft = turned(24, 72, 88, t); look.rule = turned(60, 140, 164, t);
    }
}

static void note_env(Row *r, const char *var)
{
    const char *v = getenv(var);
    if (v && *v)
        snprintf(r->note, sizeof r->note, "%s set", var);
}

#ifdef __APPLE__   /* (elsewhere a height, the width from the picture shape: change(), R_SIZE) */
static const int SIZES[][2] = {{1280, 720}, {1600, 900}, {1920, 1080}, {2560, 1440}, {3840, 2160}};
#endif
static const int REMAP_ORDER[16] = {0, 1, 2, 3, 6, 7, 8, 9, 10, 11, 4, 5, 13, 15, 12, 14}; /* A B X Y L R ZL ZR + - sticks, d-pad */

/* ---- the Lobby page: the online lobby's rooms and matchmaking (net.h, netplay version 3) ----
 * Joining stays the game's own: a room this game can join is in Local Wireless > Rooms List, and
 * matchmaking's host creates a room there, which comes first in the other player's list. The page
 * says what to do, and asks the lobby for the rooms again each time it shows (and on A). */
enum
{
    LOBBY_ROOMS = 512,
    ROOM_PAGE = 30,
    GAME_LIST = 24
}; /* (GAME_LIST: the game's Rooms List, hle_net.c) */
static NetRoom lobby_rooms[LOBBY_ROOMS];
static int nlobby_rooms, rooms_state, room_view, game_pages = 1; /* room_view: the first room of the page shown; game_pages: of the game's list */
#define ROOM_AT(id) (&lobby_rooms[room_view + (id) - R_ROOM_FIRST])
#define IS_ROOM(id) ((id) >= R_ROOM_FIRST && (id) < R_ROOM_FIRST + ROOM_PAGE && room_view + (id) - R_ROOM_FIRST < nlobby_rooms)
static NetMatch match;
static ULONGLONG match_started;                         /* when the menu's search started (the time it shows) */
static int match_followed, match_said, match_said_open; /* that search, followed while the menu is closed too */
static char helps[MENU_ROWS][2700];                      /* help made for a row (help_set) */

static void help_set(Row *r, const char *fmt, ...)
{
    char *h = helps[r - rows];
    va_list a;
    va_start(a, fmt);
    vsnprintf(h, sizeof helps[0], ui_text(fmt), a);
    va_end(a);
    r->help = h;
}

static const char *who(const char *name) { return name[0] ? name : "the other player"; }

/* This game looks for its private room on the local network (Online mode > LAN: net.h's LAN discovery). */
static int net_on_lan(void)
{
    int st = net_lan(NULL, NULL);
    return st == NET_LAN_LOOKING || st == NET_LAN_NONE || st == NET_LAN_FOUND;
}

/* The LAN discovery's row: the rooms heard on this network (LAN mode), or whether this game's own
 * private room is announced there (hosting). */
static void lan_row(int looking)
{ /* (looking: LAN mode; else hosting) */
    int ours = 0, others = 0, lan = net_lan(&ours, &others);
    Row *r = add(R_LAN_ROOMS, K_ACTION, W_NONE, looking ? "Rooms on this network" : "On this network", NULL);
    if (looking)
    {
        snprintf(r->value, sizeof r->value, "%d", ours);
        if (others)
            snprintf(r->value + strlen(r->value), sizeof r->value - strlen(r->value), ui_text(" (and %d of another version)"), others);
        help_set(r, "Private rooms hosted on this network by games of your version, heard now. The game joins the first one by itself "
                    "(Online > Now says which), and the next one if that host leaves.%s",
                 others ? "\nThe others are of another game or OpenSmash version, or of another room code: they can't be joined." : "");
    }
    else if (lan == NET_LAN_ANNOUNCING)
    {
        snprintf(r->value, sizeof r->value, "announced");
        r->help = "Games on this network set to Online mode > LAN find your room by themselves, no address or code needed.";
    }
    else
    {
        snprintf(r->value, sizeof r->value, "not announced");
        r->help = "Your room isn't announced on this network, as Direct connections are off (or SSBU_NET_LAN=0): players here join "
                  "with the room code or your address.";
    }
}

static const char *const PROTOCOL_HELP = "3: the online lobby's room browser and matchmaking (the Lobby page), being tried out. A "
                                         "lobby or private room of version 2 still works: the game joins it in 2. 2: as before.";

static void add_protocol_row(void)
{
    Row *r = add(R_NET_PROTOCOL, K_CHOICE, W_RESTART, "Netplay version", PROTOCOL_HELP);
    snprintf(r->value, sizeof r->value, "%s", net.protocol == NET_PROTOCOL_V3 ? "3 (being tried out)" : "2");
    if (net_on_lan())
        snprintf(r->note, sizeof r->note, "this network: 2");
    else if (net_configured() && !net_relay_address())
        snprintf(r->note, sizeof r->note, "hosting: 2");
    note_env(r, "SSBU_NET_PROTOCOL");
}

enum
{
    LB_OFFLINE,
    LB_HOSTING,
    LB_NEEDS_V3,
    LB_CONNECTING,
    LB_PRIVATE,
    LB_V2_LOBBY,
    LB_NONE,
    LB_ON,
    LB_LAN
};
static int lobby_state(void)
{
    if (!net_configured())
        return LB_OFFLINE;
    if (net_on_lan())
        return LB_LAN;
    if (!net_relay_address())
        return LB_HOSTING;
    if (net_protocol_wanted() != NET_PROTOCOL_V3)
        return LB_NEEDS_V3;
    if (!net_local_ip())
        return LB_CONNECTING;
    if (!net_lobby())
        return LB_PRIVATE;
    if (net_protocol_spoken() != NET_PROTOCOL_V3)
        return LB_V2_LOBBY;
    if (rooms_state == NET_ROOMS_OFF && match.state == NET_MATCH_OFF)
        return LB_NONE;
    return LB_ON;
}

static void match_rows(void)
{
    const NetMatch *m = &match;
    const char *other = who(m->peer_name);
    ULONGLONG now = GetTickCount64();
    int waited = match_started && now >= match_started ? (int)((now - match_started) / 1000) : m->waited_s;
    Row *r = add(R_MATCH_FIND, K_ACTION, W_NONE, "Find a match", NULL);
    switch (m->state)
    {
    case NET_MATCH_ASKING:
    case NET_MATCH_SEARCHING:
        if (m->state == NET_MATCH_ASKING)
            snprintf(r->value, sizeof r->value, "asking the lobby...");
        else
            snprintf(r->value, sizeof r->value, "searching... %d:%02d", waited / 60, waited % 60);
        help_set(r, "Searching for another player of your game, OpenSmash and mods, with your lobby code. You can close this menu "
                    "and play meanwhile: a message says when a match is found.");
        break;
    case NET_MATCH_MATCHED:
        if (m->role == NET_MATCH_HOST)
        {
            snprintf(r->value, sizeof r->value, "with %.32s: you host", other);
            help_set(r, "You host: close this menu, then Local Wireless > Create a Room (or keep yours open). %s finds it first in "
                        "their Rooms List.",
                     other);
        }
        else if (m->room_open)
        {
            snprintf(r->value, sizeof r->value, "with %.32s: their room is open", other);
            help_set(r, "%s hosts, and their room is open: close this menu, then Local Wireless > Rooms List. Their room comes first.", other);
        }
        else
        {
            snprintf(r->value, sizeof r->value, "with %.32s: they host", other);
            help_set(r, "%s hosts: once their room is open, it comes first in Local Wireless > Rooms List. A message says when.", other);
        }
        break;
    case NET_MATCH_TIMEOUT:
        snprintf(r->value, sizeof r->value, "no opponent found in time");
        help_set(r, "Nobody of your game, OpenSmash, mods and lobby code searched in time. A: search again.");
        break;
    case NET_MATCH_LEFT:
        snprintf(r->value, sizeof r->value, "%.32s cancelled or left", other);
        help_set(r, "%s cancelled or left the match. A: search again.", other);
        break;
    case NET_MATCH_TOGETHER:
        snprintf(r->value, sizeof r->value, "in one room with %.32s", other);
        help_set(r, "You and %s are in one room: the match is made. A: search again.", other);
        break;
    case NET_MATCH_EXPIRED:
        snprintf(r->value, sizeof r->value, "expired: not in one room in time");
        help_set(r, "You and %s weren't in one room in time. A: search again.", other);
        break;
    default:
        snprintf(r->value, sizeof r->value, "not searching");
        help_set(r, "Pairs you with another player of your game, OpenSmash and mods, with your lobby code, and says who hosts. A: "
                    "search. You can close this menu meanwhile: a message says when a match is found.");
    }
    if (m->state == NET_MATCH_ASKING || m->state == NET_MATCH_SEARCHING || m->state == NET_MATCH_MATCHED)
    {
        r = add(R_MATCH_CANCEL, K_ACTION, W_NONE, m->state == NET_MATCH_MATCHED ? "Leave the match" : "Stop searching", NULL);
        if (m->state == NET_MATCH_MATCHED)
            help_set(r, "Ends the match: %s is told.", other);
        else
            help_set(r, "Stops the search.");
    }
}

/* ---- the Mods page: every mod's switch (mods/mods.json, mod_switch.h) -------------------- */
static ModSwitch menu_mods[MENU_MODS];
static int nmenu_mods = -1, menu_mods_code = -1; /* (-1: read again when the page shows) */

static void mods_rows(int fresh)
{
    if (fresh || nmenu_mods < 0)
        nmenu_mods = mods_switch_list(menu_mods, MENU_MODS, &menu_mods_code);
    if (nmenu_mods < 0)
        nmenu_mods = 0;
    int on = 0, running = mods_running_count();
    for (int i = 0; i < nmenu_mods; i++)
        on += menu_mods[i].on;
    char msg[200];
    int st = mods_switch_state(msg, sizeof msg);
    Row *r = add(R_MODS_STATE, K_INFO, W_NONE, "Mods",
                 "Every mod's switch: the same as the launcher's and the Mods app's (mods/mods.json). A change counts when the game "
                 "starts again (Restart now), which applies the mods first. Online, players meet when they run the same mods.");
    if (st == MODS_SWITCH_WORKING || st == MODS_SWITCH_FAILED)
        snprintf(r->value, sizeof r->value, "%s", msg);
    else
        snprintf(r->value, sizeof r->value, ui_text("%d installed, %d on; %d running now"), nmenu_mods, on, running);
    int code = mod_switch_code_patches(menu_mods_code, running);
    r = add(R_MOD_CODE, K_CHOICE, W_RESTART, MOD_SWITCH_CODE_TITLE,
            "ARCropolis' fixes to the game's code for costume slots a mod adds (c08 and up). Off: the game's own code, as with no "
            "mod. Auto: on while a mod runs. Players online need the same.");
    snprintf(r->value, sizeof r->value, "%s%s", code ? "on" : "off", menu_mods_code < 0 ? " (auto)" : "");
    if (rt_code_patches_on() != code)
        snprintf(r->note, sizeof r->note, "now %s", rt_code_patches_on() ? "on" : "off");
    if (on)
        add(R_MODS_OFF, K_ACTION, W_RESTART, "Turn every mod off", "Every mod off, for the game as it is (online: the vanilla game's players).");
    if (restart_pending)
        add(R_RESTART, K_ACTION, W_NONE, "Restart now", "Starts the game again, with the changes. A match in progress is lost.");
    for (int i = 0; i < nmenu_mods; i++)
    {
        const ModSwitch *m = &menu_mods[i];
        r = add(R_MOD_FIRST + i, K_CHOICE, W_RESTART, "", NULL);
        snprintf(r->label, sizeof r->label, "%.46s", m->title);
        snprintf(r->value, sizeof r->value, "%s", m->on ? "on" : "off");
        help_set(r, "%s\nFolder: mods/%s. A or Left/Right: on or off (counts when the game starts again).%s", m->title, m->name,
                 mod_switch_name_ok(m->name) ? "" : "\nIts folder's name can't be passed on from here: use the launcher.");
    }
    if (nmenu_mods == MENU_MODS)
        add(R_NONE, K_INFO, W_NONE, "More mods", "The first ones only: the launcher lists them all.");
    else if (!nmenu_mods)
        add(R_NONE, K_INFO, W_NONE, "No mod installed", "Mods are installed with the launcher (OpenSmash.exe) or the Mods app.");
}

/* A mod's (or the code patches') switch turned (dir: either way: it flips). */
static void mod_flip(const Row *row)
{
    int ok;
    if (row->id == R_MOD_CODE)
    {
        int code = mod_switch_code_patches(menu_mods_code, mods_running_count());
        ok = mods_switch_set(MOD_SWITCH_CODE, !code);
        if (ok)
            menu_mods_code = !code;
    }
    else
    {
        ModSwitch *m = &menu_mods[row->id - R_MOD_FIRST];
        ok = mods_switch_set(m->name, !m->on);
        if (ok)
            m->on = !m->on;
    }
    if (!ok)
    {
        menu_toast(mods_switch_state(NULL, 0) == MODS_SWITCH_WORKING ? "Still changing the last one: a moment" : "Can't change it from here: use the launcher");
        return;
    }
    changed(W_RESTART);
}

/* Why a room can't be joined, in a few words (the help has the whole of it). */
static const char *room_short(const NetRoom *x)
{
    if (x->why_kind == NET_WHY_BUILD)
        return "another game version";
    if (x->why_kind == NET_WHY_SIM)
        return x->sim > SIM_VERSION ? "update your OpenSmash" : "their OpenSmash is older";
    return "other mods";
}

static void room_rows(void)
{
    int can = 0;
    for (int i = 0; i < nlobby_rooms; i++)
        can += lobby_rooms[i].joinable && !lobby_rooms[i].mine;
    Row *r = add(R_ROOMS, K_ACTION, W_NONE, "Rooms", "Every room of your lobby code, of any game version or mods. A: list them again. "
                                                     "The ones you can join are in Local Wireless > Rooms List too.");
    if (rooms_state == NET_ROOMS_ASKING)
        snprintf(r->value, sizeof r->value, "asking the lobby...");
    else if (rooms_state == NET_ROOMS_NO_ANSWER)
        snprintf(r->value, sizeof r->value, ui_text("no answer from the lobby (A: ask again)"));
    else if (!nlobby_rooms)
        snprintf(r->value, sizeof r->value, "none");
    else
        snprintf(r->value, sizeof r->value, ui_text("%d, %d you can join"), nlobby_rooms, can);
    if (room_view >= nlobby_rooms)
        room_view = 0;
    int end = room_view + ROOM_PAGE < nlobby_rooms ? room_view + ROOM_PAGE : nlobby_rooms;
    if (room_view > 0)
    {
        r = add(R_ROOMS_PREV, K_ACTION, W_NONE, "Earlier rooms", "A: the rooms before these.");
        snprintf(r->value, sizeof r->value, "%d-%d", room_view - ROOM_PAGE + 1 > 1 ? room_view - ROOM_PAGE + 1 : 1, room_view);
    }
    u32 picked = net_rooms_picked();
    for (int i = room_view; i < end; i++)
    {
        const NetRoom *x = &lobby_rooms[i];
        const char *host = x->name[0] ? x->name : "(no name)";
        r = add(R_ROOM_FIRST + i - room_view, K_ACTION, W_NONE, "", NULL);
        snprintf(r->label, sizeof r->label, "%.30s%s", host, x->mine ? " (you)" : "");
        /* (the help, with the cursor on it: why not, then its game and mods against yours: net_relay.c room_details) */
        if (!x->joinable)
        {
            snprintf(r->value, sizeof r->value, ui_text("can't join: %s"), room_short(x));
            help_set(r, "%s%s\n%s", x->why, x->why_kind != NET_WHY_SIM ? "" : x->sim > SIM_VERSION ? "\nYours is the older one: update OpenSmash to join."
                                                                                                   : "\nTheirs is the older one: the host needs to update.",
                     x->details);
            continue;
        }
        snprintf(r->value, sizeof r->value, ui_text("%d/%d players, %s%s"), x->players, x->most, x->open ? "open" : "full or closed",
                 picked && x->host == picked && !x->mine ? " - picked: first in your Rooms List" : x->open && !x->mine ? " - A: join"
                                                                                                                       : "");
        if (x->mine)
            help_set(r, "Your own room, %d of %d players: other players of your game find it in their Rooms List.\n%s", x->players, x->most,
                     x->details);
        else if (x->open)
            help_set(r, "%s's room, %d of %d players. A: put it first in Local Wireless > Rooms List, then close this menu "
                        "and pick it there.\n%s",
                     host, x->players, x->most, x->details);
        else
            help_set(r, "%s's room is full or closed for now (%d of %d players). Once it opens, it is in Local Wireless > Rooms List.\n%s",
                     host, x->players, x->most, x->details);
    }
    if (end < nlobby_rooms)
    {
        r = add(R_ROOMS_NEXT, K_ACTION, W_NONE, "More rooms", "A: the rooms after these.");
        snprintf(r->value, sizeof r->value, "%d-%d of %d", end + 1, end + ROOM_PAGE < nlobby_rooms ? end + ROOM_PAGE : nlobby_rooms, nlobby_rooms);
    }
    int others = can - (picked != 0); /* (the game's Rooms List: the picked room, then a page of GAME_LIST of the others) */
    if (others > GAME_LIST || net_rooms_page_get() > 0)
    {
        int pages = others > 0 ? (others + GAME_LIST - 1) / GAME_LIST : 1, pg = net_rooms_page_get() < pages ? net_rooms_page_get() : 0;
        game_pages = pages;
        r = add(R_ROOMS_GAME_PAGE, K_ACTION, W_NONE, "Game's Rooms List shows", "The game's own Rooms List (Local Wireless) holds 24 rooms: "
                                                                                "A shows the next 24 of the ones you can join there (the room you picked always comes first).");
        snprintf(r->value, sizeof r->value, ui_text("rooms %d-%d of %d (A: next)"), pg * GAME_LIST + 1, pg * GAME_LIST + GAME_LIST < others ? pg * GAME_LIST + GAME_LIST : others, others);
    }
}

/* The Lobby page's rows (fresh: the page shows anew, so the rooms are asked for again). */
/* The yuzu-compatible client (net_yuzu.c, SSBU_NET_BACKEND=yuzu): its backend is net_backend_candidate. */
static int yuzu_client(void) { return net_backend && net_backend == net_backend_candidate; }

static void build_lobby(int fresh)
{
    if (net_configured() && yuzu_client())
    {
        Row *r = add(R_LOBBY, K_INFO, W_NONE, "yuzu room",
                     "Play in Local Wireless > Create a Room or Rooms List. OpenSmash lobby matchmaking and Quickplay are unavailable in this mode.");
        snprintf(r->value, sizeof r->value, ui_text("Use Local Wireless"));
        return;
    }
    nlobby_rooms = net_rooms_get(lobby_rooms, LOBBY_ROOMS, &rooms_state);
    net_match_get(&match);
    if (fresh && (rooms_state == NET_ROOMS_LISTED || rooms_state == NET_ROOMS_NO_ANSWER))
        net_rooms_ask(); /* (asking: once is enough) */
    int st = lobby_state();
    Row *r = add(R_LOBBY, K_INFO, W_NONE, "Lobby", NULL);
    switch (st)
    {
    case LB_OFFLINE:
        snprintf(r->value, sizeof r->value, "offline");
        r->help = "The online lobby's room browser and matchmaking. You're offline: choose a lobby in Online > Online mode, set "
                  "Netplay version to 3 (below), then restart the game.";
        break;
    case LB_HOSTING:
        snprintf(r->value, sizeof r->value, "hosting a private room");
        r->help = "You host a private room: its players find your room in Local Wireless > Rooms List. The room browser and "
                  "matchmaking are the online lobby's.";
        break;
    case LB_LAN:
    {
        int lan = net_lan(NULL, NULL);
        if (lan == NET_LAN_FOUND && net_local_ip())
            snprintf(r->value, sizeof r->value, "in a room on this network");
        else if (lan == NET_LAN_FOUND)
            snprintf(r->value, sizeof r->value, "joining a room on this network...");
        else if (lan == NET_LAN_NONE)
            snprintf(r->value, sizeof r->value, "no room on this network yet");
        else
            snprintf(r->value, sizeof r->value, "looking on this network...");
        r->help = "Online mode > LAN: the game joins a private room hosted on your local network by itself, and keeps "
                  "looking until one starts. Its players find each other's rooms in Local Wireless > Rooms List. The room browser and "
                  "matchmaking are the online lobby's.";
        break;
    }
    case LB_NEEDS_V3:
        snprintf(r->label, sizeof r->label, "Room browser");
        snprintf(r->value, sizeof r->value, "off: set Netplay version to 3 below");
        r->help = "The lobby's room browser and matchmaking are off, because they need Netplay version 3 (being tried out). To turn "
                  "them on, set Netplay version to 3 (the row below, or on the Online page) and restart the game, or start it with "
                  "SSBU_NET_PROTOCOL=3.";
        break;
    case LB_CONNECTING:
        if (net_too_old((char[300]){0}, 300))
        {
            snprintf(r->value, sizeof r->value, "update your OpenSmash");
            r->help = "Your OpenSmash is too old to play online. Close the game and update it in the launcher.";
            break;
        }
        snprintf(r->value, sizeof r->value, "%s", net_unreachable() ? "no answer from the lobby" : "connecting...");
        r->help = "Waiting for the lobby (Online > Now says more).";
        break;
    case LB_PRIVATE:
        snprintf(r->value, sizeof r->value, ui_text("in a private room"));
        r->help = "You're in a host player's private room: its players find each other's rooms in Local Wireless > Rooms List. The "
                  "room browser and matchmaking are the online lobby's.";
        break;
    case LB_V2_LOBBY:
        snprintf(r->value, sizeof r->value, ui_text("this lobby speaks version 2 only"));
        r->help = "This lobby speaks netplay version 2 only, so it has no room browser or matchmaking. Its rooms are in Local "
                  "Wireless > Rooms List, as before.";
        break;
    case LB_NONE:
        snprintf(r->value, sizeof r->value, ui_text("no room browser in this lobby"));
        r->help = "This lobby speaks netplay version 3, but without a room browser or matchmaking.";
        break;
    default:
        if (match.players >= 0 && match.searching >= 0)
            snprintf(r->value, sizeof r->value, ui_text(match.players == 1 ? "%d player, %d searching" : "%d players, %d searching"), match.players, match.searching);
        else
            snprintf(r->value, sizeof r->value, ui_text("version 3"));
        r->help = "The players of your lobby code who can play with you (the same game, OpenSmash and mods), and how many of them "
                  "are searching for a match.";
    }
    if (st == LB_ON)
    {
        if (match.state != NET_MATCH_OFF)
            match_rows();
        if (rooms_state != NET_ROOMS_OFF)
            room_rows();
    }
    else if (st == LB_OFFLINE || st == LB_NEEDS_V3)
        add_protocol_row();
    else if (st == LB_LAN || st == LB_HOSTING)
        lan_row(st == LB_LAN);
    if (st != LB_OFFLINE && st != LB_NEEDS_V3)
        add_protocol_row(); /* (always here, so a player who set version 3 can set 2 again from this page) */
    if (restart_pending)
        add(R_RESTART, K_ACTION, W_NONE, "Restart now", "Starts the game again, with the changes. A match in progress is lost.");
}

/* A search the menu started, followed while the menu is closed too: a message when it is matched,
 * when the host's room opens, and when it ends. */
static void match_follow(void)
{
    if (!match_followed)
        return;
    NetMatch m;
    net_match_get(&m);
    const char *other = who(m.peer_name);
    char t[160] = "";
    if (m.state != match_said)
    {
        switch (m.state)
        {
        case NET_MATCH_MATCHED:
            if (m.role == NET_MATCH_HOST)
                snprintf(t, sizeof t, ui_text("Matched with %.32s: you host (Local Wireless > Create a Room)"), other);
            else if (m.room_open)
                snprintf(t, sizeof t, ui_text("Matched with %.32s: their room is open (Local Wireless > Rooms List)"), other);
            else
                snprintf(t, sizeof t, ui_text("Matched with %.32s: they host (their room comes first in Rooms List)"), other);
            break;
        case NET_MATCH_TIMEOUT:
            snprintf(t, sizeof t, ui_text("Matchmaking: no opponent found in time"));
            break;
        case NET_MATCH_LEFT:
            snprintf(t, sizeof t, ui_text("Matchmaking: %.32s cancelled or left"), other);
            break;
        case NET_MATCH_TOGETHER:
            snprintf(t, sizeof t, ui_text("Matchmaking: you and %.32s are in one room"), other);
            break;
        case NET_MATCH_EXPIRED:
            snprintf(t, sizeof t, ui_text("Matchmaking: the match expired (not in one room in time)"));
            break;
        }
        match_said = m.state;
    }
    else if (m.state == NET_MATCH_MATCHED && m.role == NET_MATCH_JOIN && m.room_open && !match_said_open)
        snprintf(t, sizeof t, ui_text("%.32s's room is open (Local Wireless > Rooms List)"), other);
    if (t[0])
        menu_toast(t);
    match_said_open = m.state == NET_MATCH_MATCHED && m.room_open;
    if (m.state == NET_MATCH_IDLE || (m.state >= NET_MATCH_TIMEOUT && m.state <= NET_MATCH_EXPIRED))
        match_followed = 0;
}

/* The per-controller rows (the ones that write this pad's [section] of controllers.ini) say which section: "[...]" in the note. */
static void set_pad_notes(const PadInfo *pad)
{
    char section[128];
    pad_section(pad, section, sizeof section);
    for (int i = 0; i < nrows; i++)
        if (rows[i].id >= R_PAD_LAYOUT && rows[i].id <= R_PAD_RESET && rows[i].id != R_PAD_TEST)
            snprintf(rows[i].note, sizeof rows[i].note, "[%.40s]", section);
}

static void css_rows(void); /* (gpu_menu_css.h) */
static int css_change(int id, int dir);
static int css_prof;                /* (its page of profiles is up: gpu_menu_css.h) */
static void prof_action(int id);
static void prof_ask_yes(int id);
static void prof_close(void);
static void prof_named(const char *name);
static void prof_wheel(int dir);
static int css_docked(void);
static void boxes_draw(float w, float h, float s);
static void hud_rows(void); /* (gpu_menu_hud.h) */
static void hud_change(int id, int dir);
static int hud_hover(void);
static int hud_mouse(int v);
static void hud_edit_draw(float w, float h, float s);
static int news_tab_mode(void);
static void news_tab_set(int m);
static void css_open(void);
static void build(void)
{
    if (!ui_locale_initialized) ui_locale_load(display_ini_path());
    /* (the Lobby page: the row under the cursor, by what it is, so the cursor stays on it when the
     * rooms or the search change around it) */
    int same = built_page == page, was = same && sel[page] < nrows ? rows[sel[page]].id : R_NONE;
    u32 was_host = IS_ROOM(was) ? ROOM_AT(was)->host : 0;
    built_page = page;
    { /* the cursor's index without the empty rows build() adds under the page (at its end) between choosable and other rows:
       * taken off the page the rows are of (the one built last), also when the page has changed or the menu was closed since */
        int before = 0;
        if (rows_page >= 0)
        {
            for (int k = 0; k < sel[rows_page] && k < nrows; k++)
                before += rows[k].id == R_SPACER; /* (the Display page's headings are rows of its own, kept in the index) */
            sel[rows_page] -= before;
        }
        rows_page = page;
    }
    if (!same)
        wheel_free_page = -1; /* (a page shown again, or the menu opened again: the view follows the cursor) */
    nrows = 0;
    Row *r;
    DisplaySettings ds;
    display_settings(&ds);
    PadInfo *pad = pad_slot >= 0 && pads[pad_slot].connected ? &pads[pad_slot] : NULL;
    switch (page)
    {
    case P_DISPLAY:
#ifdef __APPLE__
        r = add(R_WINDOW, K_CHOICE, W_NOW, "Window mode", "Windowed: a normal window. Borderless and Fullscreen: macOS's full screen, in a space of its own. Option+Return switches too.");
#else
        r = add(R_WINDOW, K_CHOICE, W_NOW, "Window mode", "Windowed: a normal window. Borderless: covering the monitor. Fullscreen: borderless and always on top. F11 switches too.");
#endif
        snprintf(r->value, sizeof r->value, "%s", ds.mode == DISPLAY_BORDERLESS ? "Borderless" : ds.mode == DISPLAY_FULLSCREEN ? "Fullscreen"
                                                                                                                               : "Windowed");
        note_env(r, "SSBU_WINDOW");
        r = add(R_PACING, K_CHOICE, W_NOW, "Frame pacing",
                "Steady 60: always 60 frames a second. G-Sync / FreeSync: for those monitors, smoothest with borderless (tears on other monitors). Match monitor refresh: follow a 60/120/240 Hz monitor's own refresh.");
        snprintf(r->value, sizeof r->value, "%s", ds.pacing == PACING_VRR ? "G-Sync / FreeSync" : ds.pacing == PACING_DISPLAY ? "Match monitor refresh"
                                                                                                                              : "Steady 60");
        note_env(r, "SSBU_PACING");
#ifdef _WIN32   /* (the others draw 60 whatever is chosen: gpu_display.c display_refresh_mult) */
        r = add(R_FRAMERATE, K_CHOICE, W_NOW, "Frame rate",
                "How many frames a second the game draws, any number from 60 to 360. Left and Right: one at a time (held: faster). Click the number, or press "
                "A / Enter, to type one. Your monitor's own rate is the smoothest. The game's logic stays at 60. Online it goes to the nearest of 120, 240 and 360 below.");
        snprintf(r->value, sizeof r->value, "%d", display_frame_rate());
        note_env(r, "SSBU_FRAME_RATE");
        r = add(R_MOTION, K_CHOICE, W_NOW, "Motion between frames",
                "With 120 or 240 frames a second: the pictures between two game frames show the characters and the camera moving "
                "instead of standing still. The game and its timing are the same. Interpolate: smooth, as delayed as 60 frames a "
                "second at most. Extrapolate: no delay, may overshoot a little when something turns at once. Real: at 120, 240 and 360 in offline fights, "
                "the game itself poses every picture, as at training's slow speeds, and decides on whole frames as always (Frame "
                "preview and run-ahead rest meanwhile). In online matches, rollback or not, the same poses are drawn from the game's whole frames: "
                "the match itself is untouched. Elsewhere as Extrapolate. Off: as the game draws it.");
        { int mo = display_motion(); snprintf(r->value, sizeof r->value, "%s", mo == 3 ? "real" : mo == 2 ? "extrapolate" : mo == 1 ? "interpolate" : "off"); }
        note_env(r, "SSBU_MOTION");
        r = add(R_MOTION_LEAD, K_CHOICE, W_NOW, "Real: input delay",
                "With Motion between frames on real. Low: the fighters are drawn ahead along their own movement, no later than Extrapolate. "
                "Lowest: 12.5 ms sooner than that. Off: the game's own poses untouched, the smoothest, up to 12.5 ms later at 240.");
        { int le = display_motion_lead(); snprintf(r->value, sizeof r->value, "%s", le == 2 ? "lowest" : le ? "low" : "off"); }
        note_env(r, "SSBU_MOTION_LEAD");
        r = add(R_MOTION_FIGHTERS, K_CHOICE, W_NOW, "Characters' motion between frames",
                "With Motion between frames on: the characters' own animation (their bones) blended too. Off: the camera, the stage "
                "and the effects move at your frame rate and the characters animate at the game's 60 - less of the processor's work.");
        snprintf(r->value, sizeof r->value, "%s", display_motion_fighters() ? "on" : "off");
        note_env(r, "SSBU_MOTION_FIGHTERS");
#ifdef _WIN32   /* (the Vulkan renderer's: gpu_vk.c) */
        r = add(R_MOTION_REPLAY, K_CHOICE, W_NOW, "Motion replay",
                "Vulkan, offline fights, with Motion between frames on and a frame rate above 60: the game prepares 60 pictures a "
                "second and the pictures between are its last one drawn again on the graphics card with the moving parts blended - "
                "about a quarter of the processor's work at 240, so busy stages hold the rate. Effects the game itself animates "
                "between frames (particles) move at 60. The game's logic and timing are the same. Never online.");
        snprintf(r->value, sizeof r->value, "%s", display_motion_replay() ? "on" : "off");
        note_env(r, "SSBU_MOTION_REPLAY");
#endif
#ifdef _WIN32   /* (rollback netplay is Windows' only: hle_rb_core.c) */
        r = add(R_ONLINE_HIGH_FPS, K_CHOICE, W_NOW, "High frame rate online",
                "Online matches at your frame rate instead of 60, with rollback on or off and whatever the other players have set. "
                "If your PC can't hold the rate for 5 seconds in a fight, it steps down (240 to 120) for the rest of that fight "
                "(Experimental > Hold frame rate online keeps it). The game's logic stays at 60 for all.");
        snprintf(r->value, sizeof r->value, "%s", display_online_high_fps() ? "on" : "off");
        note_env(r, "SSBU_RB_HIGH_FPS");
#endif
#endif
        r = add(R_LATENCY, K_CHOICE, W_NOW, "Frames queued ahead", "How many frames the graphics card may work ahead: 1 is the most responsive, 3 the smoothest on a busy PC. "
                "Vulkan keeps 2 at least (with 1 the processor and the card wait for each other every frame).");
        snprintf(r->value, sizeof r->value, "%d", ds.latency);
#if 0   /* (run-ahead off for everyone, issue #250 and the owner 2026-11-10: hitches at GO! and in fights on mid-range PCs;
         * only SSBU_RUNAHEAD turns it on now, for tests) */
        { /* (run-ahead: hle_rb_core.c. Its savestates are set up when the game starts: a change from off takes a restart) */
            int kernel_rb_switch(void);
            int n = display_runahead();
            r = add(R_RUNAHEAD, K_CHOICE, kernel_rb_switch() ? W_NOW : W_RESTART, "Run-ahead (experimental)",
                    "Less input delay in fights: each frame is shown 1 or 2 frames ahead. 1 shows the real frame a frame sooner; "
                    "2 also guesses one frame on the controls held now. Each frame ahead costs a frame of the game's work more: off on a slow PC.");
            if (n)
                snprintf(r->value, sizeof r->value, ui_text(n == 1 ? "%d frame" : "%d frames"), n);
            else
                snprintf(r->value, sizeof r->value, "off");
            note_env(r, "SSBU_RUNAHEAD");
        }
#endif
        r = add(R_CURSOR, K_CHOICE, W_NOW, "Hide mouse cursor", "Hides the cursor over the game after 2 seconds without moving it.");
        snprintf(r->value, sizeof r->value, "%s", ds.hide_cursor ? "When idle" : "Never");
        r = add(R_MOUSE_CURSOR, K_CHOICE, W_NOW, "Mouse on the character select",
                "The mouse moves player 1's hand on the character select: left click is A, right click B, the "
                "wheel over a fighter the next skin. The other menus have the mouse too, scroll bars included.");
        snprintf(r->value, sizeof r->value, "%s", on_off(display_mouse_cursor()));
        note_env(r, "SSBU_MOUSE_CURSOR");
        r = add(R_MOUSE_LOCK, K_CHOICE, W_NOW, "Keep the mouse in the window",
                "In full screen the pointer stays in the game's window while the game has the focus. The Windows key or "
                "Alt+Tab lets it out; it is kept in again when the game is back in front.");
        snprintf(r->value, sizeof r->value, "%s", on_off(display_mouse_lock()));
        r = add(R_OVERLAY, K_CHOICE, W_NOW, "Show FPS", "The frame rate and a graph of frame times (F1 shows or hides it while playing; F2 adds details).");
        {   /* (overlay = 0, 1, 2 in display.ini: off, the frame rate, with its details) */
            int level = overlay_on ? (*overlay_on ? (overlay_details && *overlay_details ? 2 : 1) : 0) : ds.overlay;
            snprintf(r->value, sizeof r->value, "%s", ui_text(level == 2 ? "Details" : level ? "FPS" : "Off"));
        }
        note_env(r, "SSBU_OVERLAY");
#ifndef __APPLE__
        add(R_HUD_OPEN, K_ACTION, W_NONE, "Looks, place and size", "How it looks: only the number or everything, its graph, its place and its size, changed over the game with the mouse.");
#endif
#ifdef __APPLE__
        r = add(R_SIZE, K_CHOICE, W_RESTART, "Window size", "The size of the game's window when it is not full screen, in points (on a Retina display, a point is 2 x 2 pixels).");
        snprintf(r->value, sizeof r->value, "%d x %d", ds.width, ds.height);
#else
        r = add(R_SIZE, ds.mode == DISPLAY_WINDOWED ? K_CHOICE : K_INFO, W_NOW, "Window size",
                "The size of the game's window when it is not full screen, at 100% Windows scaling. The width follows the aspect ratio, "
                "and sizes too big for your monitor are left out.");
        snprintf(r->value, sizeof r->value, "%d x %d", (int)((float)ds.height * display_aspect() + 0.5f), ds.height);
        if (ds.mode != DISPLAY_WINDOWED) snprintf(r->note, sizeof r->note, "windowed only");
#endif
        note_env(r, "SSBU_WINDOW_SIZE");
#ifdef __APPLE__
        int scale_when = W_RESTART;
#else
        int scale_when = W_NOW;   /* (Direct3D 11 and Vulkan take it at their next present) */
#endif
        r = add(R_SCALE, K_CHOICE, scale_when, "Render scale",
                "How many times 1920x1080 the game draws at: sharper on a big screen, more work for the graphics card. Auto: as many pixels as the window has.");
        if (ds.render_scale <= 0)
            snprintf(r->value, sizeof r->value, "Auto (match window)");
        else /* (x, not the launchers' ×: the menu's font has only the characters its catalogs use) */
            snprintf(r->value, sizeof r->value, "%gx%s", ds.render_scale, ds.render_scale == 1 ? " (1080p)" : ds.render_scale == 1.5f ? " (1620p)"
                                                                           : ds.render_scale == 2 ? " (4K)" : ds.render_scale == 3 ? " (6K)" : "");
        note_env(r, "SSBU_RENDER_SCALE");
        int original = !_stricmp(display_aspect_setting(), "16:9"), locked = display_shape_locked();
        r = add(R_ASPECT, K_CHOICE, W_NOW, "Aspect ratio",
                "16:9 (original) is the game as it was made. A wider aspect ratio shows more of the stage at the sides without stretching "
                "anything, and fights play exactly as they do at 16:9. The damage meters stay in the middle; menus and panels move to the sides. 21:9 and 32:9 match your monitor "
                "when it is close to that shape, and Auto always matches your monitor. Window follows the game window: drag it to any size, wider than 32:9 too (menus stop at 32:9). Online matches are played at 16:9. "
                "Not on macOS yet.");
        snprintf(r->value, sizeof r->value, "%s", !_stricmp(display_aspect_setting(), "auto") ? "Auto (match monitor)" : display_aspect_setting());
        if (locked && !original) snprintf(r->note, sizeof r->note, "not on macOS yet");
        note_env(r, "SSBU_ASPECT");
        r = add(R_VIEW, original || locked ? K_INFO : K_CHOICE, W_NOW, "Viewtype",
                "wide: the game's own camera with the sides added (it can show past the stage). zoomed: the fight framed for the wider "
                "picture, closer and kept on the stage. hybrid: wide, zoomed in just enough to keep the picture on the stage.");
        {
            int v = display_view();
            snprintf(r->value, sizeof r->value, "%s", v == VIEW_WIDE ? "wide" : v == VIEW_ZOOMED ? "zoomed" : "hybrid");
        }
        if (original || locked) snprintf(r->note, sizeof r->note, "only wider than 16:9");
        note_env(r, "SSBU_VIEW");
        r = add(R_TIMER, K_CHOICE, W_NOW, "Timer position",
                "Where the timer sits in a fight. Right is the game's own place, in the top-right corner of the picture. "
                "Center and left move it along the top; hidden takes it away.");
        {
            static const char *const TIMERS[] = {"right", "center", "left", "hidden"};
            snprintf(r->value, sizeof r->value, "%s", TIMERS[display_timer() & 3]);
        }
        note_env(r, "SSBU_TIMER");
#ifdef _WIN32
        r = add(R_GPU, K_CHOICE, W_RESTART, "Graphics card", "Auto picks the fastest card (on a laptop, the NVIDIA or AMD one). Pick another to use it instead.");
        snprintf(r->value, sizeof r->value, "%s", !_stricmp(ds.gpu, "auto") ? "Auto (fastest)" : !_stricmp(ds.gpu, "warp") ? "WARP (no card, slow)" : ds.gpu);
        note_env(r, "SSBU_GPU");
#endif
#ifndef __APPLE__   /* (Linux too: since 0.6.4 it draws with Vulkan, and DXVK is the other choice) */
        r = add(R_RENDERER, K_CHOICE, W_RESTART, "Renderer",
#ifdef _WIN32
                "Auto: Vulkan on an AMD, NVIDIA or Intel card (no first-use stutter there), Direct3D 11 on any other. Direct3D 11 or Vulkan: that one on any card."
                " If Vulkan cannot start (its shaders come from ssbu_glslang.dll beside the game, which needs the Visual C++ runtime), or"
                " stopped the game in its first seconds twice in a row, or lost the graphics device with this driver, Direct3D 11 draws and the log says why."
#elif defined(__linux__)
                "auto: Vulkan, and DXVK (Direct3D 11 on Vulkan) if Vulkan cannot start, or stopped the game in its first seconds twice in a row;"
                " the log says why. direct3d11: DXVK. vulkan: Vulkan."
#else
                "DXVK: Direct3D 11 on Vulkan, the renderer the game is played and tested with. Vulkan: in development; until it can draw the game, "
                "the game checks Vulkan at its start, says what it found in its log, and draws as before."
#endif
                );
        snprintf(r->value, sizeof r->value, "%s", ds.renderer == RENDERER_VULKAN ? "Vulkan" : ds.renderer == RENDERER_D3D11 ? D3D11_WORDS : "Auto");
#ifndef __APPLE__
        /* (auto says which one it picked: a player on an NVIDIA card read "auto" as Vulkan, 2026-11-10. Only while the
         * setting is the one this start began with: display_renderer() is what the renderer was chosen from.) */
        if (ds.renderer == RENDERER_DEFAULT && display_renderer() == RENDERER_DEFAULT)
            snprintf(r->value, sizeof r->value, "Auto (%s)", gfx_renderer() == RENDERER_VULKAN ? "Vulkan" : D3D11_WORDS);
#endif
        note_env(r, "SSBU_RENDERER");
#endif
        break;
    case P_PADS:
        if (!npads_connected)
        {
            r = add(R_NONE, K_INFO, W_NONE, "Controllers", "Plug in or pair a controller: it shows here as it connects. The keyboard works too (see below).");
            snprintf(r->value, sizeof r->value, ui_text("none connected"));
        }
        else
        {
            r = add(R_CTRLS, K_ACTION, W_NONE, "Customize controllers...", "Each connected controller's buttons, sticks and rumble: one row a controller.");
            snprintf(r->value, sizeof r->value, "%d connected", npads_connected);
        }
        if (npads_connected >= 2) /* (one controller has nothing to switch) */
            add(R_ASSIGN, K_ACTION, W_NONE, "Switch player...", "Choose which controller is player 1, 2, 3 ...: press A on each, in order.");
        r = add(R_KEYBOARD, K_CHOICE, W_NOW, "Keyboard player",
                "The keyboard adds to this player. Its keys: Keyboard keys... (by default arrows move, Z X C V are A B X Y, A S are L R, Q W are ZL ZR, Enter is +, I J K L the right stick).");
        if (pad_keyboard_slot() < 0)
            snprintf(r->value, sizeof r->value, ui_text("None"));
        else
            snprintf(r->value, sizeof r->value, ui_text("Player %d"), pad_keyboard_slot() + 1);
        r = add(R_KB_MOVE, K_CHOICE, W_NOW, "Keyboard controls",
                "Standard: a direction key pushes the stick fully, Shift part way. Smash Flash 2: a key walks, pressed twice it dashes. Leverless: plays like a leverless controller, after HayBox, on W A S D with one modifier (Shift); it has its own Keyboard keys...");
        {
            static const char *const MOVES[PAD_MOVES] = {"Standard", "Smash Flash 2", "Leverless (WASD)"};
            snprintf(r->value, sizeof r->value, "%s", ui_text(MOVES[pad_keyboard_movement()]));
        }
        note_env(r, "SSBU_KEYBOARD_MOVEMENT");
        add(R_NONAME, K_ACTION, W_NOW, "No Name's buttons...", "What each button does for a player who plays without a name, as every newly connected controller does: the game's own button settings. A name's own: the gear beside it on the character select.");
        add(R_KEYS, K_ACTION, W_NONE, "Keyboard keys...", "Which key is each of the game's buttons and stick directions ([keyboard] in controllers.ini; [leverless] for the Leverless controls).");
        r = add(R_BACKGROUND, K_CHOICE, W_NOW, "Controllers in background", "On: controllers work while another window is in front. Off: only while the game's window is.");
        snprintf(r->value, sizeof r->value, "%s", on_off(pad_background()));
        r = add(R_PADS_FILE, K_ACTION, W_NONE, "Open controllers.ini", "Everything else, by hand: settings per kind of pad, more remaps. Changes there count at the next start.");
        snprintf(r->value, sizeof r->value, "%s", pad_ini_path());
        break;
    case P_CTRLS:
        r = add(R_CTRLS_BACK, K_ACTION, W_NONE, "< Back", "Back to the controllers.");
        snprintf(r->value, sizeof r->value, "Controllers");
        for (int s = 0; s < PAD_SLOTS; s++) /* a row a connected controller; A / Enter opens its settings */
        {
            if (!pads[s].connected)
                continue;
            char label[24];
            if (pads[s].slot >= 0)
                snprintf(label, sizeof label, "Player %d", pads[s].slot + 1);
            else
                snprintf(label, sizeof label, "No player");
            r = add(R_PADSEL_FIRST + s, K_ACTION, W_NONE, label, "This controller's buttons, sticks and rumble.");
            snprintf(r->value, sizeof r->value, "%.80s", pads[s].name);
        }
        break;
    case P_CUSTOM:
    {
        r = add(R_CUSTOM_BACK, K_ACTION, W_NONE, "< Back", "Back to the controllers.");
        snprintf(r->value, sizeof r->value, "Controllers");
        if (pad)
        {
            r = add(R_PAD_LAYOUT, K_CHOICE, W_NOW, "Face buttons",
                    "By position: as on a Switch pad, the right button is A. By label: the letter printed on the pad (an Xbox pad's A is A; PlayStation pads stay by position).");
            snprintf(r->value, sizeof r->value, "%s", pad->layout ? "by label" : "by position");
            add(R_PAD_REMAP, K_ACTION, W_NOW, "Buttons...", "Which control on this pad is each of the game's buttons.");
            add(R_PAD_STICKS, K_ACTION, W_NONE, "Sticks...", "Stick scaling and calibration, the dead zone and stick taunts.");
            add(R_PAD_RUMBLEPAGE, K_ACTION, W_NONE, "Rumble...", "Rumble on or off, its strength for this controller, and a test.");
            add(R_PAD_INPUTS, K_ACTION, W_NONE, "Test inputs...", "The sticks' and triggers' numbers live: what the game gets, what the pad reports, the adapter's centre, reach and speed. Moving a stick does not move the menu there.");
            r = add(R_PAD_DPAD, K_CHOICE, W_NOW, "D-pad moves", "On: the D-pad drives the left stick (tap to walk, double-tap to dash) and no longer presses the taunt buttons. Off: the D-pad is the D-pad.");
            snprintf(r->value, sizeof r->value, "%s", on_off(pad->dpad_moves));
            r = add(R_PAD_TRIGGER, K_CHOICE, W_NOW, "Trigger press point",
                    pad_is_gc(pad) ? "How far L / R are pulled before the game counts them as pressed. (1:1 w/ Switch) is the game's own press point."
                                   : "How far a trigger is pulled before it counts as ZL / ZR. (default) marks the value the game starts with.");
            snprintf(r->value, sizeof r->value, "%d%%%s", pad->trigger, pad->trigger != trigger_default(pad) ? "" : pad_is_gc(pad) ? " (1:1 w/ Switch)" : " (default)");
            add(R_PAD_RESET, K_ACTION, W_NOW, "Reset controller to defaults", "Everything set for this controller on these pages (face buttons, buttons, dead zone, stick range, stick taunts, rumble strength, D-pad moves, trigger press point) goes back to the defaults. Asks first.");
            set_pad_notes(pad);
        }
        break;
    }
    case P_ASSIGN:
    {
        r = add(R_ASSIGN_BACK, K_ACTION, W_NONE, "< Back", "Back to the controllers.");
        snprintf(r->value, sizeof r->value, "Controllers");
        for (int k = 1; k < assign_n; k++)
        {
            char label[24];
            snprintf(label, sizeof label, "Player %d", k);
            r = add(R_NONE, K_INFO, W_NONE, label, "This controller is this player.");
            snprintf(r->value, sizeof r->value, "%.80s", assign_name[k - 1]);
        }
        int free_pad = 0;
        for (int i = 0; i < PAD_SLOTS; i++)
            free_pad |= assign_free(&pads[i]);
        if (assign_n <= PAD_SLOTS && free_pad)
        {
            char label[40];
            snprintf(label, sizeof label, "Press A for player %d", assign_n);
            add(R_ASSIGN_WAIT, K_ACTION, W_NONE, label, "Press A on the controller that should be this player.");
        }
        break;
    }
    case P_REMAP:
        r = add(R_REMAP_BACK, K_ACTION, W_NONE, "< Back", "Back to Customize controller.");
        snprintf(r->value, sizeof r->value, "Customize controller");
        for (int i = 0; pad && i < 16; i++)
        {
            int b = REMAP_ORDER[i];
            char label[24];
            snprintf(label, sizeof label, "%s", pad_button_name(b));
            r = add(R_REMAP_FIRST + b, K_ACTION, W_NOW, label, "A or Enter: then press the control for this button. Y or Delete: its default again.");
            snprintf(r->value, sizeof r->value, "%s", pad->map[b]);
        }
        if (pad)
            add(R_REMAP_RESET, K_ACTION, W_NOW, "Reset buttons to defaults", "Every button of this controller back to its default control. Asks first.");
        break;
    case P_KEYS:
        r = add(R_KEYS_BACK, K_ACTION, W_NONE, "< Back", "Back to the controllers' settings.");
        snprintf(r->value, sizeof r->value, "Controllers");
        for (int i = 0; i < pad_key_count(); i++)
        {
            int b = i < 16 ? REMAP_ORDER[i] : i;
            r = add(R_KEY_FIRST + b, K_ACTION, W_NOW, pad_key_label(b), "A or Enter: then press the key for this. Y or Delete: its default again.");
            pad_key_names(b, r->value, sizeof r->value);
        }
        add(R_KEYS_RESET, K_ACTION, W_NOW, "Reset keys to defaults",
            pad_keyboard_movement() == PAD_MOVE_LEVERLESS
                ? "Every key of the WASD layout back to its default: W A S D move, Shift is the modifier, U is A, O is B, Space jumps, E and Semicolon shield, Q and P grab, I J K L the right stick, the arrows the d-pad. Asks first."
                : "Every key back to its default: arrows, Z X C V, A S, Q W, Enter, Backspace, I J K L, Shift to walk. Asks first.");
        break;
    case P_STICKS:
    {
        r = add(R_STICKS_BACK, K_ACTION, W_NONE, "< Back", "Back to Customize controller.");
        snprintf(r->value, sizeof r->value, "Customize controller");
        PadUsbAxes ua;
        int have_ua = pad && pad->usb_port >= 0 && padusb_axes(pad->usb_port, &ua);
        if (have_ua || (pad && pad->pc_mode)) /* (a GameCube adapter: Windows' own reader, hle_padusb.c; or in PC mode, read by SDL) */
        {
            r = add(R_GC_SWITCH, K_CHOICE, W_NOW, "GameCube stick scaling",
                    have_ua ? "1:1 Switch: the same numbers a Switch console uses for this adapter, no dead zone. OpenSmash original: the earlier scaling, with a dead zone and a reach that adjusts to your stick. Applies to all GameCube adapters."
                            : "1:1 Switch: an estimate of the numbers a Switch console uses (this adapter in PC mode scales the sticks itself; the Wii U mode is exact), no dead zone. OpenSmash original: the earlier scaling, with a dead zone. Applies to all GameCube adapters.");
            snprintf(r->value, sizeof r->value, "%s", pad_gc_switch() ? "1:1 Switch" : "OpenSmash original");
            note_env(r, "SSBU_GC_SWITCH");
            if (have_ua)
                add(R_PAD_RECAL, K_ACTION, W_NOW, "Recalibrate sticks",
                    "Measures the sticks' centre and reach again: let go of the sticks and triggers, then A or Enter. "
                    "(They are measured as the controller is plugged in, too.)");
        }
        if (pad && pad->usb_port < 0)
        {
            r = add(R_PAD_CAL, K_ACTION, W_NOW, "Calibrate sticks", "Measures this controller's sticks: where they rest, and how far they go each way. For a stick that drifts or stops short of the edge.");
            snprintf(r->value, sizeof r->value, "%s", ui_text(pad->calibrated == 3 ? "Both sticks" : pad->calibrated == 1 ? "Left stick" : pad->calibrated == 2 ? "Right stick" : "None"));
        }
        if (pad)
        {
            r = add(R_PAD_DEADZONE, K_CHOICE, W_NOW, "Stick dead zone", "How much of the sticks' travel around the centre is ignored: raise it if a worn stick drifts.");
            snprintf(r->value, sizeof r->value, "%d%%", pad->deadzone);
            if ((pad->usb_port >= 0 && pad_gc_switch() && pad->dz_default) || pad->pc_scaled)
                snprintf(r->value, sizeof r->value, "none (1:1 Switch)"); /* (the default 10 stands aside there; another value counts) */
            r = add(R_PAD_STICKTAUNT, K_CHOICE, W_NOW, "Stick taunts", "On: the left stick's four directions press the taunt buttons and the stick no longer moves (use with D-pad moves). Off: the stick is the stick.");
            snprintf(r->value, sizeof r->value, "%s", on_off(pad->stick_taunts));
            add(R_STICKS_RESET, K_ACTION, W_NOW, "Reset sticks to defaults", "The dead zone, the range, the calibration and stick taunts of this controller back to their defaults (and, for a GameCube adapter, the stick scaling). Asks first.");
            set_pad_notes(pad);
        }
        break;
    }
    case P_PICKS:
    {
        int n_on = 0;
        for (int k = 0; k < picks_n; k++)
            n_on += picks_on[k] != 0;
        r = add(R_PICK_PLAY, K_ACTION, W_NONE, picks_live ? "Done" : "Play!",
                picks_live ? "Use the modes switched on below. B or Esc: back, with nothing changed." : "Start with the modes switched on below. B or Esc: back, with none of them.");
        if (n_on || (picks_ncycle && picks_cycle_at > 0))
        {
            char *v = r->value;
            size_t room = sizeof r->value;
            v[0] = 0;
            if (picks_ncycle && picks_cycle_at > 0)
                snprintf(v, room, "%s", picks_cycle[picks_cycle_at].label);
            for (int k = 0; k < picks_n; k++)
                if (picks_on[k])
                {
                    size_t len = strlen(v);
                    snprintf(v + len, room - len, "%s%s", len ? ", " : "", picks_toggles[k].label);
                }
        }
        else
            snprintf(r->value, sizeof r->value, "%s", ui_text("No modes"));
        if (picks_ncycle)
        {
            r = add(R_PICK_CYCLE, K_CHOICE, W_NONE, picks_cycle[0].label, picks_cycle[picks_cycle_at].help);
            snprintf(r->value, sizeof r->value, "%s", picks_cycle_at > 0 ? picks_cycle[picks_cycle_at].label : ui_text("None"));
        }
        for (int k = 0; k < picks_n && k < MENU_PICKS; k++)
        {
            r = add(R_PICK_FIRST + k, K_CHOICE, W_NONE, picks_toggles[k].label, picks_toggles[k].help);
            snprintf(r->value, sizeof r->value, "%s", on_off(picks_on[k]));
        }
        break;
    }
    case P_RUMBLE:
    {
        r = add(R_RUMBLE_BACK, K_ACTION, W_NONE, "< Back", "Back to Customize controller.");
        snprintf(r->value, sizeof r->value, "Customize controller");
        r = add(R_RUMBLE, K_CHOICE, W_NOW, "Rumble", "On: controllers rumble, each as strong as its own strength below. Off: no controller rumbles.");
        snprintf(r->value, sizeof r->value, "%s", on_off(pad_rumble_on()));
        if (pad)
        {
            r = add(R_PAD_RUMBLE, K_CHOICE, W_NOW, "Rumble strength", "The strength of the rumble on this controller; 0 is off.");
            snprintf(r->value, sizeof r->value, "%d%%", pad->rumble);
            add(R_PAD_TEST, K_ACTION, W_NONE, "Test rumble", "Rumbles this controller for half a second.");
            set_pad_notes(pad);
        }
        add(R_RUMBLE_RESET, K_ACTION, W_NOW, "Reset rumble to defaults", "Rumble on, and this controller's strength back to its default. Asks first.");
        break;
    }
    case P_INPUTS:
    {
        r = add(R_INPUTS_BACK, K_ACTION, W_NONE, "< Back", "Back to Customize controller.");
        snprintf(r->value, sizeof r->value, "Customize controller");
        PadUsbAxes ua;
        int have_ua = pad && pad->usb_port >= 0 && padusb_axes(pad->usb_port, &ua);
        if (pad && pad->slot >= 0)
        {
            PadState st;
            pad_get((u32)pad->slot, &st);
            static const char *const STICKS[2] = {"Left stick", "C stick"};
            for (int k = 0; k < 2; k++)
            {
                i32 x = k ? st.rx : st.lx, y = k ? st.ry : st.ly;
                int mag = (int)(hypot((double)x, (double)y) * 100 / 32767);
                char label[32];
                snprintf(label, sizeof label, "%s x / y", STICKS[k]);
                r = add(R_NONE, K_INFO, W_NONE, label, "The stick as the game gets it (x / y, and how far it is pushed), after the calibration and the dead zone.");
                snprintf(r->value, sizeof r->value, "%d / %d (%d%%)", x, y, mag > 100 ? 100 : mag);
                int i = k * 2; /* (PadInfo's axis order: lx ly rx ry lt rt) */
                snprintf(label, sizeof label, "%s x / y seen", STICKS[k]);
                r = add(R_NONE, K_INFO, W_NONE, label,
                        "The axes (x / y) as this pad reports them, and the least and most seen since it was plugged in (or the recalibration under Sticks).");
                snprintf(r->value, sizeof r->value, "%d / %d (seen %d to %d / %d to %d)", pad->axis[i], pad->axis[i + 1], pad->axis_lo[i], pad->axis_hi[i],
                         pad->axis_lo[i + 1], pad->axis_hi[i + 1]);
            }
            r = add(R_NONE, K_INFO, W_NONE, "L / R trigger",
                    "The triggers (L / R) as this pad reports them, and the least and most seen since it was plugged in (or the recalibration under Sticks).");
            snprintf(r->value, sizeof r->value, "%d / %d (seen %d to %d / %d to %d)", pad->axis[4], pad->axis[5], pad->axis_lo[4], pad->axis_hi[4],
                     pad->axis_lo[5], pad->axis_hi[5]);
            if (have_ua)
            {
                int hz = padusb_rate(pad->usb_port);
                int adapter = !strncmp(pad->guid, "gcadapter", 9); /* (the Wii U adapter: 125 Hz is its full speed) */
                int slow = adapter && hz > 0 && hz < 125;
                r = add(R_NONE, K_INFO, W_NONE, "Adapter speed",
                        slow ? "How many times a second the adapter reports: every report is a chance for an input, so less than 125 Hz "
                               "is added delay. It can reach 125 Hz: plug it into a USB port on the machine itself (not a hub), "
                               "and keep the switch on its Wii U side."
                             : "How many times a second the adapter reports (in its Wii U mode, as read here): 125 Hz is its full speed.");
                if (hz)
                    snprintf(r->value, sizeof r->value, "%d Hz%s", hz, slow ? " (can be 125, plug it into a faster USB port)" : "");
                else
                    snprintf(r->value, sizeof r->value, ui_text("measuring..."));
                r->warn = slow;
                static const char *const AXES[2] = {"Adapter stick x / y", "Adapter C-stick x / y"};
                for (int k = 0; k < 2; k++)
                {
                    int a = k * 2, b = a + 1;
                    r = add(R_NONE, K_INFO, W_NONE, AXES[k],
                            "The adapter's own numbers for x / y (0-255), the centre measured for each, and how far each way reads as fully pushed (x / y).");
                    snprintf(r->value, sizeof r->value, "%d / %d (centre %d / %d, reach -%d..+%d / -%d..+%d)", ua.raw[a], ua.raw[b], ua.centre[a], ua.centre[b],
                             ua.lo[a], ua.hi[a], ua.lo[b], ua.hi[b]);
                }
            }
            else
            {
                add(R_NONE, K_INFO, W_NONE, "Its calibration",
                    "This pad's own driver's: it measures the sticks as the pad is plugged in (replug it to measure them again).");
            }
        }
        break;
    }
    case P_ONLINE:
    {
        const char *launcher = net_private_play() ? "Host / Join (this start)" : getenv("SSBU_NET_RELAY") && *getenv("SSBU_NET_RELAY") ? "SSBU_NET_RELAY set" : getenv("SSBU_NET_HOST") && *getenv("SSBU_NET_HOST") ? "hosting (launcher)"
                                                                                                                                                                  : NULL;
        r = add(R_NET_STATUS, K_INFO, W_NONE, "Now", "What the game is connected to.");
        char status[512];
        net_status(status, sizeof status);
        char *nl = strchr(status, '\n');
        if (nl)
        {
            *nl = 0;
            help_set(r, "What the game is connected to.\n%s", nl + 1);
        } /* (a refusal's what-differs, the room's players) */
        snprintf(r->value, sizeof r->value, "%.110s", status[0] ? status : net_configured() ? "connecting..."
                                                                                            : "offline");
#ifdef _WIN32
        char share[12];
        if (net_share_code(share))
            add(R_NET_COPY_CODE, K_ACTION, W_NONE, "Copy room code", "Copies your room's code again, to give to friends. It contains your internet address: share it only with people you trust.");
#endif
        if (yuzu_client())
        {
            r = add(R_NET_MODE, K_INFO, W_NONE, "Connection", "Change the room server and nickname in the launcher: Settings > Yuzu room.");
            snprintf(r->value, sizeof r->value, ui_text("yuzu compatible (client)"));
            r = add(R_NET_NAME, K_INFO, W_NONE, "Your name", "The nickname used to join this existing room server.");
            snprintf(r->value, sizeof r->value, "%s", net_player_name());
            r = add(R_NET_PROTOCOL, K_INFO, W_NONE, "Room protocol", "Game traffic uses the room server. OpenSmash P2P, matchmaking and rollback are unavailable.");
            snprintf(r->value, sizeof r->value, ui_text("yuzu version 1"));
            break;
        }
        r = add(R_NET_MODE, K_CHOICE, W_RESTART, "Online mode",
                "Official servers: everyone's rooms on your region's server (EU / NA East / SA); every match is relayed, so no player's address reaches another. "
                "Private lobby: only players with the same code. Your own server: host:port. "
                "Offline: no netplay. LAN: a private room hosted on your local network, found by itself.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(NET_MODES[net.mode]));
        if (net.mode == NET_HOST)
            r->help = ui_text("Host a room: this PC runs the room while the game is open, and friends can see your IP address. Once the game "
                              "runs as host, netplay_address.txt says what to give friends. The room code also shows at the top (Now) "
                              "when an outside address for friends is found.");
        if (net.mode == NET_PRIVATE || net.mode == NET_CUSTOM || net.mode == NET_HOST)
        {
            if (net.mode == NET_HOST)
            {
                r = add(R_NET_CODE, K_TEXT, W_RESTART, "Room name", "Your room's name (letters and digits, no spaces). Friends who join with the room "
                        "code must set the same name as their lobby code, unless it is smash.");
                snprintf(r->value, sizeof r->value, "%s", net.host_room[0] ? net.host_room : "smash");
            }
            else
            {
                r = add(R_NET_CODE, K_TEXT, W_RESTART, "Lobby code", "Players with the same code see each other's rooms (letters and digits, no spaces).");
                snprintf(r->value, sizeof r->value, "%s", net.code[0] ? net.code : (net.mode == NET_PRIVATE ? "friends" : "Not set"));
            }
        }
        if (net.mode == NET_CUSTOM)
        {
            r = add(R_NET_SERVER, K_TEXT, W_RESTART, "Server address", "The lobby server's address and port, e.g. 192.168.1.20:39420.");
            snprintf(r->value, sizeof r->value, "%s", net.custom[0] ? net.custom : "Not set");
        }
        if (net.mode == NET_PUBLIC || net.mode == NET_PRIVATE)
        { /* (the official lobbies, one a region: net_region.c; config/server_region.txt, the launcher's too) */
            int other = 0, region = net_region_setting(&other), ms = -1, pick = other || region >= 0 ? -1 : net_region_auto(&ms);
            r = add(R_NET_REGION, other ? K_INFO : K_CHOICE, other ? W_NONE : W_RESTART, "Server region",
                    other ? "This install names its own official server (config/official_lobby.txt or SSBU_OFFICIAL_LOBBY): no regions."
                          : "The official server you play on. Auto: the closest one (the lowest ping). Players on another region are not listed.");
            if (other)
                snprintf(r->value, sizeof r->value, "%.60s", net_official_lobby());
            else if (region >= 0)
                snprintf(r->value, sizeof r->value, "%s", region_name(&NET_REGIONS[region]));
            else if (pick >= 0 && ms >= 0)
                snprintf(r->value, sizeof r->value, "Auto (%s, %d ms)", region_name(&NET_REGIONS[pick]), ms);
            else if (pick >= 0)
                snprintf(r->value, sizeof r->value, "Auto (%s)", region_name(&NET_REGIONS[pick]));
            else
                snprintf(r->value, sizeof r->value, "%s", ui_text("Auto"));
        }
        r = add(R_NET_NAME, K_TEXT, W_RESTART, "Your name", "What other players see (up to 32 letters).");
        snprintf(r->value, sizeof r->value, "%s", net.name[0] ? net.name : "(picked at the first online start)");
        r = add(R_NET_DIRECT, K_CHOICE, W_RESTART, "Direct connections",
                "Private rooms and LAN only. On: players connect to each other directly (less lag), and a room on this network is announced. Off: everything goes through the host's game. The official lobbies never use direct connections.");
        snprintf(r->value, sizeof r->value, "%s", on_off(net.direct));
        r = add(R_NET_DELAY, K_CHOICE, W_NOW, "Input delay",
                "The frames online matches wait before your inputs count (Auto: chosen from the connection). With Rollback netcode: the match's delay when you host it, and asked of the host when you join (a host on Auto plays at it); at most 8. Fewer frames answer sooner but roll back more on a slow connection. Counts from the next match.");
        {
            int d = online_delay_setting(), a = online_delay_last_auto();
            if (d >= 0)
                snprintf(r->value, sizeof r->value, ui_text(d == 1 ? "%d frame" : "%d frames"), d);
            else if (a >= 0)
                snprintf(r->value, sizeof r->value, ui_text("Auto (%d last match)"), a);
            else
                snprintf(r->value, sizeof r->value, ui_text("Auto"));
        }
        {   /* (rollback netplay: hle_rb_core.c) */
            int kernel_rb_auto_allowed(void);   /* (kernel.c: Windows and macOS; Linux but for SSBU_RB_LINUX=0 or a kernel before 6.7) */
            if (kernel_rb_auto_allowed()) {
                r = add(R_NET_ROLLBACK, K_CHOICE, W_RESTART, "Rollback netcode",
                        "On: Quickplay and Local Wireless room matches are played with rollback when the other player has it on too (your inputs answer at once). Off: the game's own netcode.");
                snprintf(r->value, sizeof r->value, "%s", on_off(net.rollback));
            } else {   /* (Linux: off and not a choice, whatever online_rollback.txt says - kernel_rb_switch) */
                r = add(R_NET_ROLLBACK, K_INFO, W_NONE, "Rollback netcode",
                        "Off on this PC: it needs Linux 6.7 or newer, or SSBU_RB_LINUX=0 is set. Matches use the game's own netcode.");
                snprintf(r->value, sizeof r->value, "%s", on_off(0));
            }
        }
        for (int i = 1; i < nrows; i++)
        {
            if (rows[i].id == R_NET_COPY_CODE || (rows[i].id == R_NET_ROLLBACK && rows[i].kind == K_INFO))
                continue; /* (no setting: nothing overrides it) */
#ifdef __APPLE__
            if (rows[i].id == R_NET_ROLLBACK && launcher)
                continue; /* (every start names the lobby in SSBU_NET_RELAY, tools/mac/launch.sh, which says nothing about this row) */
#endif
            if (launcher)
                snprintf(rows[i].note, sizeof rows[i].note, "%s", launcher);
            else if (!settings_online())
                snprintf(rows[i].note, sizeof rows[i].note, ui_text("for Play SSBU"));
        }
        r = add(R_ONLINE_ONLY_TWO, K_CHOICE, W_NOW, "1-on-1 only",
                "On: your preferred rules are 1-on-1 whenever you go into Quickplay, and stay so. If you still land in a room of 3 or 4 players, the game "
                "goes back to the character select by itself, and you can search again. The others see a player who left. Battle Arenas and Local Wireless "
                "rooms are left alone. Rollback plays 1-on-1 alone.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(display_online_only_two() ? "on" : "off"));
        r = add(R_ONLINE_STAGES, K_CHOICE, W_NOW, "Quickplay stages",
                "The stages your game picks from in Quickplay. tournament legal: the eight tournaments play on, hazards off. all stages: as your preferred rules "
                "say. your own list: made on the stage select, with Arrange stages > Online stages. When the other player's game picks, the stage is theirs. "
                "Offline you have every stage.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(ONLINE_STAGES[sel_online_mode()]));
        r = add(R_ONLINE_OMEGA_FD, K_CHOICE, W_NOW, "Omega stages",
                "Final Destination: when an online match is on an Omega stage and your game picks it, it is always Final Destination. "
                "When the other player's game picks, the stage is theirs. Matches on other kinds of stages stay as they are. "
                "Set Omega form in the game's own online preferences, and Quickplay stages here to all stages, to get Omega matches. Counts from the next match.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(display_online_omega_fd() ? "Final Destination" : "all"));
        add_protocol_row(); /* (read with any lobby: no launcher's note) */
        if (restart_pending)
            add(R_RESTART, K_ACTION, W_NONE, "Restart now", "Starts the game again, with the changes. A match in progress is lost.");
#ifdef _WIN32
        else
        {
            /* (2026-12-11) The way out of an Online room the game keeps the player in - a Quickplay opponent who never connects
             * leaves it at "Get Ready" with the pause menu shut: the game started again, at its title screen (the same as
             * Restart the game; hle_rb_core.c online_room_now says when) */
            int online_room_now(void);
            if (online_room_now())
                add(R_ONLINE_LEAVE, K_ACTION, W_NONE, "Leave online play",
                    "Ends the game's connection to the online server, as a dropped connection would: the game shows its own error and "
                    "goes back to its Online menu (choose Online again to play on). The way out of an online room that won't let you "
                    "leave - an opponent who never connects keeps Quickplay at Get Ready, the pause menu shut. Holding - (Select) for 2 seconds "
                    "does the same, and the game's connection error that follows is answered for you. A match in progress is lost.");
        }
#endif
        break;
    }
    case P_MODS:
        mods_rows(!same);
        break;
    case P_AUDIO: /* (the game's own Options > Sound: hle_game_audio.c) */
        r = add(R_SND_MUSIC, K_CHOICE, W_NOW, "Music", "How loud the music is. The same setting as the game's own Options > Sound, heard at once. Click on the bar, or on the number to type one.");
        snprintf(r->value, sizeof r->value, "%d", game_audio_get(GAME_AUDIO_MUSIC));
        r = add(R_SND_EFFECTS, K_CHOICE, W_NOW, "SFX", "How loud the sound effects are. The same setting as the game's own Options > Sound, heard at once. Click on the bar, or on the number to type one.");
        snprintf(r->value, sizeof r->value, "%d", game_audio_get(GAME_AUDIO_EFFECTS));
        r = add(R_SND_VOICES, K_CHOICE, W_NOW, "Voices", "How loud the voices are. The same setting as the game's own Options > Sound, heard at once. Click on the bar, or on the number to type one.");
        snprintf(r->value, sizeof r->value, "%d", game_audio_get(GAME_AUDIO_VOICES));
        r = add(R_SND_EQ, K_CHOICE, W_NOW, "Equalization", "More of the low sounds, or more of the high ones. The same setting as the game's own Options > Sound.");
        snprintf(r->value, sizeof r->value, "%s", EQ_NAMES[game_audio_get(GAME_AUDIO_EQ)]);
        r = add(R_VOLUME, K_CHOICE, W_NOW, "Overall volume", "The game's whole sound, over the four above; 0 is silent.");
        snprintf(r->value, sizeof r->value, "%d", audio_master_volume());
        note_env(r, "SSBU_VOLUME");
        break;
    case P_THEME: /* (this menu's own looks: each is seen at once) */
        look_load();
        r = add(R_LOOK, K_CHOICE, W_NOW, "Style", "How this menu looks. light: as the game's own Options. dark: the same on a dark screen. "
                                                  "color: the whole screen in the accent color. classic: the menu as it was before.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(LOOK_NAMES[look.look]));
        r = add(R_LOOK_COLOR, look.look == LOOK_CLASSIC ? K_INFO : K_CHOICE, W_NOW, "Accent color", "The color of the band at the top, the chosen row and the pictures.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(COLORS[look.color].name));
        r = add(R_LOOK_BACK, look.look == LOOK_CLASSIC ? K_INFO : K_CHOICE, W_NOW, "Background",
                "smash 4: the game's fighters going by, the accent color at the top and the bottom and a pale middle, as on that game's menu. "
                "fighters: only the fighters. plain: neither.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(look.back == BACK_SMASH4 ? "smash 4" : BACK_NAMES[look.back]));
        r = add(R_LOOK_OPACITY, K_CHOICE, W_NOW, "Background opacity",
                "How much of the game shows through behind this menu. 100%: none of it, only the menu. 0%: only the rows are drawn over the game.");
        snprintf(r->value, sizeof r->value, "%d%%", look.opacity);
        r = add(R_MENU_BG, K_CHOICE, W_NOW, "Menu background speed",
                "How fast the moving art behind the game's menus goes. 100%: the console's own speed, at any frame rate. The menus themselves keep their "
                "speed, and fights are not touched.");
        snprintf(r->value, sizeof r->value, "%d%%", menu_bg_speed());
        r = add(R_MENU_TEXT, K_CHOICE, W_NOW, "Main menu's help text",
                "The black bar with the help text on the game's main menu. low: a thin bar at the bottom edge, clear of the Spirits and Online buttons. "
                "original: as the game has it.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(look.low_bar ? "low" : "original"));
        add(R_CSS_OPEN, K_ACTION, W_NONE, "Character select's icons", "Their size, order, colors and how far across a wide screen they go. On the character select itself its Arrange icons button opens this over the screen, to see each change there.");
        add(R_SSS_OPEN, K_ACTION, W_NONE, "Stage select's icons", "Their size, order, colors and how far across a wide screen they go. On the stage select itself its Arrange stages button opens this beside them, to see each change there.");
        break;
    case P_CSS:
        css_rows();
        break;
    case P_HUD:
        hud_rows();
        break;
    case P_NONAME: /* (drawn and gone round by gpu_menu_tags.h) */
        r = add(R_NONAME_BOX, K_INFO, W_NONE, "No Name's buttons", "");
        break;
    case P_EXP: /* (features still being tried: each is saved, and takes effect at the next start; docs/adr/0001) */
#ifdef _WIN32   /* (frame preview runs on run-ahead's savestates: Windows' only, hle_rb_core.c) */
        {   int kernel_rb_switch(void);   /* (frame preview's savestates are set up when the game starts: from none, a restart) */
            r = add(R_FRAME_PREVIEW, K_CHOICE, kernel_rb_switch() || display_frame_preview() ? W_NOW : W_RESTART, "Frame preview",
                    "Offline fights, with the game started offline: the pictures between game frames drawn by the game itself, run "
                    "ahead on a copy and thrown away - every pose the game's own, its timing untouched. Much more of the processor's "
                    "work. Never in online matches.");
            snprintf(r->value, sizeof r->value, "%s", display_frame_preview() ? "on" : "off");
            note_env(r, "SSBU_FRAME_PREVIEW");
        }
        r = add(R_ONLINE_HOLD_RATE, K_CHOICE, W_NOW, "Hold frame rate online",
                "Only turn this on if your computer is strong enough for it. With High frame rate online, a fight that can't "
                "hold your frame rate for 5 seconds normally steps down (240 to 120); on, it never does: your frame rate setting is "
                "kept even when your PC can't keep up with it.");
        snprintf(r->value, sizeof r->value, "%s", display_online_hold_rate() ? "on" : "off");
#endif
        r = add(R_UW_ONLINE, display_shape_locked() ? K_INFO : K_CHOICE, W_RESTART, "Ultrawide online",
                "Experimental. Keeps your aspect ratio in online matches instead of 16:9. A mistake in this feature changes "
                "the fight for you and your opponent, and can make the match go out of sync. Takes effect when the game starts again.");
        snprintf(r->value, sizeof r->value, "%s", on_off(display_uw_online_saved()));
        if (display_shape_locked())
            snprintf(r->note, sizeof r->note, "not on macOS yet");
#ifdef _WIN32
        add(R_OPEN_LOGS, K_ACTION, W_NONE, "Open log folder",
            "Opens the folder with the game's log, play.log, so you can send it to the developers. play.prev.log is the one "
            "from the time before. Rollback's desync reports are in the reports folder.");
#endif
        if (restart_pending)
            add(R_RESTART, K_ACTION, W_NONE, "Restart now", "Starts the game again, with the changes. A match in progress is lost.");
        break;
    case P_LOBBY:
        build_lobby(!same);
        if (was == R_NONE)
            break;
        for (int i = 0; i < nrows; i++)
            if (was_host ? IS_ROOM(rows[i].id) && ROOM_AT(rows[i].id)->host == was_host : rows[i].id == was)
            {
                sel[page] = i;
                break;
            }
        break;
    case P_GAME:
    {
        char lang[32] = "";
        r = add(R_UI_LANGUAGE, K_CHOICE, W_NOW, "Interface language",
                "The launcher and external menu share this language. The game language is set separately.");
        snprintf(r->value, sizeof r->value, "%s", ui_locale_match(ui_locale_preference, "auto") ? ui_text("System language") : ui_catalogs[ui_locale_pick(ui_locale_preference)].name);
        note_env(r, "SSBU_UI_LANGUAGE");
        r = add(R_LANGUAGE, K_CHOICE, W_RESTART, "Game language",
                "System language: the language Windows shows its menus in. Chinese, Japanese and Korean text needs your console's firmware fonts.");
        if (!settings_ini_get(display_ini_path(), NULL, "language", lang, sizeof lang) || !lang[0])
            snprintf(lang, sizeof lang, "auto");
        snprintf(r->value, sizeof r->value, "%s", _stricmp(lang, "auto") ? language_name(language_pick(lang)) : "System language");
        note_env(r, "SSBU_LANGUAGE");
        r = add(R_NEWS_TAB, K_CHOICE, W_NOW, "News tab",
                "The NEWS tab at the top left of the main menu. always: it stays there. once: it comes for news you have not seen, goes after a few seconds, and stays away "
                "until there is something new. off: never. The launcher's NEWS page has every post.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(news_tab_mode() == 0 ? "always" : news_tab_mode() == 1 ? "once" : "off"));
    }
        add(R_RESTART, K_ACTION, W_NONE, "Restart the game", "Starts the game again (for the settings with an amber square). A match in progress is lost.");
        add(R_QUIT, K_ACTION, W_NONE, "Quit the game", "Closes the game. A match in progress is lost.");
#ifdef __APPLE__
        static const char *const KEYS[][2] = {{"Esc / Home button", "this menu (or hold - and + for a second)"}, {"F1, Cmd+1", "frame rate on / off"}, {"F2, Cmd+2", "details"}, {"F3, Cmd+3", "screenshot (screenshots folder)"}, {"Option+Return", "full screen (or Ctrl+Cmd+F)"}};
#else
        static const char *const KEYS[][2] = {{"Esc / Home button", "this menu (or hold - and + for a second)"}, {"F1", "frame rate on / off"}, {"F2", "details"}, {"F3", "screenshot (screenshots folder)"}, {"F11, Alt+Enter", "full screen"}};
#endif
        for (u32 i = 0; i < sizeof KEYS / sizeof *KEYS; i++)
        {
            r = add(R_NONE, K_INFO, W_NONE, KEYS[i][0], "Keys that work while playing.");
            snprintf(r->value, sizeof r->value, "%s", KEYS[i][1]);
        }
        r = add(R_NONE, K_INFO, W_NONE, "Game version", "The game version this folder has (version.txt).");
        snprintf(r->value, sizeof r->value, "%s", version[0] ? version : "unknown (no version.txt)");
        r = add(R_NONE, K_INFO, W_NONE, "OpenSmash (recomp)", "The OpenSmash commit this folder's sources are at, and its date (tools/source_version.txt).");
        snprintf(r->value, sizeof r->value, "%s", source_version[0] ? source_version : "unknown");
        r = add(R_NONE, K_INFO, W_NONE, "Launcher", "The version of the OpenSmash launcher that started the game.");
        snprintf(r->value, sizeof r->value, "%s", launcher_version[0] ? launcher_version : "not started from the launcher");
        break;
    }
    static Row packed[MENU_ROWS];
    int n = 0, cur = sel[page];
    if (page == P_DISPLAY)
    { /* the rows in sections, each under a slim name (the page has 12 rows: they are easier to find in groups) */
        enum { H = 0 };
        static const struct { int id; const char *name; } ORDER[] = {
            {H, "Window"}, {R_WINDOW, 0}, {R_SIZE, 0},
            {H, "Picture"}, {R_SCALE, 0}, {R_ASPECT, 0}, {R_VIEW, 0}, {R_RENDERER, 0}, /* (#429: the renderer in sight, not behind the switch -
                                                                          * Direct3D 11 is the way out when Vulkan draws wrong on a card) */
            {H, "Smoothness"}, {R_PACING, 0}, {R_FRAMERATE, 0}, {R_MOTION, 0}, {R_MOTION_LEAD, 0}, {R_MOTION_FIGHTERS, 0}, {R_MOTION_REPLAY, 0}, {R_ONLINE_HIGH_FPS, 0},
            {H, "Frame rate display"}, {R_OVERLAY, 0}, {R_HUD_OPEN, 0},
            {H, "Mouse"}, {R_MOUSE_CURSOR, 0}, {R_MOUSE_LOCK, 0},
            {H, "Advanced"}, {R_ADVANCED, 0}, /* (the switch, and under it the rows it shows) */
            {R_CURSOR, 0}, {R_TIMER, 0}, {R_LATENCY, 0}, {R_RUNAHEAD, 0}, {R_GPU, 0}};
        static unsigned char used[MENU_ROWS];
        static int adv_loaded;
        if (!adv_loaded)
        {
            char sa[16] = "";
            adv_loaded = 1;
            show_advanced = settings_ini_get(display_ini_path(), NULL, "show_advanced", sa, sizeof sa) && atoi(sa) == 1;
        }
        memset(used, 0, sizeof used);
        int pending = -1; /* the section name not yet put down: it goes before the section's first row that exists */
        for (u32 k = 0; k < sizeof ORDER / sizeof *ORDER; k++)
        {
            if (ORDER[k].id == H)
            {
                pending = (int)k;
                continue;
            }
            int rare = ORDER[k].id == R_CURSOR || ORDER[k].id == R_TIMER || ORDER[k].id == R_LATENCY || ORDER[k].id == R_RUNAHEAD ||
                       ORDER[k].id == R_GPU; /* (the rows few people touch: behind the switch) */
            if (ORDER[k].id == R_ADVANCED && n < MENU_ROWS - 3)
            { /* the switch */
                if (pending >= 0)
                {
                    memset(&packed[n], 0, sizeof packed[n]);
                    packed[n].id = R_HEADER;
                    packed[n].kind = K_INFO;
                    snprintf(packed[n].label, sizeof packed[n].label, "%s", ui_text(ORDER[pending].name));
                    n++;
                    pending = -1;
                }
                Row *a = &packed[n++];
                memset(a, 0, sizeof *a);
                a->id = R_ADVANCED;
                a->kind = K_CHOICE;
                a->when = W_NONE;
                snprintf(a->label, sizeof a->label, "%s", ui_text("Show advanced settings"));
                a->help = ui_text("On: shows more rows under this one (Hide mouse cursor, Timer position, Frames queued ahead and Graphics card). Off: only the everyday ones.");
                snprintf(a->value, sizeof a->value, "%s", on_off(show_advanced));
                continue;
            }
            for (int i = 0; i < nrows && n < MENU_ROWS - 2 && (show_advanced || !rare); i++)
                if (!used[i] && rows[i].id == ORDER[k].id)
                {
                    used[i] = 1;
                    if (pending >= 0)
                    {
                        memset(&packed[n], 0, sizeof packed[n]);
                        packed[n].id = R_HEADER;
                        packed[n].kind = K_INFO;
                        snprintf(packed[n].label, sizeof packed[n].label, "%s", ui_text(ORDER[pending].name));
                        n++;
                        pending = -1;
                    }
                    packed[n++] = rows[i];
                    break;
                }
        }
        for (int i = 0; i < nrows && n < MENU_ROWS - 2; i++) /* (any row not in the list: at the end) */
            if (!used[i])
            {
                int rare = rows[i].id == R_CURSOR || rows[i].id == R_TIMER || rows[i].id == R_LATENCY || rows[i].id == R_RUNAHEAD ||
                           rows[i].id == R_GPU;
                if (show_advanced || !rare)
                    packed[n++] = rows[i];
            }
        memcpy(rows, packed, (size_t)n * sizeof *rows);
        nrows = n;
        if (same && was != R_NONE)
            for (int i = 0; i < nrows; i++)
                if (rows[i].id == was)
                {
                    sel[page] = i;
                    break;
                }
        return;
    }
    /* an empty row, with a line across it, wherever the rows that can be chosen meet those that cannot */
    for (int i = 0; i < nrows && n < MENU_ROWS; i++)
    {
        if (i > 0 && (rows[i].kind != K_INFO) != (rows[i - 1].kind != K_INFO) && n < MENU_ROWS - 2)
        {
            memset(&packed[n], 0, sizeof packed[n]);
            packed[n].id = R_SPACER;
            packed[n++].kind = K_INFO;
            if (i <= cur)
                sel[page]++;
        }
        packed[n++] = rows[i];
    }
    memcpy(rows, packed, (size_t)n * sizeof *rows);
    nrows = n;
}

static int selectable(const Row *r) { return r->kind != K_INFO; }

/* UTF-8 text (the game's initial text can be any): its characters. */
static size_t utf8_chars(const char *s)
{
    size_t n = 0;
    for (; *s; s++)
        n += ((unsigned char)*s & 0xC0) != 0x80;
    return n;
}

/* ---- changing a row ----------------------------------------------------------------------- */
static int cycle(int v, int n, int dir) { return ((v + dir) % n + n) % n; }

static void start_edit(int id)
{
    editing = id;
    grid_r = grid_c = 0;
    if (typed(id))
    {
        snprintf(edit_buf, sizeof edit_buf, "%d", typed_get(id));
        edit_all = 1;
        return;
    }
    const char *v = id == R_NET_CODE ? (net.mode == NET_HOST ? net.host_room : net.code) : id == R_NET_SERVER ? net.custom
                       : id == R_PROF_NAME                    ? sel_prof_name(sel_prof_now())
                                                                     : net.name;
    snprintf(edit_buf, sizeof edit_buf, "%s", v);
}

static void finish_edit(void)
{
    if (typed(editing))
    { /* (nothing typed: as it was) */
        int id = editing;
        editing = 0;
        if (edit_buf[0])
            typed_set(id, atoi(edit_buf));
        return;
    }
    if (editing == R_OSK)
    { /* the game's text box: as typed */
        if ((int)utf8_chars(edit_buf) < osk_min)
        {
            char t[80];
            snprintf(t, sizeof t, "At least %d characters", osk_min);
            menu_toast(t);
            return;
        }
        snprintf(osk_text, sizeof osk_text, "%s", edit_buf);
        editing = 0;
        InterlockedExchange(&osk_state, 3);
        close_menu();
        return;
    }
    char *s = edit_buf;
    while (*s == ' ')
        s++;
    size_t n = strlen(s);
    while (n && s[n - 1] == ' ')
        s[--n] = 0;
    if (editing == R_PROF_NAME)
    {
        if (*s)
            prof_named(s);
    }
    else if (editing == R_NET_NAME)
    {
        if (*s)
        {
            snprintf(net.name, sizeof net.name, "%.32s", s);
            settings_line_write(config_path(CONFIG_ONLINE_NAME), net.name);
            changed(W_RESTART);
        }
    }
    else if (!strchr(s, ' '))
    {
        if (editing == R_NET_CODE && net.mode == NET_HOST)
            snprintf(net.host_room, sizeof net.host_room, "%s", s);
        else if (editing == R_NET_CODE)
            snprintf(net.code, sizeof net.code, "%s", s);
        else if (editing == R_NET_SERVER && *s)
            snprintf(net.custom, sizeof net.custom, "%s", s);
        net_save_server();
        changed(W_RESTART);
    }
    else
        menu_toast("No spaces in a lobby code or a server's address");
    editing = 0;
}

/* One step of a number, faster while it is held: the steps come 80 ms apart then. */
static int typed_step(int id, int dir)
{
    static ULONGLONG last;
    static int run, was, was_dir;
    ULONGLONG t = GetTickCount64();
    run = t - last < 160 && was == id && was_dir == dir ? run + 1 : 0;
    last = t;
    was = id;
    was_dir = dir;
    int by = run > 24 ? 10 : run > 8 ? 5 : 1, v = typed_get(id);
    v = by == 1 ? v + dir : dir > 0 ? (v / by + 1) * by : ((v + by - 1) / by - 1) * by;
    return v < typed_least(id) ? typed_least(id) : v > typed_most(id) ? typed_most(id) : v;
}
static int typed_get(int id)
{
    return id == R_FRAMERATE ? display_frame_rate() : id == R_VOLUME ? audio_master_volume() : game_audio_get(GAME_AUDIO_MUSIC + id - R_SND_MUSIC);
}
static void typed_set(int id, int v)
{
    char t[16];
    v = v < typed_least(id) ? typed_least(id) : v > typed_most(id) ? typed_most(id) : v;
    if (v == typed_get(id))
        return;
    snprintf(t, sizeof t, "%d", v);
    if (id == R_FRAMERATE)
    { /* (at once: the vsync thread takes it at its next refresh) */
        display_set_frame_rate(v);
        set_display("frame_rate", t);
    }
    else if (id == R_VOLUME)
    {
        audio_set_master_volume(v);
        set_display("volume", t);
    }
    else
        game_audio_set(GAME_AUDIO_MUSIC + id - R_SND_MUSIC, v);
    changed(W_NOW);
}

static void change(const Row *row, int dir)
{
    if (row->id == R_PICK_CYCLE && picks_ncycle > 0)
    {
        picks_cycle_at = (picks_cycle_at + (dir > 0 ? 1 : picks_ncycle - 1)) % picks_ncycle;
        return;
    }
    if (row->id >= R_PICK_FIRST && row->id < R_PICK_FIRST + picks_n)
    {
        int k = row->id - R_PICK_FIRST, n_on = 0;
        for (int i = 0; i < picks_n; i++)
            n_on += picks_on[i] != 0;
        if (!picks_on[k] && picks_max > 0 && n_on >= picks_max)
        {
            char t[120];
            snprintf(t, sizeof t, ui_text("At most %d modes: switch one off first"), picks_max);
            menu_toast(t);
            return;
        }
        picks_on[k] = !picks_on[k];
        return;
    }
    if (typed(row->id))
    {
        typed_set(row->id, typed_step(row->id, dir));
        return;
    }
    if (row->id == R_SND_EQ)
    { /* (it stops at the ends, as the game's) */
        int q = game_audio_get(GAME_AUDIO_EQ) + dir;
        game_audio_set(GAME_AUDIO_EQ, q < 0 ? 0 : q > 2 ? 2 : q);
        return;
    }
    if (row->id >= R_HUD_SHOW && row->id <= R_NEWS_TAB)
    {
        hud_change(row->id, dir);
        return;
    }
    if (row->id >= R_CSS_MODE && row->id <= R_CSS_CANCEL)
    {
        css_change(row->id, dir);
        return;
    }
    if (row->id == R_MOD_CODE || (row->id >= R_MOD_FIRST && row->id < R_MOD_FIRST + nmenu_mods))
    {
        (void)dir;
        mod_flip(row);
        return;
    }
    DisplaySettings ds;
    display_settings(&ds);
    PadInfo *pad = pad_slot >= 0 && pads[pad_slot].connected ? &pads[pad_slot] : NULL;
    char v[64];
    switch (row->id)
    {
    case R_WINDOW:
    {
        int m = cycle(ds.mode, 3, dir);
        display_set_mode(m);
        set_display("window", m == DISPLAY_BORDERLESS ? "borderless" : m == DISPLAY_FULLSCREEN ? "fullscreen"
                                                                                               : "windowed");
        break;
    }
    case R_PACING:
    {
        Pacing p = (Pacing)cycle(ds.pacing, 3, dir);
        display_set_pacing(p);
        set_display("pacing", p == PACING_VRR ? "vrr" : p == PACING_DISPLAY ? "display"
                                                                            : "clock");
        break;
    }
    case R_MOTION_REPLAY:
    {   int on = cycle(display_motion_replay(), 2, dir);   /* (at once: ipc_vi.c's vsync thread takes it at its next refresh) */
        display_set_motion_replay(on);
        set_display("motion_replay", on ? "on" : "off");
        break;
    }
    case R_FRAME_PREVIEW:
    {   int on = cycle(display_frame_preview(), 2, dir);
        display_set_frame_preview(on);
        set_display("frame_preview", on ? "on" : "off");
        break;
    }
    case R_MOTION_LEAD:
    {   static const char *const LEADS[3] = {"off", "on", "more"};   /* (at once: gpu_motion.c asks at every buffer) */
        int v = cycle(display_motion_lead(), 3, dir);
        display_set_motion_lead(v);
        set_display("motion_lead", LEADS[v]);
        break;
    }
    case R_MOTION_FIGHTERS:
    {   int on = cycle(display_motion_fighters(), 2, dir);   /* (at once: gpu_motion.c asks at every buffer) */
        display_set_motion_fighters(on);
        set_display("motion_fighters", on ? "on" : "off");
        break;
    }
    case R_ONLINE_HOLD_RATE:
    {   int on = cycle(display_online_hold_rate(), 2, dir);   /* (at once: hle_frame_rate.c asks at each step-down) */
        display_set_online_hold_rate(on);
        set_display("online_hold_rate", on ? "on" : "off");
        break;
    }
    case R_ONLINE_ONLY_TWO:
    {   int on = cycle(display_online_only_two(), 2, dir);   /* (at once: hle_online_delay.c asks as a match starts) */
        display_set_online_only_two(on);
        set_display("online_1v1_only", on ? "on" : "off");
        break;
    }
    case R_ONLINE_STAGES:   /* (at once: hle_online_stages.c asks at each draw) */
        sel_online_keep(cycle(sel_online_mode(), SEL_ONLINE_MODES, dir));
        break;
    case R_ONLINE_OMEGA_FD:
    {   int on = cycle(display_online_omega_fd(), 2, dir);   /* (at once: hle_online_stages.c asks at each draw) */
        display_set_online_omega_fd(on);
        set_display("online_omega_fd", on ? "on" : "off");
        break;
    }
    case R_ONLINE_HIGH_FPS:
    {   int on = cycle(display_online_high_fps(), 2, dir);
        display_set_online_high_fps(on);
        set_display("online_high_fps", on ? "on" : "off");
        break;
    }
    case R_MOTION:
    { /* off, interpolate, extrapolate, real: at once (gpu_motion.c takes it at the next picture) */
        static const char *const MODES[4] = {"off", "interpolate", "extrapolate", "real"};
        int mo = cycle(display_motion(), 4, dir);
        display_set_motion(mo);
        set_display("motion", MODES[mo]);
        break;
    }
    case R_LATENCY:
        snprintf(v, sizeof v, "%d", cycle(ds.latency - 1, 3, dir) + 1);
        display_set_latency(atoi(v));
        set_display("latency", v);
        break;
    case R_RUNAHEAD: /* off, 1, 2 (3 only by hand: display.ini or SSBU_RUNAHEAD) */
        snprintf(v, sizeof v, "%d", cycle(display_runahead() > 2 ? 2 : display_runahead(), 3, dir));
        display_set_runahead(atoi(v));
        set_display("runahead", v);
        break;
    case R_UI_LANGUAGE:
    {
        int i = ui_locale_match(ui_locale_preference, "auto") ? 0 : ui_locale_pick(ui_locale_preference) + 1;
        i = cycle(i, (int)UI_CATALOG_COUNT + 1, dir);
        const char *code = i ? ui_catalogs[i - 1].code : "auto";
        if (settings_ini_set(display_ini_path(), NULL, "ui_language", code)) ui_locale_select(code);
        else menu_toast(ui_text("Could not save interface language"));
        break;
    }
    case R_LANGUAGE:
    { /* auto, then the game's codes */
        char lang[32] = "";
        int i = -1;
        if (settings_ini_get(display_ini_path(), NULL, "language", lang, sizeof lang) && lang[0] && _stricmp(lang, "auto"))
            for (int k = 0; k < LANGUAGE_COUNT; k++)
                if (!strcmp(language_pick(lang), LANGUAGE_CODES[k]))
                    i = k;
        i = cycle(i + 1, LANGUAGE_COUNT + 1, dir) - 1;
        set_display("language", i < 0 ? "auto" : LANGUAGE_CODES[i]);
        break;
    }
    case R_ADVANCED:
        show_advanced = !show_advanced;
        set_display("show_advanced", show_advanced ? "1" : "0"); /* (remembered) */
        break;
    case R_CURSOR:
        display_set_hide_cursor(!ds.hide_cursor);
        set_display("hide_cursor", ds.hide_cursor ? "0" : "1");
        break;
    case R_MOUSE_CURSOR: {
        int on = !display_mouse_cursor();
        display_set_mouse_cursor(on);
        set_display("mouse_cursor", on ? "1" : "0");
        break;
    }
    case R_MOUSE_LOCK: {
        int on = !display_mouse_lock();
        display_set_mouse_lock(on);
        set_display("mouse_lock", on ? "1" : "0");
        break;
    }
    case R_OVERLAY:
    {   /* off, the frame rate, with its details: as the launcher's row has them */
        int level = overlay_on && *overlay_on ? (overlay_details && *overlay_details ? 2 : 1) : 0;
        level = cycle(level, overlay_details ? 3 : 2, dir);
        if (overlay_on)
            *overlay_on = level != 0;
        if (overlay_details)
            *overlay_details = level == 2;
        set_display("overlay", level == 2 ? "2" : level ? "1" : "0");
        break;
    }
    case R_SIZE:
#ifndef __APPLE__
    { /* the height, among those that fit the monitor at the picture's shape; the width follows the shape */
        static const int HEIGHTS[] = {720, 900, 1080, 1440, 2160};
        int fit[5], n = 0, i = -1;
        for (int k = 0; k < 5; k++)
            if (display_window_height_fits(HEIGHTS[k]) || k == 0)
                fit[n++] = HEIGHTS[k];
        for (int k = 0; k < n; k++)
            if (fit[k] == ds.height)
                i = k;
        if (i >= 0)
            i = cycle(i, n, dir);
        else
        { /* (a size typed by hand: the next one up or down) */
            i = 0;
            while (i < n && fit[i] < ds.height)
                i++;
            i = cycle(dir < 0 ? i - 1 : i, n, 0);
        }
        display_set_window_height(fit[i]);
        snprintf(v, sizeof v, "%d", (int)((float)fit[i] * display_aspect() + 0.5f));
        set_display("width", v);
        snprintf(v, sizeof v, "%d", fit[i]);
        set_display("height", v);
        break;
    }
#else
    {
        int n = sizeof SIZES / sizeof *SIZES, i = -1;
        for (int k = 0; k < n; k++)
            if (SIZES[k][0] == ds.width && SIZES[k][1] == ds.height)
                i = k;
        if (i >= 0)
            i = cycle(i, n, dir);
        else
        { /* (a size typed by hand: the next one up or down) */
            i = 0;
            while (i < n && SIZES[i][0] * SIZES[i][1] < ds.width * ds.height)
                i++;
            i = cycle(dir < 0 ? i - 1 : i, n, 0);
        }
        snprintf(v, sizeof v, "%d", SIZES[i][0]);
        set_display("width", v);
        snprintf(v, sizeof v, "%d", SIZES[i][1]);
        set_display("height", v);
        break;
    }
#endif
    case R_SCALE:
    {
        static const char *const SCALES[] = {"1", "auto", "1.5", "2", "3"};
        static const float VALUES[] = {1, 0, 1.5f, 2, 3};
        int n = sizeof SCALES / sizeof *SCALES, i = -1;
        for (int k = 0; k < n; k++)
            if (VALUES[k] == ds.render_scale)
                i = k;
        i = i < 0 ? (dir > 0 ? 0 : n - 1) : cycle(i, n, dir);
        set_display("render_scale", SCALES[i]);
        display_set_render_scale(VALUES[i]); /* (Direct3D 11 and Vulkan take it at their next present; Metal at the next start) */
        break;
    }
    case R_ASPECT:
    {
        static const char *const SHAPES[] = {"16:9", "auto", "21:9", "32:9", "window"};   /* (21:9 covers 43:18 and 64:27: display_aspect) */
        int n = sizeof SHAPES / sizeof *SHAPES, i = -1;
        for (int k = 0; k < n; k++)
            if (!_stricmp(SHAPES[k], display_aspect_setting()))
                i = k;
        i = i < 0 ? (dir > 0 ? 0 : n - 1) : cycle(i, n, dir);
        set_display("aspect", SHAPES[i]);
        display_set_aspect(SHAPES[i]);   /* (taken at the next frame) */
        break;
    }
    case R_UW_ONLINE:
    {
        int on = !display_uw_online_saved();
        display_set_uw_online(on);
        set_display("experimental_ultrawide_online", on ? "1" : "0");
        break;
    }
    case R_LOOK:
        look.look = cycle(look.look, LOOKS, dir);
        set_display("menu_look", LOOK_NAMES[look.look]);
        break;
    case R_LOOK_COLOR:
        look.color = cycle(look.color, NCOLORS, dir);
        set_display("menu_color", COLORS[look.color].name);
        break;
    case R_LOOK_BACK:
        look.back = cycle(look.back, BACKS, dir);
        set_display("menu_backdrop", BACK_NAMES[look.back]);
        break;
    case R_LOOK_OPACITY:
    { /* (in fives, stopping at the ends) */
        char v[8];
        int to = (dir > 0 ? look.opacity / 5 + 1 : (look.opacity + 4) / 5 - 1) * 5;
        look.opacity = to < 0 ? 0 : to > 100 ? 100 : to;
        snprintf(v, sizeof v, "%d", look.opacity);
        set_display("menu_opacity", v);
        break;
    }
    case R_MENU_BG:
    { /* (in fives, stopping at the ends) */
        char v[8];
        menu_bg_speed_set((dir > 0 ? menu_bg_speed() / 5 + 1 : (menu_bg_speed() + 4) / 5 - 1) * 5);
        snprintf(v, sizeof v, "%d", menu_bg_speed());
        set_display("menu_background_speed", v);
        break;
    }
    case R_MENU_TEXT:
        look.low_bar = !look.low_bar;
        set_display("main_menu_text", look.low_bar ? "low" : "game");
        break;
    case R_TIMER:
    {
        static const char *const TIMERS[] = {"right", "center", "left", "hidden"};
        int i = cycle(display_timer(), 4, dir);
        set_display("timer", TIMERS[i]);
        display_set_timer(i);
        break;
    }
    case R_VIEW:
    {
        static const char *const VIEWS[] = {"wide", "zoomed", "hybrid"};
        int i = cycle(display_view(), 3, dir);
        set_display("view", VIEWS[i]);
        display_set_view(i);
        break;
    }
    case R_RENDERER:
    { /* the system's own (auto), then vulkan; on Windows and Linux direct3d11 too */
#ifndef __APPLE__
        static const int ORDER[] = {RENDERER_DEFAULT, RENDERER_D3D11, RENDERER_VULKAN};
        int at = ds.renderer == RENDERER_D3D11 ? 1 : ds.renderer == RENDERER_VULKAN ? 2 : 0;
        int next = ORDER[cycle(at, 3, dir)];
#else
        int next = cycle(ds.renderer == RENDERER_VULKAN, 2, dir) ? RENDERER_VULKAN : RENDERER_DEFAULT;
#endif
        set_display("renderer", renderer_name(next));
        set_display("renderer_menu", renderer_name(next)); /* (#429: kept over an older launcher's renderer = d3d11: gpu_display.c) */
        display_set_renderer(next); /* (shown now; the renderer is chosen at the next start) */
        break;
    }
#ifdef _WIN32
    case R_GPU:
    {
        int i = -1; /* auto, then the cards */
        for (int k = 0; k < ngpus; k++)
            if (!_stricmp(ds.gpu, gpus[k]))
                i = k;
        if (i < 0 && _stricmp(ds.gpu, "auto"))
            i = ngpus; /* (something typed by hand: next is auto) */
        i = cycle(i + 1, ngpus + 1, dir) - 1;
        set_display("gpu", i < 0 ? "auto" : gpus[i]);
        display_set_gpu(i < 0 ? "auto" : gpus[i]); /* (shown now; the card is picked at the next start) */
        break;
    }
#endif
    case R_PAD_LAYOUT:
        if (pad)
            set_pad(pad, "layout", pad->layout ? "positional" : "labels");
        break;
    case R_PAD_DEADZONE:
        if (pad)
        {
            snprintf(v, sizeof v, "%d", cycle(pad->deadzone / 5, 11, dir) * 5);
            set_pad(pad, "deadzone", v);
        }
        break;
    case R_PAD_RUMBLE:
        if (pad)
        {
            snprintf(v, sizeof v, "%d", cycle(pad->rumble / 10, 11, dir) * 10);
            set_pad(pad, "rumble", v);
        }
        break;
    case R_PAD_TRIGGER:
        if (pad)
        {
            int opt[20], n = 0, at = -1, def = trigger_default(pad); /* 5, 10 ... 95, and the default among them */
            for (int t = 5; t <= 95; t += 5)
            {
                if (t == 25 && def != 25)
                    continue; /* (a GameCube controller's file value 25 is read as no choice, 31) */
                if (def < t && def > t - 5)
                    opt[n++] = def;
                opt[n++] = t;
            }
            for (int k = 0; k < n; k++)
                if (opt[k] == pad->trigger)
                    at = k;
            if (at < 0) /* (a value typed by hand: the next one up or down) */
                for (int k = 0; k < n; k++)
                    if (opt[k] < pad->trigger)
                        at = dir > 0 ? k : k + 1;
            if (at < 0)
                at = dir > 0 ? n - 1 : 0;
            snprintf(v, sizeof v, "%d", opt[cycle(at, n, dir)]);
            set_pad(pad, "trigger_threshold", v);
        }
        break;
    case R_PAD_STICKTAUNT:
        if (pad)
            set_pad(pad, "stick_taunts", pad->stick_taunts ? "off" : "on");
        break;
    case R_PAD_DPAD:
        if (pad)
            set_pad(pad, "dpad_moves", pad->dpad_moves ? "off" : "on");
        break;
    case R_KEYBOARD:
        snprintf(v, sizeof v, "%d", cycle(pad_keyboard_slot() + 1, PAD_SLOTS + 1, dir));
        settings_ini_set(pad_ini_path(), "general", "keyboard_player", v);
        pad_reload();
        break;
    case R_KB_MOVE:
        settings_ini_set(pad_ini_path(), "keyboard", "movement", pad_movement_name(cycle(pad_keyboard_movement(), PAD_MOVES, dir)));
        pad_reload();
        break;
    case R_BACKGROUND:
        settings_ini_set(pad_ini_path(), "general", "background", pad_background() ? "0" : "1");
        pad_reload();
        break;
    case R_RUMBLE:
        settings_ini_set(pad_ini_path(), "general", "rumble", pad_rumble_on() ? "0" : "1");
        pad_reload();
        break;
    case R_GC_SWITCH:
        settings_ini_set(pad_ini_path(), "general", "gc_switch", pad_gc_switch() ? "0" : "1");
        pad_reload();
        break;
    case R_NET_MODE:
        net.mode = cycle(net.mode, NET_MODE_COUNT, dir);
        net_save_server();
        break;
    case R_NET_REGION: /* Auto, then each region */
    {
        int v = net_region_setting(NULL) + 1; /* (0 auto, 1.. the regions) */
        net_region_save(cycle(v, NET_REGION_COUNT + 1, dir) - 1);
        break;
    }
    case R_NET_DIRECT:
        net.direct = !net.direct;
        settings_line_write(config_path(CONFIG_ONLINE_DIRECT), net.direct ? "on" : "off");
        break;
    case R_NET_DELAY: /* Auto, 0 .. 25, round */
    {
        int d = online_delay_setting() + dir;
        if (d < -1)
            d = 25;
        if (d > 25)
            d = -1;
        char v[8];
        snprintf(v, sizeof v, "%d", d);
        settings_line_write(config_path(CONFIG_ONLINE_DELAY), d < 0 ? "auto" : v);
        break;
    }
    case R_NET_ROLLBACK:
        net.rollback = !net.rollback;
        settings_line_write(config_path(CONFIG_ONLINE_ROLLBACK), net.rollback ? "on" : "off");
        break;
    case R_NET_PROTOCOL:
        net.protocol = net.protocol == NET_PROTOCOL_V3 ? NET_PROTOCOL : NET_PROTOCOL_V3;
        settings_line_write(config_path(CONFIG_ONLINE_PROTOCOL), net.protocol == NET_PROTOCOL_V3 ? "3" : "2");
        break;
    default:
        return;
    }
    changed(row->when);
}

/* (one pad of two with the same GUID: "none", or it would take the other's) */
static void cal_reset(const PadInfo *pad)
{
    char section[128];
    int unit = !strncmp(pad->cal_section, "serial:", 7) || !strncmp(pad->cal_section, "path:", 5);
    snprintf(section, sizeof section, "device %s", pad->cal_section);
    for (int k = 0; k < 2 && pad->usb_port < 0 && pad->calibrated; k++)
        settings_ini_set(pad_ini_path(), section, CAL_KEYS[k], unit ? "none" : NULL);
}

/* The Controllers pages' resets, run after the player has said yes (the question: the confirm box). */
static void do_reset(int what)
{
    /* (each stick's dead zone and range, as the launcher's Controls page saves them) */
    static const char *const STICK_KEYS[] = {"deadzone", "deadzone_right", "outer_zone", "outer_zone_right", "stick_taunts"};
    PadInfo *pad = pad_slot >= 0 && pads[pad_slot].connected ? &pads[pad_slot] : NULL;
    char section[128] = "";
    if (pad)
        pad_section(pad, section, sizeof section);
    const char *done = "";
    switch (what)
    {
    case R_KEYS_RESET:
        for (int i = 0; i < pad_key_count(); i++)
            settings_ini_set(pad_ini_path(), pad_key_section(), pad_key_label(i), NULL);
        done = "Keyboard keys reset to defaults";
        break;
    case R_REMAP_RESET:
        if (!pad)
            return;
        for (int b = 0; b < 16; b++)
            settings_ini_set(pad_ini_path(), section, pad_button_name(b), NULL);
        done = "Buttons reset to defaults";
        break;
    case R_STICKS_RESET:
        if (!pad)
            return;
        for (u32 i = 0; i < sizeof STICK_KEYS / sizeof *STICK_KEYS; i++)
            settings_ini_set(pad_ini_path(), section, STICK_KEYS[i], NULL);
        cal_reset(pad);
        if (pad->usb_port >= 0)
            settings_ini_set(pad_ini_path(), "general", "gc_switch", NULL);
        done = "Sticks reset to defaults";
        break;
    case R_RUMBLE_RESET:
        if (pad)
            settings_ini_set(pad_ini_path(), section, "rumble", NULL);
        settings_ini_set(pad_ini_path(), "general", "rumble", NULL);
        done = "Rumble reset to defaults";
        break;
    case R_PAD_RESET:
    {
        if (!pad)
            return;
        static const char *const KEYS[] = {"layout", "rumble", "trigger_threshold", "dpad_moves"};
        for (u32 i = 0; i < sizeof KEYS / sizeof *KEYS; i++)
            settings_ini_set(pad_ini_path(), section, KEYS[i], NULL);
        for (u32 i = 0; i < sizeof STICK_KEYS / sizeof *STICK_KEYS; i++)
            settings_ini_set(pad_ini_path(), section, STICK_KEYS[i], NULL);
        for (int b = 0; b < 16; b++)
            settings_ini_set(pad_ini_path(), section, pad_button_name(b), NULL);
        cal_reset(pad);
        done = "Controller reset to defaults";
        break;
    }
    default:
        return;
    }
    pad_reload();
    menu_toast(done);
}

static void action(const Row *row)
{
    if (row->id == R_PICK_PLAY)
    {
        if (picks_state == 2)
            InterlockedExchange(&picks_state, 3);
        close_menu();
        return;
    }
    if (row->id == R_NONAME)
    {
        if (tagc_open_noname())
            page = P_NONAME;
        else
            menu_toast(ui_text(net_match_now() ? "Not during an online match." : "The game has not loaded its names yet: try again in a moment."));
        return;
    }
    if (row->id == R_CSS_OPEN || row->id == R_SSS_OPEN)
    {
        css_drop(); /* (the other's, left open: undone) */
        sel_scr = row->id == R_SSS_OPEN;
        css_open();
        return;
    }
    if (row->id >= R_HUD_OPEN && row->id <= R_NEWS_TAB)
    {
        hud_change(row->id, 1);
        return;
    }
    if (row->id >= R_PROF_FIRST && row->id <= R_PROF_BACK)
    {
        prof_action(row->id);
        return;
    }
    if (row->id >= R_CSS_PROFS && row->id <= R_CSS_CANCEL)
    {
        css_change(row->id, 1);
        return;
    }
    PadInfo *pad = pad_slot >= 0 && pads[pad_slot].connected ? &pads[pad_slot] : NULL;
    switch (row->kind)
    {
    case K_CHOICE:
        if (typed(row->id))
            start_edit(row->id);
        else
            change(row, 1);
        return;
    case K_TEXT:
        start_edit(row->id);
        return;
    }
    if (IS_KEY(row->id))
    {
        capture_key = row->id - R_KEY_FIRST;
        capture_key_held = 1; /* (Enter, or whatever chose the row, goes first) */
        capture_until = GetTickCount64() + 6000;
        return;
    }
    if (row->id >= R_PADSEL_FIRST && row->id < R_PADSEL_FIRST + PAD_SLOTS)
    { /* a controller's row: set that one up */
        int s = row->id - R_PADSEL_FIRST;
        if (pads[s].connected)
        {
            pad_slot = s;
            page = P_CUSTOM;
            sel[P_CUSTOM] = 0;
            top[P_CUSTOM] = 0;
        }
        return;
    }
    if (IS_REMAP(row->id) && pad)
    {
        capture_button = row->id - R_REMAP_FIRST;
        capture_held = ~0u; /* (whatever is held now must go first) */
        capture_until = GetTickCount64() + 6000;
        return;
    }
    if (IS_ROOM(row->id))
    { /* a room: put it first in the game's own Rooms List, where it is joined */
        const NetRoom *x = ROOM_AT(row->id);
        const char *host = x->name[0] ? x->name : "(no name)";
        char t[480];
        if (x->mine)
            snprintf(t, sizeof t, ui_text("This is your own room"));
        else if (!x->joinable)
            snprintf(t, sizeof t, ui_text("Can't join %.32s's room: %s"), host, room_short(x));
        else if (!x->open)
            snprintf(t, sizeof t, ui_text("%.32s's room is full or closed for now"), host);
        else
        {
            net_rooms_pick(x->host);
            snprintf(t, sizeof t, ui_text("%.32s's room comes first now: close this menu, then Local Wireless > Rooms List"), host);
            changed(W_NONE);
        }
        menu_toast(t);
        return;
    }
    switch (row->id)
    {
    case R_MATCH_FIND:
        if (menu_too_old())
            break;
        if (match.state == NET_MATCH_ASKING || match.state == NET_MATCH_SEARCHING)
            menu_toast("Searching already");
        else if (match.state == NET_MATCH_MATCHED)
        {
            char t[480];
            snprintf(t, sizeof t, match.role == NET_MATCH_HOST ? "You host: Local Wireless > Create a Room (%.32s joins it)" : "%.32s hosts: their room comes first in Local Wireless > Rooms List", who(match.peer_name));
            menu_toast(t);
        }
        else
        {
            net_match_find();
            match_started = GetTickCount64();
            match_followed = 1;
            match_said = NET_MATCH_ASKING;
            match_said_open = 0;
        }
        break;
#ifdef _WIN32
    case R_ONLINE_LEAVE:
        leave_online("the Online page");
        break;
#endif
    case R_MATCH_CANCEL:
        menu_toast(match.state == NET_MATCH_MATCHED ? "You left the match" : "Search stopped");
        net_match_cancel();
        break;
    case R_ROOMS:
        if (!menu_too_old())
            net_rooms_ask();
        break;
    case R_NET_COPY_CODE:
        copy_room_code();
        break;
    case R_ROOMS_PREV:
        room_view = room_view > ROOM_PAGE ? room_view - ROOM_PAGE : 0;
        changed(W_NONE);
        break;
    case R_ROOMS_NEXT:
        if (room_view + ROOM_PAGE < nlobby_rooms)
            room_view += ROOM_PAGE;
        changed(W_NONE);
        break;
    case R_ROOMS_GAME_PAGE:
        net_rooms_page((net_rooms_page_get() + 1) % game_pages);
        changed(W_NONE);
        break;
    case R_LAN_ROOMS:
    {
        int ours = 0, lan = net_lan(&ours, NULL);
        if (lan == NET_LAN_ANNOUNCING)
            menu_toast("Your room is announced on this network");
        else if (lan == NET_LAN_QUIET)
            menu_toast("Not announced: Direct connections are off (Online page)");
        else if (lan == NET_LAN_FOUND && net_local_ip())
            menu_toast("In a room on this network: Local Wireless > Rooms List");
        else if (ours)
            menu_toast("Joining the room on this network...");
        else
            menu_toast("Still looking: a room shows here once a game on this network hosts one");
        break;
    }
    case R_PAD_REMAP:
        if (pad)
        {
            page = P_REMAP;
            sel[P_REMAP] = 1;
            top[P_REMAP] = 0;
        }
        break;
    case R_PAD_STICKS:
        if (pad)
        {
            page = P_STICKS;
            sel[P_STICKS] = 0;
            top[P_STICKS] = 0;
        }
        break;
    case R_PAD_RUMBLEPAGE:
        if (pad)
        {
            page = P_RUMBLE;
            sel[P_RUMBLE] = 0;
            top[P_RUMBLE] = 0;
        }
        break;
    case R_PAD_INPUTS:
        if (pad)
        {
            page = P_INPUTS;
            sel[P_INPUTS] = 0;
            top[P_INPUTS] = 0;
        }
        break;
    case R_PAD_RECAL:
        if (pad && pad->usb_port >= 0)
        {
            padusb_recalibrate(pad->usb_port);
            pad_reset_axes((u32)pad->slot);
            menu_toast("Recalibrating: keep the sticks and triggers still for a moment");
        }
        break;
    case R_PAD_CAL:
        if (pad && pad->slot >= 0)
        {
            cal_open = pad->slot + 1;
            pad_cal_start((u32)pad->slot);
        }
        break;
    case R_REMAP_BACK:
    case R_STICKS_BACK:
    case R_RUMBLE_BACK:
        page = P_CUSTOM;
        break;
    case R_INPUTS_BACK:
        page = P_CUSTOM;
        break;
    case R_ASSIGN_WAIT:
        break;
    case R_ASSIGN_BACK:
        page = P_PADS;
        break;
    case R_ASSIGN:
        assign_n = 1;
        assign_dirty = 0;
        assign_wait = 1; /* (an A held now is not a claim) */
        page = P_ASSIGN;
        sel[P_ASSIGN] = 1; /* the prompt row */
        top[P_ASSIGN] = 0;
        break;
    case R_KEYS_BACK:
    case R_CTRLS_BACK:
        page = P_PADS;
        break;
    case R_CUSTOM_BACK:
        page = P_CTRLS;
        break;
    case R_CTRLS:
        page = P_CTRLS;
        sel[P_CTRLS] = 1; /* the first controller */
        top[P_CTRLS] = 0;
        break;
    case R_KEYS:
        page = P_KEYS;
        sel[P_KEYS] = 1;
        top[P_KEYS] = 0;
        break;
    case R_KEYS_RESET:
    case R_REMAP_RESET:
    case R_STICKS_RESET:
    case R_RUMBLE_RESET:
    case R_PAD_RESET:
        confirm = row->id; /* (asks first: do_reset runs on a yes) */
        break;
    case R_PAD_TEST:
        if (pad && pad->slot >= 0)
        {
            pad_rumble((u32)pad->slot, 1, 0.8f);
            pad_rumble((u32)pad->slot, 2, 0.8f);
            rumble_slot = pad->slot;
            rumble_stop = GetTickCount64() + 500;
        }
        break;
    case R_PADS_FILE:
    {
#ifdef _WIN32
        char cmd[MAX_PATH + 32];
        snprintf(cmd, sizeof cmd, "notepad.exe \"%s\"", pad_ini_path());
        STARTUPINFOA si = {sizeof si};
        PROCESS_INFORMATION pi;
        if (CreateProcessA(NULL, cmd, NULL, NULL, FALSE, 0, NULL, NULL, &si, &pi))
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
#else
        char cmd[MAX_PATH + 64];
#ifdef __APPLE__
        snprintf(cmd, sizeof cmd, "open -t '%s' >/dev/null 2>&1 &", pad_ini_path()); /* (the default text editor) */
#else
        snprintf(cmd, sizeof cmd, "xdg-open '%s' >/dev/null 2>&1 &", pad_ini_path());
#endif
        if (system(cmd))
        {
        }
#endif
        menu_toast("controllers.ini opened in another window (changes there count at the next start)");
        break;
    }
    case R_RESTART:
    case R_QUIT:
        confirm = row->id;
        break;
#ifdef _WIN32
    case R_OPEN_LOGS:
    { /* Explorer on build\ with play.log selected (the launcher writes it; the game runs in the project's folder) */
        wchar_t path[MAX_PATH], cmd[MAX_PATH + 32];
        DWORD n = GetFullPathNameW(L"build\\play.log", MAX_PATH, path, NULL);
        if (n && n < MAX_PATH && GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES)
            _snwprintf(cmd, MAX_PATH + 32, L"explorer.exe /select,\"%ls\"", path);
        else if ((n = GetFullPathNameW(L"build", MAX_PATH, path, NULL)) && n < MAX_PATH)
            _snwprintf(cmd, MAX_PATH + 32, L"explorer.exe \"%ls\"", path);
        else
            break;
        cmd[MAX_PATH + 31] = 0;
        STARTUPINFOW si = {sizeof si};
        PROCESS_INFORMATION pi;
        if (CreateProcessW(NULL, cmd, NULL, NULL, FALSE, 0, NULL, NULL, &si, &pi))
        {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            menu_toast("The log folder is open");
        }
        break;
    }
#endif
    case R_MODS_OFF:
        if (!mods_switch_set("--all", 0))
        {
            menu_toast("Still changing the last one: a moment");
            break;
        }
        for (int i = 0; i < nmenu_mods; i++)
            menu_mods[i].on = 0;
        changed(W_RESTART);
        break;
    }
}

#ifdef _WIN32
/* (2026-12-11) Leave online play: the game's server connection ended (hle_online.c online_drop_server), and the game's own
 * "A connection error has occurred." that follows answered for the player (host.c leave_popup_tick: A pressed once while
 * that popup shows, for 20 s). From the Online page's row, or - held 2 s in Online play. */
static void leave_online(const char *from)
{
    int online_drop_server(void), online_session_state(void);
    void leave_popup_arm(void);
    int st = online_session_state();
    int n = online_drop_server();
    leave_popup_arm();
    fprintf(stderr, "[menu] leave online play (%s): the online session's state %d, %d connection%s ended\n", from, st, n, n == 1 ? "" : "s");
    menu_toast(n ? "Leaving online play: back to the Online menu" : "Leaving online play: answering the game's popup");
}
#endif

/* ---- pads and keys -------------------------------------------------------------------- */
static u64 nav_held;
static int nav_wait_release; /* after a control was taken for a button: until everything is let go */
static ULONGLONG nav_next;
static ULONGLONG combo_since;
static int combo_armed = 1;
static u32 guide_held;
static int minus_alone; /* (pad_nav: - held without +, on any pad: held 2 s in Online play, Leave online play) */

enum
{
    NB_UP = 1,
    NB_DOWN = 2,
    NB_LEFT = 4,
    NB_RIGHT = 8,
    NB_A = 16,
    NB_B = 32,
    NB_L = 64,
    NB_R = 128,
    NB_Y = 256,
    NB_PLUS = 512
};

static int glyph_slot = -1;  /* the pad pressed last, -1 none yet, -2 the keyboard */
static u64 kb_held;          /* (the keyboard's buttons last frame) */
static u64 news_kb_y;        /* NB_Y when the keyboard's Y is down (for the news window's Y only) */
static u32 glyph_held;       /* (a bit a slot with a button held) */

/* Every pad's buttons as the menu's: the d-pad or left stick, A, B, L/ZL, R/ZR, Y, +. */
static void quit_now(void);
static void wait_input(u64 nb);
static u64 pad_nav(int *combo, u32 *guide)
{
    u64 nb = 0;
    *combo = 0;
    *guide = 0;
    minus_alone = 0;
    for (u32 s = 0; s < PAD_SLOTS; s++)
    {
        PadState p;
        if (!pad_get(s, &p))
            continue;
        u64 b = p.buttons;
        if (b & 1ull << 13 || p.ly > 16384)
            nb |= NB_UP;
        if (b & 1ull << 15 || p.ly < -16384)
            nb |= NB_DOWN;
        if (b & 1ull << 12 || p.lx < -16384)
            nb |= NB_LEFT;
        if (b & 1ull << 14 || p.lx > 16384)
            nb |= NB_RIGHT;
        if (b & 1ull << 0)
            nb |= NB_A;
        if (b & 1ull << 1)
            nb |= NB_B;
        if (b & (1ull << 6 | 1ull << 8))
            nb |= NB_L;
        if (b & (1ull << 7 | 1ull << 9))
            nb |= NB_R;
        if (b & 1ull << 3)
            nb |= NB_Y;
        if (b & 1ull << 10)
            nb |= NB_PLUS;
        if ((b & 1ull << 10) && (b & 1ull << 11))
            *combo = 1;
        else if (b & 1ull << 11)
            minus_alone = 1;
        int used = b || p.lx > 16384 || p.lx < -16384 || p.ly > 16384 || p.ly < -16384; /* (a button or the left stick pushed) */
        if (used && !(glyph_held >> s & 1))
            glyph_slot = (int)s; /* (the pad used last: the NEWS tab shows its Y) */
        glyph_held = used ? glyph_held | 1u << s : glyph_held & ~(1u << s);
        if (pads[s].connected && pads[s].raw & 1u << PAD_RAW_GUIDE_BIT)
            *guide = 1;
    }
    if (open_ && (page == P_INPUTS || cal_open))
        nb &= ~(NB_UP | NB_DOWN | NB_LEFT | NB_RIGHT); /* (the sticks are being tested: they must not move the menu; B goes back) */
    if (open_ && page == P_ASSIGN && !(sel[page] < nrows && rows[sel[page]].id == R_ASSIGN_BACK))
        nb &= ~(u64)NB_A; /* (A claims a player there; on the Back row it is the menu's again) */
    return nb;
}

static int menu_key_down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

static int keys_held(void)
{
    static const int VK[] = {VK_RETURN, VK_ESCAPE, VK_BACK, VK_SPACE, VK_LEFT, VK_RIGHT, VK_UP, VK_DOWN, 'Z', 'X', 'C', 'V'};
    for (u32 i = 0; i < sizeof VK / sizeof *VK; i++)
        if (GetAsyncKeyState(VK[i]) & 0x8000)
            return 1;
    return 0;
}

/* A key the keyboard page can bind, held now (the lowest code), or 0. Not Esc (it cancels) nor the
 * F keys (the debug and rollback keys). */
static int menu_key_pressed(void)
{
    static const int OTHER[] = {VK_LEFT, VK_UP, VK_RIGHT, VK_DOWN, VK_RETURN, VK_BACK, VK_SPACE, VK_TAB, VK_SHIFT, VK_CONTROL, VK_MENU};
    for (u32 i = 0; i < sizeof OTHER / sizeof *OTHER; i++)
        if (GetAsyncKeyState(OTHER[i]) & 0x8000)
            return OTHER[i];
    for (int vk = '0'; vk <= 'Z'; vk++)
        if ((vk <= '9' || vk >= 'A') && GetAsyncKeyState(vk) & 0x8000)
            return vk;
    for (int vk = 0x60; vk <= 0x69; vk++) /* (the number pad's digits) */
        if (GetAsyncKeyState(vk) & 0x8000)
            return vk;
    for (int vk = 0xBA; vk <= 0xDE; vk++) /* (the punctuation keys: Semicolon .. Grave, LBracket .. Quote) */
        if ((vk <= 0xC0 || vk >= 0xDB) && GetAsyncKeyState(vk) & 0x8000)
            return vk;
    return 0;
}

/* ---- the text grid (for pads) ------------------------------------------------------------- */
static const char *const GRID[] = {"ABCDEFGHIJKLM", "NOPQRSTUVWXYZ", "abcdefghijklm", "nopqrstuvwxyz", "0123456789-_.", ": "};
enum
{
    GRID_ROWS = 6,
    GRID_COLS = 13
};
static const char *const GRID_KEYS[] = {"space", "delete", "done", "cancel"}; /* the last row, after ':' */

static int grid_cols(int r) { return r == GRID_ROWS - 1 ? 1 + 4 : GRID_COLS; }

/* A number typed in its row: digits, Backspace, Enter; with a pad or the arrows, Up / Down by one and Left / Right by ten. */
static void typed_event(int ev, unsigned ch)
{
    size_t n = strlen(edit_buf);
    int by = ev == EV_UP ? 1 : ev == EV_DOWN ? -1 : ev == EV_RIGHT ? 10 : ev == EV_LEFT ? -10 : 0;
    if (by)
    {
        int v = (edit_buf[0] ? atoi(edit_buf) : typed_get(editing)) + by;
        v = v < typed_least(editing) ? typed_least(editing) : v > typed_most(editing) ? typed_most(editing) : v;
        snprintf(edit_buf, sizeof edit_buf, "%d", v);
        edit_all = 1;
        return;
    }
    switch (ev)
    {
    case EV_CHAR:
        if (ch < '0' || ch > '9')
            return;
        if (edit_all)
            n = 0;
        if (n < 3)
        {
            edit_buf[n] = (char)ch;
            edit_buf[n + 1] = 0;
        }
        edit_all = 0;
        break;
    case EV_BKSP:
    case EV_DEL:
        edit_buf[edit_all || !n ? 0 : n - 1] = 0;
        edit_all = 0;
        break;
    case EV_ENTER:
    case EV_A:
    case EV_DONE:
        finish_edit();
        break;
    case EV_B:
    case EV_ESC:
    case EV_PREV:
    case EV_NEXT:
        editing = 0;
        break;
    }
}

static void edit_event(int ev, unsigned ch)
{
    if (typed(editing))
    {
        typed_event(ev, ch);
        return;
    }
    size_t n = strlen(edit_buf);
    size_t max = editing == R_NET_NAME ? 32 : editing == R_NET_SERVER ? 60
                                          : editing == R_OSK          ? (size_t)osk_max
                                                                      : 32;
    switch (ev)
    {
    case EV_CHAR:
        if (n < max)
        {
            edit_buf[n] = (char)ch;
            edit_buf[n + 1] = 0;
        }
        break;
    case EV_BKSP:
    case EV_B:
    case EV_DEL:
        if (n)
            edit_buf[n - 1] = 0;
        break;
    case EV_ENTER:
    case EV_DONE:
        finish_edit();
        break;
    case EV_ESC:
    case EV_PREV:
        editing = 0;
        break;
    case EV_UP:
        grid_r = cycle(grid_r, GRID_ROWS, -1);
        if (grid_c >= grid_cols(grid_r))
            grid_c = grid_cols(grid_r) - 1;
        break;
    case EV_DOWN:
        grid_r = cycle(grid_r, GRID_ROWS, 1);
        if (grid_c >= grid_cols(grid_r))
            grid_c = grid_cols(grid_r) - 1;
        break;
    case EV_LEFT:
        grid_c = cycle(grid_c, grid_cols(grid_r), -1);
        break;
    case EV_RIGHT:
        grid_c = cycle(grid_c, grid_cols(grid_r), 1);
        break;
    case EV_A:
        if (grid_r < GRID_ROWS - 1)
            edit_event(EV_CHAR, (unsigned char)GRID[grid_r][grid_c]);
        else if (grid_c == 0)
            edit_event(EV_CHAR, ':');
        else if (grid_c == 1)
            edit_event(EV_CHAR, ' ');
        else if (grid_c == 2)
            edit_event(EV_DEL, 0);
        else if (grid_c == 3)
            finish_edit();
        else
            editing = 0;
        break;
    }
}

static int view_fit; /* how many rows the page shows at once (set when it is drawn) */
static void move_sel(int dir);

/* The mouse wheel on a page with a scroll bar scrolls the list, three rows a notch, and
 * the cursor stays on its row, even out of view; a page that fits has no bar: the wheel does nothing. */
static void wheel_scroll(int dir)
{
    int *t = &top[page];
    int nt = *t + dir * 3;
    if (nt > nrows - view_fit)
        nt = nrows - view_fit;
    if (nt < 0)
        nt = 0;
    *t = nt; /* the view only; the cursor stays on its row (even when that row is out of view) */
    wheel_free_sel = sel[page];
    wheel_free_page = page;
}

static void move_sel(int dir)
{
    int *s = &sel[page];
    for (int k = 0; k < nrows; k++)
    {
        int i = cycle(*s, nrows, dir * (k + 1));
        if (selectable(&rows[i]))
        {
            *s = i;
            return;
        }
    }
}

/* The cursor up or down a page: its rows, then Restart game and Quit game under them, round. */
static int at_foot(void) { return foot && foot_page == page; }

static void move_cursor(int dir)
{
    if (page == P_CSS || page == P_HUD)
    { /* (no Restart and Quit under it: round) */
        if (nrows > 0)
            sel[page] = cycle(sel[page], nrows, dir);
        return;
    }
    int first = -1, last = -1;
    for (int i = 0; i < nrows; i++)
        if (selectable(&rows[i]))
        {
            if (first < 0)
                first = i;
            last = i;
        }
    if (at_foot())
    {
        foot = 0;
        if (first >= 0)
            sel[page] = dir > 0 ? first : last;
        else
            foot = 1; /* (nothing else on the page) */
        foot_page = page;
        return;
    }
    if (first < 0 || (dir > 0 && sel[page] >= last) || (dir < 0 && sel[page] <= first))
    {
        foot = 1;
        foot_page = page;
        return;
    }
    move_sel(dir);
}

/* ---- the pointer ------------------------------------------------------------------------------ */
/* What can be pointed at, as the last draw placed it (menu_draw notes it, so the layout has one home).
 * Same thread as the rest of the menu: menu_frame and menu_draw run at the present. */
enum { HIT_PAGE = 1, HIT_ROW, HIT_GRID, HIT_YES, HIT_NO, HIT_RESTART, HIT_QUIT, HIT_PREV, HIT_NEXT, HIT_NEWS, HIT_HUE, HIT_BAR, HIT_EQ };
typedef struct Hit
{
    float x0, y0, x1, y1, value_x, value_mid, num0, num1; /* (num0 to num1: a number that a click types over) */
    int kind, a, b;
    char label[144];
} Hit;
enum { MENU_HITS = 96 };
static Hit hits[MENU_HITS];
static int nhits;
static float draw_w, draw_h;

static Hit *hit_add(float x, float y, float w, float h, int kind, int a, int b)
{
    Hit *t = &hits[nhits < MENU_HITS - 1 ? nhits++ : MENU_HITS - 1];
    memset(t, 0, sizeof *t);
    t->x0 = x;
    t->y0 = y;
    t->x1 = x + w;
    t->y1 = y + h;
    t->kind = kind;
    t->a = a;
    t->b = b;
    return t;
}

static const Hit *hit_at(float *px)
{
    LONG at = mouse_at;
    if (at == -1)
        return NULL;
    float x = (float)((u32)at >> 16) / 65534.0f * draw_w, y = (float)((u32)at & 0xFFFF) / 65534.0f * draw_h;
    if (px)
        *px = x;
    for (int i = nhits - 1; i >= 0; i--)
        if (x >= hits[i].x0 && x < hits[i].x1 && y >= hits[i].y0 && y < hits[i].y1)
            return &hits[i];
    return NULL;
}

/* The row a hit showed, if it is still there: a room's id is only its place in the list, and the list
 * can refresh between the draw and the click, so its name must match too (not someone else's room). */
static int hit_row(const Hit *t)
{
    for (int i = 0; i < nrows; i++)
        if (rows[i].id == t->a && !strcmp(rows[i].label, t->label))
            return selectable(&rows[i]) ? i : -1;
    return -1;
}

static void css_bar_at(void); /* (gpu_menu_css.h) */
static int css_hover(void);
static volatile LONG pointer_shape;
int menu_shows_hud(void) { return open_ && page == P_HUD; }
static void noname_hover(void);
int menu_pointer(void) { return open_ && (page == P_CSS || page == P_HUD) ? (int)pointer_shape : 0; }
/* (the Audio page) the held bar's value from the pointer's place */
static void snd_bar_at(void)
{
    for (int i = 0; i < nhits; i++)
        if (hits[i].kind == HIT_BAR && hits[i].a == snd_drag && mouse_at != -1)
        {
            float x = (float)((u32)mouse_at >> 16) / 65534.0f * draw_w, u = (x - hits[i].value_x) / (hits[i].value_mid - hits[i].value_x);
            typed_set(snd_drag, (int)((u < 0 ? 0 : u > 1 ? 1 : u) * 100 + 0.5f));
            return;
        }
}
static void mouse_hover(void)
{
    if (snd_drag && page == P_AUDIO)
    {
        snd_bar_at();
        return;
    }
    if (typed(editing)) /* (a number being typed: the pointer passing over the rows leaves it) */
        return;
    if (css_bar && page == P_CSS)
    { /* (the colour bar, held) */
        css_bar_at();
        return;
    }
    if (page == P_CSS && css_hover())
        return;
    if (page == P_HUD && hud_hover())
        return;
    if (page == P_NONAME)
    {
        noname_hover();
        return;
    }
    const Hit *t = hit_at(NULL);
    if (!t)
        return;
    if (t->kind == HIT_GRID)
    {
        grid_r = t->a;
        grid_c = t->b;
    }
    else if (t->kind == HIT_ROW || t->kind == HIT_BAR || t->kind == HIT_EQ)
    {
        int i = hit_row(t);
        if (i >= 0)
        {
            sel[page] = i;
            foot = 0;
        }
    }
    else if ((t->kind == HIT_RESTART || t->kind == HIT_QUIT) && !editing && !confirm)
    {
        foot = t->kind == HIT_RESTART ? 1 : 2;
        foot_page = page;
    }
}

static void noname_event(int ev, unsigned ch); /* (gpu_menu_tags.h) */
static void event(int ev, unsigned ch)
{
    if (confirm)
    {
        if (ev == EV_A || ev == EV_ENTER)
        {
            int what = confirm;
            confirm = 0;
            if (what == R_RESTART)
                settings_restart();
            else if (what >= R_PROF_FIRST && what <= R_PROF_BACK)
                prof_ask_yes(what);
            else if (what != R_QUIT)
                do_reset(what);
            else
            {
                quit_now();
            }
        }
        else if (ev == EV_B || ev == EV_BKSP || ev == EV_ESC)
            confirm = 0;
        return;
    }
    if (cal_open)
    {
        if (ev == EV_A || ev == EV_ENTER)
            cal_save();
        else if (ev == EV_B || ev == EV_BKSP || ev == EV_ESC)
            cal_close();
        return;
    }
    if (editing)
    {
        int was = editing;
        edit_event(ev, ch);
        if (was == R_OSK && !editing && osk_state == 2)
            close_menu(); /* (cancelled: close_menu says so) */
        return;
    }
    if (capture_button >= 0)
    {
        if (ev == EV_ESC)
            capture_button = -1;
        return;
    }
    if (capture_key >= 0)
    {
        if (ev == EV_ESC)
            capture_key = -1;
        return;
    }
    if (page == P_NONAME)
    {
        noname_event(ev, ch);
        return;
    }
    if (ev == EV_CHAR && (ch == 'q' || ch == 'Q' || ch == 'e' || ch == 'E'))
        ev = ch == 'q' || ch == 'Q' ? EV_PREV : EV_NEXT; /* (Q / E: the pages, as L / R) */
    if (at_foot())
    { /* Restart game, Quit game */
        if (ev == EV_LEFT || ev == EV_RIGHT)
        {
            foot = 3 - foot;
            return;
        }
        if (ev == EV_A || ev == EV_ENTER || (ev == EV_CHAR && ch == ' '))
        {
            confirm = foot == 1 ? R_RESTART : R_QUIT;
            return;
        }
        if (ev == EV_DEL)
            return;
    }
    Row *row = sel[page] < nrows ? &rows[sel[page]] : NULL;
    switch (ev)
    {
    case EV_UP:
        move_cursor(-1);
        break;
    case EV_DOWN:
        move_cursor(1);
        break;
    case EV_LEFT:
    case EV_RIGHT:
        if (row && row->kind == K_CHOICE)
            change(row, ev == EV_RIGHT ? 1 : -1);
        else if (page == P_CSS && css_prof && sel_prof_count())
        { /* (from the list to what is done with it, and back) */
            int n = sel_prof_count();
            sel[page] = sel[page] < n ? n : sel_prof_now() < 0 ? 0 : sel_prof_now();
        }
        break;
    case EV_A:
    case EV_ENTER:
        if (row && selectable(row))
            action(row);
        break;
    case EV_DEL:
        if (page == P_REMAP && row && IS_REMAP(row->id) && pad_slot >= 0 && pads[pad_slot].connected)
        {
            char section[128];
            pad_section(&pads[pad_slot], section, sizeof section);
            settings_ini_set(pad_ini_path(), section, pad_button_name(row->id - R_REMAP_FIRST), NULL);
            pad_reload();
        }
        if (page == P_KEYS && row && IS_KEY(row->id))
        {
            settings_ini_set(pad_ini_path(), pad_key_section(), pad_key_label(row->id - R_KEY_FIRST), NULL);
            pad_reload();
        }
        break;
    case EV_B:
    case EV_BKSP:
        if (SUB_PAGE(page))
            page = PARENT_PAGE(page);
        else if (page == P_CSS && css_prof)
            prof_close();
        else if (page == P_CSS && !css_docked())
        {
            css_drop();
            page = P_THEME;
        }
        else if (page == P_HUD)
            page = P_DISPLAY;
        else
            close_menu();
        break;
    case EV_ESC:
        close_menu();
        break;
    case EV_NEXT:
    case EV_PREV:
        if (css_docked() || page == P_HUD || page == P_PICKS)   /* (P_PICKS: the game's page, no other until it is answered) */
            break;
        page = SUB_PAGE(page) ? P_PADS : page == P_CSS ? P_THEME : cycle(page, PAGES, ev == EV_NEXT ? 1 : -1);
        break;
    case EV_CHAR:
        if (page == P_PICKS && ch != ' ')
            break;
        if (ch >= '1' && ch < '1' + PAGES && !css_docked() && page != P_HUD)
            page = (int)(ch - '1');
        else if (ch == ' ' && row && selectable(row))
            action(row);
        break;
    }
}

static int css_mouse(int v, const Hit *t); /* (gpu_menu_css.h) */
static void noname_mouse(int v);           /* (gpu_menu_tags.h) */
/* A button or a wheel notch: the same events as the keys, so everything they guard stays guarded. */
static void mouse_press(int v)
{
    int capturing = capture_key >= 0 || capture_button >= 0;
    if (page == P_NONAME)
    {
        noname_mouse(v);
        return;
    }
    if (!confirm && !editing && !capturing && (css_mouse(v, hit_at(NULL)) || hud_mouse(v)))
        return;
    if (v == MENU_WHEEL_UP || v == MENU_WHEEL_DOWN)
    {
        if (!confirm && !editing && !capturing && !cal_open)
        {
            if (page == P_CSS && css_prof && css_docked())
                prof_wheel(v == MENU_WHEEL_UP ? -1 : 1);
            else if (view_fit > 0 && nrows > view_fit && !at_foot())
                wheel_scroll(v == MENU_WHEEL_UP ? -1 : 1);
            /* (a page that fits has no bar to move: the wheel does nothing) */
        }
        return;
    }
    if (v == MENU_MOUSE_RIGHT)
    {
        if (capturing)
            event(EV_ESC, 0);
        else if (typed(editing))
            event(EV_ESC, 0);
        else if (!editing) /* (typing: its "delete" and "cancel" are on the grid) */
            event(EV_B, 0);
        return;
    }
    if (v == MENU_MOUSE_LEFT_UP)
        snd_drag = 0;
    if (v != MENU_MOUSE_LEFT)
        return;
    if (typed(editing)) /* (a click beside the number takes it as typed; what is clicked then goes on) */
        finish_edit();
    if (capturing) /* (a control is being waited for: a click must not open the Restart/Quit question) */
        return;
    float x = 0;
    const Hit *t = hit_at(&x);
    if (!t)
        return;
    Hit h = *t;
    nhits = 0; /* (what this click brings up isn't drawn yet: a second one in this frame must not land on it blind) */
    switch (h.kind)
    {
    case HIT_PAGE:
        if (page != P_PICKS)
            page = h.a;
        break;
    case HIT_PREV:
    case HIT_NEXT:
        event(h.kind == HIT_PREV ? EV_PREV : EV_NEXT, 0);
        break;
    case HIT_YES:
        event(EV_A, 0);
        break;
    case HIT_NO:
        event(EV_B, 0);
        break;
    case HIT_RESTART:
        confirm = R_RESTART;
        break;
    case HIT_QUIT:
        confirm = R_QUIT;
        break;
    case HIT_GRID:
        grid_r = h.a;
        grid_c = h.b;
        event(EV_A, 0);
        break;
    case HIT_BAR:
    case HIT_EQ:
    {
        int i = hit_row(&h);
        if (i < 0)
            break;
        sel[page] = i;
        foot = 0;
        if (h.kind == HIT_EQ)
            game_audio_set(GAME_AUDIO_EQ, h.b);
        else
        {
            snd_drag = h.a;
            typed_set(h.a, (int)(((x - h.value_x) / (h.value_mid - h.value_x) < 0 ? 0 : (x - h.value_x) / (h.value_mid - h.value_x) > 1 ? 1 : (x - h.value_x) / (h.value_mid - h.value_x)) * 100 + 0.5f));
        }
        break;
    }
    case HIT_ROW:
    {
        int i = hit_row(&h);
        if (i < 0)
            break;
        sel[page] = i;
        foot = 0;
        if (typed(rows[i].id))
        { /* the number: typed over; the arrows beside it: a step */
            if (h.num1 > h.num0 && x >= h.value_x - 12 && x < h.num0)
                event(EV_LEFT, 0);
            else if (h.num1 > h.num0 && x >= h.num1 && x < h.num1 + (h.num0 - h.value_x) + 24)
                event(EV_RIGHT, 0);
            else
                start_edit(rows[i].id);
            break;
        }
        event(rows[i].kind == K_CHOICE && x >= h.value_x && x < h.value_mid ? EV_LEFT : rows[i].kind == K_CHOICE ? EV_RIGHT : EV_A, 0);
        break;
    }
    }
}

/* SSBU_MENU_AT / SSBU_MENU_KEYS (tests) */
static void news_press(int ev);
static int script_events(void)
{
    static struct
    {
        double at;
        int ev;
        char text[48];
        int done;
    } steps[64];
    static int nsteps = -1, opened;
    static double open_at = -1;
    int shot = 0;
    if (nsteps < 0)
    {
        nsteps = 0;
        const char *a = getenv("SSBU_MENU_AT");
        open_at = a && *a ? atof(a) : -1;
        const char *s = getenv("SSBU_MENU_KEYS");
        static const struct
        {
            const char *name;
            int ev;
        } NAMES[] = {{"UP", EV_UP}, {"DOWN", EV_DOWN}, {"LEFT", EV_LEFT}, {"RIGHT", EV_RIGHT}, {"ENTER", EV_ENTER}, {"ESC", EV_ESC}, {"TAB", EV_NEXT}, {"BKSP", EV_BKSP}, {"DEL", EV_DEL}, {"A", EV_A}, {"B", EV_B}, {"Y", EV_DEL}, {"L", EV_PREV}, {"R", EV_NEXT}, {"PLUS", EV_DONE}, {"SHOT", -1}};
        while (s && *s && nsteps < 64)
        {
            char tok[64];
            int n = 0;
            if (sscanf(s, "%lf:%63[^,]%n", &steps[nsteps].at, tok, &n) < 2)
                break;
            s += n;
            if (*s == ',')
                s++;
            if (tok[0] == '=')
            {
                steps[nsteps].ev = EV_CHAR;
                snprintf(steps[nsteps].text, sizeof steps[nsteps].text, "%s", tok + 1);
                nsteps++;
                continue;
            }
            for (u32 i = 0; i < sizeof NAMES / sizeof *NAMES; i++)
                if (!strcmp(tok, NAMES[i].name))
                {
                    steps[nsteps++].ev = NAMES[i].ev;
                    break;
                }
        }
    }
    double now = rt_now_ns() / 1e9;
    if (open_at >= 0 && !opened && now >= open_at)
    {
        opened = 1;
        open_menu();
    }
    static double osk_at = -2;
    if (osk_at == -2)
    {
        const char *o = getenv("SSBU_MENU_OSK");
        int n = 0;
        osk_at = o && *o && sscanf(o, "%lf%n", &osk_at, &n) == 1 ? osk_at : -1;
        if (osk_at >= 0)
            snprintf(osk_title, sizeof osk_title, "%s", o[n] == ':' && o[n + 1] ? o + n + 1 : "Enter text");
    }
    if (osk_at >= 0 && now >= osk_at && osk_state == 0)
    {
        osk_at = -1;
        osk_text[0] = 0;
        osk_min = 0;
        osk_max = 20;
        osk_scripted = 1;
        InterlockedExchange(&osk_state, 1);
    }
    for (int i = 0; i < nsteps; i++)
    {
        if (steps[i].done || now < steps[i].at)
            continue;
        steps[i].done = 1;
        if (steps[i].ev < 0)
            shot = 1;
        else if (steps[i].ev == EV_CHAR)
            for (const char *c = steps[i].text; *c; c++)
                event(EV_CHAR, (unsigned char)*c);
        else if (news_open_)
            news_press(steps[i].ev); /* (the news window is up: the keys are its) */
        else if (steps[i].ev == EV_ESC && !open_)
            open_menu();
        else
            event(steps[i].ev, 0);
    }
    return shot;
}

/* ---- the news window --------------------------------------------------------------------- */
static int news_sel;
static ULONGLONG news_opened;  /* (when the window came: it fades in from black) */
static float news_close_a0;     /* (the black over the window when Close was pressed: the fade to black starts from it) */
static ULONGLONG news_closing; /* (when Close was pressed: the window fades to black, then the black to the game; 0: not closing) */
static u64 news_held;               /* the pad's buttons held at the last frame: only new presses count */
static int news_kb_y_held;          /* (the keyboard's Y last frame) */
static u64 news_y_held;             /* (the same for Y on the main menu, while the window is closed too) */
static float news_close_u0;         /* (a by-hand close: how far back along the mirrored slide it starts, 0..1; see news_slide) */
static int news_by_hand;            /* opened by Y, not the start popup: each post shown is read (gpu_news.h news_ask_read) */
#define NEWS_OUT_MS 250            /* the window to black */
#define NEWS_BACK_MS 600           /* then the black to the game */

static void news_close_now(void)
{
    news_open_ = 0;
    news_closing = 0;
    releasing = 1; /* (the game gets input back once nothing is held) */
    fprintf(stderr, "[news] closed\n"); fflush(stderr);
}

static float news_in_alpha(void); /* (the black over the window as it fades in) */
static float news_slide(void);
static float news_close_from(float sl);
static int news_close_done(void);

/* Closed with a fade (the window keeps the input until it is gone). */
static void news_close(void)
{
    if (!news_closing)
    {
        news_close_a0 = news_in_alpha();
        news_close_u0 = news_by_hand ? news_close_from(news_slide()) : 0; /* (from where the window is now: no jump) */
        news_closing = GetTickCount64();
    }
}

/* The window's buttons, in the order the arrows go through them: the post's own (when it has one), the post before,
 * the post after (with more than one post) and Close. The cursor is on one of them; A / Enter or a click presses it. */
static int news_cur;

/* The post is shown as its card (the launcher's drawing of it, without its buttons: the game draws them, with the button
 * words the launcher saved as pictures), not in the game's letters. */
static int news_card(const NewsPost *p)
{
#ifdef __APPLE__
    (void)p;
    return 0; /* (the Metal overlay draws no picture yet) */
#else
    return p->rgba && p->hits >> NEWS_CLOSE & 1 && p->pics >> (NEWS_PIC_LABEL + NEWS_CLOSE) & 1; /* (an older card, its buttons drawn in: not) */
#endif
}

static int news_has(const News *n, int item)
{
    const NewsPost *p = &n->post[news_sel];
    if (news_card(p) && !(p->hits >> item & 1))
        return 0;
    if (item == NEWS_ACT)
        return p->button[0] != 0;
    if (item == NEWS_BACK)
        return news_sel > 0;
    if (item == NEWS_FWD)
        return news_sel < n->n - 1;
    return item == NEWS_CLOSE;
}

/* (a post just shown) the cursor where it was when that is still there, else on paging, else on Close */
static void news_cursor_fix(const News *n)
{
    if (news_cur < 0 || news_cur >= NEWS_ITEMS || !news_has(n, news_cur))
        news_cur = news_has(n, NEWS_FWD) ? NEWS_FWD : news_has(n, NEWS_BACK) ? NEWS_BACK : NEWS_CLOSE;
}

static void news_show(const News *n, int i)
{
    if (i < 0 || i >= n->n || i == news_sel)
        return;
    news_sel = i;
    news_cursor_fix(n);
    if (news_by_hand)
        news_ask_read(n->post[i].id);
}

static void news_activate(const News *n, int item)
{
    const NewsPost *p = &n->post[news_sel];
    switch (item)
    {
    case NEWS_ACT:
        if (p->page[0])
        { /* (a page of the launcher: it comes up over the game on it; the game stays) */
            int r = news_open_page(p->page);
            toast_for(r == 1 ? "The launcher is opening on Ranked" : r == 2 ? "Starting the launcher on Ranked" : "Could not reach the launcher: open it and go to Play > Ranked", 5000);
        }
        else if (p->url[0])
            toast_for(news_open_url(p->url) ? "Opened in your browser" : "Could not open the browser", 4000);
        break;
    case NEWS_BACK: news_show(n, news_sel - 1); break;
    case NEWS_FWD: news_show(n, news_sel + 1); break;
    case NEWS_CLOSE: news_close(); break;
    }
}

static void news_press(int ev)
{
    if (news_closing)
        return; /* (fading out) */
    const News *n = news_now();
    if (!n || !n->n)
    {
        news_close();
        return;
    }
    if (news_sel >= n->n)
        news_sel = n->n - 1;
    news_cursor_fix(n);
    if (ev == EV_B || ev == EV_ESC)
        news_close();
    else if (ev == EV_PREV)
        news_show(n, news_sel - 1);
    else if (ev == EV_NEXT)
        news_show(n, news_sel + 1);
    else if (ev == EV_LEFT || ev == EV_RIGHT)
    { /* the foot row, left to right: Close, Previous, Next (no wrap; the post's own button has no sideways) */
        static const int FOOT_ROW[3] = {NEWS_CLOSE, NEWS_BACK, NEWS_FWD};
        int at = -1;
        for (int i = 0; i < 3; i++)
            if (FOOT_ROW[i] == news_cur)
                at = i;
        int d = ev == EV_LEFT ? -1 : 1;
        for (int i = at + d; at >= 0 && i >= 0 && i < 3; i += d)
            if (news_has(n, FOOT_ROW[i]))
            {
                news_cur = FOOT_ROW[i];
                break;
            }
    }
    else if (ev == EV_UP)
    {
        if (news_cur != NEWS_ACT && news_has(n, NEWS_ACT))
            news_cur = NEWS_ACT;
    }
    else if (ev == EV_DOWN)
    {
        if (news_cur == NEWS_ACT)
            news_cur = NEWS_CLOSE;
    }
    else if (ev == EV_A || ev == EV_ENTER)
        news_activate(n, news_cur);
}

/* The pointer: over a button puts the cursor there, a left click presses it, a right click closes, the wheel goes
 * through the posts. */
static void news_pointer(LONG v, int moved)
{
    if (news_closing)
        return; /* (fading out) */
    const News *n = news_now();
    if (!n || !n->n)
        return;
    const Hit *t = moved || v == MENU_MOUSE_LEFT ? hit_at(NULL) : NULL;
    if (t && t->kind == HIT_NEWS && news_has(n, t->a))
        news_cur = t->a;
    if (v == MENU_MOUSE_LEFT && t && t->kind == HIT_NEWS && news_has(n, t->a))
    {
        nhits = 0; /* (the next draw places them again: a second click this frame must not land blind) */
        news_activate(n, t->a);
    }
    else if (v == MENU_MOUSE_RIGHT)
        news_close();
    else if (v == MENU_WHEEL_UP)
        news_show(n, news_sel - 1);
    else if (v == MENU_WHEEL_DOWN)
        news_show(n, news_sel + 1);
}

/* The NEWS tab on the game's main menu (with posts, nothing else over it): Y opens the news (news_frame), menu_draw draws it. */
static int news_tab_away(const News *n); /* (gpu_menu_hud.h) */
static int news_tab_up(void)
{
    const News *n = news_now();
    return !open_ && !news_open_ && !osk_state && n && n->n > 0 && !news_tab_away(n) && news_on_main_menu();
}
int menu_tab_visible(void) { return news_tab_up() || corner_on; }

/* At each present, before the menu's own keys: opens the window when asked (not over the menu or the game's text box),
 * and while it is open takes the keys and the pads' presses. Returns 1 while it is open (the menu then gets nothing). */
static int news_frame(u64 nb, int *toggle)
{
    news_start();
    int start = open_ || news_open_ || osk_state ? -1 : news_take_start(); /* (kept while the menu or the text box is up) */
    LONG ask = start;
    if (ask >= 0 && !open_ && !news_open_ && !osk_state)
    {
        const News *n = news_now();
        if (!n || !n->n)
            toast_for("No news from OpenSmash right now", 4000);
        else
        {
            news_sel = ask < n->n ? (int)ask : 0;
            news_cur = NEWS_CLOSE; /* (Close first: mashing A past the popup must not open the post's page) */
            news_cursor_fix(n);
            nhits = 0; /* (the settings menu's buttons are not this window's) */
            news_open_ = 1;
            news_by_hand = 0; /* (the start popup: the posts are not read by it) */
            news_held = nb; /* (the press that opened it is not also a press in it) */
            news_opened = GetTickCount64();
            fprintf(stderr, "[news] open: \"%s\" (%d of %d)\n", n->post[news_sel].id, news_sel + 1, n->n); fflush(stderr);
        }
    }
    u64 ynb = nb | news_kb_y; /* (the keyboard's Y counts here only: its other keys come through the window's queue) */
    int y_press = (ynb & NB_Y) && !(news_y_held & NB_Y);
    int kb_y_press = news_kb_y && !news_kb_y_held;
    news_kb_y_held = news_kb_y != 0;
    news_y_held = ynb;
    if (y_press && news_tab_up() && gfx_window_focused())
    { /* Y on the main menu: the news, on the first post not read yet (else the newest), read as each is shown */
        const News *n = news_now();
        int u = news_first_unread(n);
        news_sel = u >= 0 ? u : 0;
        news_cur = NEWS_CLOSE; /* (Close first, like the start popup) */
        news_cursor_fix(n);
        nhits = 0;
        news_open_ = 1;
        news_by_hand = 1;
        news_held = nb;
        news_opened = GetTickCount64();
        news_ask_read(n->post[news_sel].id);
        fprintf(stderr, "[news] open (Y): \"%s\" (%d of %d)\n", n->post[news_sel].id, news_sel + 1, n->n); fflush(stderr);
        return 1;
    }
    if (!news_open_)
        return 0;
    if (news_closing)
    { /* (fading out: nothing pressed counts, the presses are let go) */
        if (news_close_done())
            news_close_now();
        q_tail = q_head;
        InterlockedExchange(&mouse_moved, 0);
        *toggle = 0;
        news_held = nb;
        return 1;
    }
    if (InterlockedExchange(&mouse_moved, 0))
        news_pointer(0, 1);
    while (q_tail != q_head)
    {
        LONG v = q[q_tail & 63];
        InterlockedIncrement(&q_tail);
        static const int EV_OF[] = {0, EV_ESC, EV_UP, EV_DOWN, EV_LEFT, EV_RIGHT, EV_ENTER, 0, EV_NEXT, EV_PREV, 0, EV_PREV, EV_NEXT};
        if (!news_open_)
            continue;
        if (v >= MENU_MOUSE_LEFT && v <= MENU_WHEEL_DOWN)
            news_pointer(v, 0);
        else if (v > 0 && v < (LONG)(sizeof EV_OF / sizeof *EV_OF) && EV_OF[v])
            news_press(EV_OF[v]);
    }
    if (*toggle)
    { /* (the Home button: closes it, does not open the menu) */
        *toggle = 0;
        if (news_open_)
            news_close();
    }
    u64 pressed = nb & ~news_held;
    news_held = nb;
    static const struct { u64 bit; int ev; } MAP[] = {{NB_A, EV_A}, {NB_B, EV_B}, {NB_LEFT, EV_LEFT}, {NB_RIGHT, EV_RIGHT}, {NB_UP, EV_UP}, {NB_DOWN, EV_DOWN}, {NB_L, EV_PREV}, {NB_R, EV_NEXT}};
    for (u32 i = 0; i < sizeof MAP / sizeof *MAP && news_open_; i++)
        if (pressed & MAP[i].bit)
            news_press(MAP[i].ev);
    if ((pressed & NB_Y || kb_y_press) && news_open_)
        news_close(); /* (Y again: closed) */
    return 1;
}

int menu_frame(int *overlay, int f3)
{
    if (!ui_locale_initialized) ui_locale_load(display_ini_path());
    ULONGLONG now = GetTickCount64();
    overlay_on = overlay;
    for (u32 s = 0; s < PAD_SLOTS; s++)
        pad_info(s, &pads[s]);
    npads_connected = 0;
    for (u32 s = 0; s < PAD_SLOTS; s++)
        npads_connected += pads[s].connected;
    if ((pad_slot < 0 || !pads[pad_slot].connected) && npads_connected)
        for (int s = 0; s < PAD_SLOTS; s++)
            if (pads[s].connected)
            {
                pad_slot = s;
                break;
            }
    if (rumble_slot >= 0 && now >= rumble_stop)
    {
        pad_rumble((u32)rumble_slot, 1, 0);
        pad_rumble((u32)rumble_slot, 2, 0);
        rumble_slot = -1;
    }
    /* opening and closing: Esc (the queue), the Home button, or - and + held for a second */
    int combo;
    u32 guide;
    u64 nb = pad_nav(&combo, &guide);
    if (wait_on)
    {
        wait_input(nb);
        guide_held = guide;   /* (still held when the wait ends: not a press that opens the settings) */
        if (combo)
            combo_armed = 0;
        return 0;
    }
    int focused = gfx_window_focused();
    int toggle = guide && !guide_held && (focused || open_);
    guide_held = guide;
    if (combo && combo_armed && (focused || open_))
    {
        if (!combo_since)
            combo_since = now;
        if (now - combo_since >= 1000)
        {
            toggle = 1;
            combo_armed = 0;
        }
    }
    else if (!combo)
    {
        combo_since = 0;
        combo_armed = 1;
    }
#ifdef _WIN32
    {   /* (2026-12-11) - held 2 s in Online play, the menu closed: Leave online play (an online room that won't let you leave) */
        static ULONGLONG minus_since;
        static int minus_armed = 1;
        int online_room_now(void);
        if (minus_alone && !open_ && minus_armed && (focused || pad_background()) && online_room_now())
        {
            if (!minus_since)
                minus_since = now;
            if (now - minus_since >= 2000)
            {
                minus_armed = 0;
                leave_online("- held 2 s");
            }
        }
        else if (!minus_alone)
        {
            minus_since = 0;
            minus_armed = 1;
        }
    }
#endif
    int shot = script_events() || (f3 && open_);
    if (osk_state == 1 && news_open_)
        news_close_now(); /* (the game's text box comes first) */
    news_kb_y = 0;
    if (focused && pad_keyboard_slot() >= 0)
    { /* the keyboard is no pad slot: its buttons, for the NEWS tab's glyph and its Y */
        u64 kb = pad_keyboard_buttons(menu_key_down); /* (not pad_keyboard_state: its ssf2 and leverless steps are the game's) */
        if (kb & ~kb_held)
            glyph_slot = -2;
        kb_held = kb;
        if (kb & 1ull << 3)
            news_kb_y = NB_Y;
    }
    else
        kb_held = 0;
    news_frame(nb, &toggle);
    if (picks_state == 1 && !osk_state)
    { /* the game asked for its page of switches: the menu opens on it */
        if (news_open_)
            news_close_now();
        if (!open_)
            open_menu();
        if (page != P_PICKS)
            picks_back_page = page;
        page = P_PICKS;
        sel[P_PICKS] = top[P_PICKS] = 0;
        confirm = foot = editing = 0;
        nav_held = nb;
        InterlockedExchange(&picks_state, 2);
    }
    if (osk_state == 1)
    { /* the game asked for text: the menu opens on the grid */
        if (!open_)
            open_menu();
        editing = R_OSK;
        confirm = foot = 0;
        cal_close();
        grid_r = grid_c = 0;
        snprintf(edit_buf, sizeof edit_buf, "%s", osk_text);
        nav_held = nb;
        InterlockedExchange(&osk_state, 2);
    }
    if (open_)
        build();
    if (cal_open && !cal_pad())
        cal_close(); /* (unplugged) */
    if (InterlockedExchange(&mouse_moved, 0) && open_)
        mouse_hover();
    while (q_tail != q_head)
    {
        LONG v = q[q_tail & 63];
        InterlockedIncrement(&q_tail);
        if (now < capture_quiet)
            continue; /* (the key just bound: not also a press in the menu) */
        if (v & 0x10000)
        {
            if (open_)
                event(EV_CHAR, (unsigned)(v & 0xFF));
            continue;
        }
        if (v >= MENU_MOUSE_LEFT)
        {
            if (open_)
                mouse_press((int)v);
            if (open_)
                build();
            continue;
        }
        static const int EV_OF[] = {0, EV_ESC, EV_UP, EV_DOWN, EV_LEFT, EV_RIGHT, EV_ENTER, EV_BKSP, EV_NEXT, EV_PREV, EV_DEL, EV_PREV, EV_NEXT};
        if (v == MENU_KEY_ESC && !open_)
        {
            open_menu();
            continue;
        }
        if (open_ && v > 0 && v < (LONG)(sizeof EV_OF / sizeof *EV_OF))
            event(EV_OF[v], 0);
        if (open_)
            build();
    }
    if (sel_take_open() && !open_ && !news_open_)
    { /* (the character select's or the stage select's own button) */
        open_menu();
        css_open();
        nav_held = nb;
        build();
    }
    if (toggle && !open_)
        open_menu();
    else if (toggle)
        close_menu();
    if (toggle)
    {
        nav_held = nb; /* (what opened it is not also a press in it) */
        if (open_)
            build();
    }
    if (open_ && capture_key >= 0)
    { /* a new key for a binding: the first one pressed after all are let go */
        int vk = menu_key_pressed();
        if (now > capture_until)
            capture_key = -1;
        else if (capture_key_held)
        {
            if (!vk)
                capture_key_held = 0;
        }
        else if (vk)
        {
            char name[16];
            pad_key_name(vk, name, sizeof name);
            settings_ini_set(pad_ini_path(), pad_key_section(), pad_key_label(capture_key), name);
            pad_reload();
            fprintf(stderr, "[menu] keyboard: %s = %s\n", pad_key_label(capture_key), name);
            capture_key = -1;
            capture_quiet = now + 300;
            nav_wait_release = 1;
        }
        nav_held = nb;
    }
    else if (open_ && capture_button >= 0)
    { /* a new control for a button: the first one pressed after all are let go */
        PadInfo *pad = pad_slot >= 0 && pads[pad_slot].connected ? &pads[pad_slot] : NULL;
        u32 raw = pad ? pad->raw : 0;
        if (!pad || now > capture_until)
            capture_button = -1;
        else if (capture_held == ~0u)
        {
            if (!raw)
                capture_held = 0;
        }
        else if (raw)
        {
            int bit = 0;
            while (!(raw >> bit & 1))
                bit++;
            char section[128];
            pad_section(pad, section, sizeof section);
            settings_ini_set(pad_ini_path(), section, pad_button_name(capture_button), pad_raw_name(bit));
            pad_reload();
            capture_button = -1;
            nav_wait_release = 1;
        }
        nav_held = nb;
    }
    else if (open_ && nav_wait_release)
    {
        if (!nb)
            nav_wait_release = 0;
        nav_held = nb;
    }
    else if (open_)
    {
        const u64 DIRS = NB_UP | NB_DOWN | NB_LEFT | NB_RIGHT;
        u64 pressed = nb & ~nav_held, dirs = nb & DIRS;
        if (pressed & DIRS)
            nav_next = now + 400; /* held: repeats after 0.4 s, every 80 ms */
        else if (dirs && now >= nav_next)
        {
            pressed |= dirs;
            nav_next = now + 80;
        }
        nav_held = nb;
        static const struct
        {
            u64 bit;
            int ev;
        } MAP[] = {{NB_UP, EV_UP}, {NB_DOWN, EV_DOWN}, {NB_LEFT, EV_LEFT}, {NB_RIGHT, EV_RIGHT}, {NB_A, EV_A}, {NB_B, EV_B}, {NB_L, EV_PREV}, {NB_R, EV_NEXT}, {NB_Y, EV_DEL}, {NB_PLUS, EV_DONE}};
        for (u32 i = 0; i < sizeof MAP / sizeof *MAP && open_; i++)
            if (pressed & MAP[i].bit)
            {
                event(MAP[i].ev, 0);
                build();
            }
    }
    if (open_ && page == P_ASSIGN)
    { /* Switch player: A on a controller claims the next player for it, one claim per press (the pads are set up again once A is let go) */
        int any = 0, who = -1;
        for (int i = 0; i < PAD_SLOTS; i++)
        {
            PadState ps;
            if (pads[i].connected && pad_get((u32)i, &ps) && (ps.buttons & 1ull))
            {
                any = 1;
                if (who < 0 && assign_free(&pads[i]) && !(sel[page] < nrows && rows[sel[page]].id == R_ASSIGN_BACK))
                    who = i;
            }
        }
        if (!any)
        {
            assign_wait = 0;
            if (assign_dirty)
            {
                assign_dirty = 0;
                pad_reload();
            }
        }
        else if (!assign_wait && who >= 0 && assign_n <= PAD_SLOTS)
        {
            char key[4];
            if (assign_n == 1)
                for (int k = 1; k <= PAD_SLOTS; k++)
                { /* the first claim starts afresh: the old assignment goes, controllers.ini's [players] (leaving the page unused keeps it) */
                    snprintf(key, sizeof key, "%d", k);
                    settings_ini_set(pad_ini_path(), "players", key, NULL);
                }
            snprintf(key, sizeof key, "%d", assign_n);
            settings_ini_set(pad_ini_path(), "players", key, pads[who].pin);
            snprintf(assign_name[assign_n - 1], sizeof assign_name[0], "%s", pads[who].name);
            snprintf(assign_guid[assign_n - 1], sizeof assign_guid[0], "%s", pads[who].unit);
            assign_n++;
            assign_dirty = 1;
            assign_wait = 1;
            load_pins();
            nav_wait_release = 1; /* (this A is not also a press on Back) */
            {
                int free_pad = 0;
                for (int i = 0; i < PAD_SLOTS; i++)
                    free_pad |= assign_free(&pads[i]);
                sel[P_ASSIGN] = assign_n <= PAD_SLOTS && free_pad ? assign_n : 0; /* the next prompt row, or Back */
            }
        }
    }
    if (!open_)
    {
        nav_held = nb;
        nhits = 0;
    }
    if (releasing && !open_ && !news_open_ && !nb && !keys_held())
        releasing = 0;
    if (osk_scripted && (osk_state == 3 || osk_state == 4))
    { /* (SSBU_MENU_OSK's keyboard: nobody waits for it) */
        if (osk_state == 3)
            fprintf(stderr, "[menu] keyboard (test): typed \"%s\"\n", osk_text);
        else
            fprintf(stderr, "[menu] keyboard (test): cancelled\n");
        osk_scripted = 0;
        InterlockedExchange(&osk_state, 0);
    }
    match_follow();
    if (open_)
    {
        build();
        if (sel[page] >= nrows)
            sel[page] = nrows - 1;
        if (sel[page] < 0)
            sel[page] = 0;
        if (nrows && !selectable(&rows[sel[page]]))
            move_sel(1);
    }
    return shot ? MENU_SHOT : 0;
}

/* ---- drawing ------------------------------------------------------------------------- */
static float text_w(const char *s, float size) { return ovl_text_w(size, ui_text(s)); }

/* The settings menu's colours and shapes: the game's own menus' (2026-12-22, the way ARCropolis' screens and the game's Options
 * look) - a light grey screen under a slanted blue band, square pale blue buttons with dark names, the chosen one striped with
 * white black-edged letters in an orange to yellow frame, a black help bar - drawn here, so it opens over a match too. */
#define AIR_(a) OVL_RGBA(look.air[0], look.air[1], look.air[2], (unsigned)(a))
#define INK look.ink
#define INK_SOFT look.ink_soft
#define EDGE look.edge
#define NIGHT OVL_RGBA(0, 0, 0, 255)
#define SNOW OVL_RGBA(226, 226, 226, 255)
#define FACE look.face
#define FACE_SIDE look.face_side
#define FACE_OVER look.face_over
#define SEA look.sea
#define SEA_LINE look.sea_line
#define SEA_INK look.sea_ink
#define SKY look.sky
#define SUN OVL_RGBA(255, 230, 24, 255)
/* a plate leaning right by lean, its colour from c0 to c1 */
static void plate(float x, float y, float w, float h, float lean, unsigned c0, unsigned c1)
{
    const float p[8] = {x + lean, y, x + w + lean, y, x + w, y + h, x, y + h};
    ovl_quad_grad(p, c0, c1);
}
/* letters with a black edge of e, heavier below, as the game's chosen buttons have */
static void edged(float x, float y, float size, float e, unsigned color, const char *t)
{
    static const signed char at[10][2] = {{-1, -1}, {0, -1}, {1, -1}, {-1, 0}, {1, 0}, {-1, 1}, {1, 1}, {0, 2}, {1, 2}, {-1, 2}};
    ovl_letter_shadow(0);
    for (int i = 0; i < 10; i++)
        ovl_text(x + e * (float)at[i][0], y + e * (float)at[i][1], size, NIGHT, t);
    ovl_text(x, y, size, color, t);
    ovl_letter_shadow(1);
}
/* seconds, for what moves by itself (GetTickCount64 steps 64 times a second: seen at 240 Hz) */
static double menu_secs(void)
{
    static LARGE_INTEGER f, t0;
    LARGE_INTEGER t;
    if (!f.QuadPart)
    {
        QueryPerformanceFrequency(&f);
        QueryPerformanceCounter(&t0);
    }
    QueryPerformanceCounter(&t);
    return (double)(t.QuadPart - t0.QuadPart) / (double)f.QuadPart;
}
static unsigned blend_rgb(const unsigned char a[3], const unsigned char b[3], float t, unsigned alpha)
{
    t = t < 0 ? 0 : t > 1 ? 1 : t;
    return OVL_RGBA((unsigned)((float)a[0] + ((float)b[0] - (float)a[0]) * t), (unsigned)((float)a[1] + ((float)b[1] - (float)a[1]) * t),
                    (unsigned)((float)a[2] + ((float)b[2] - (float)a[2]) * t), alpha);
}
/* The chosen button's frame, as the game's Options screen moves it (measured on a recording of it at 240 Hz): every 2/3 s a
 * yellow wave comes in at the left with a sharp front, crosses in a quarter of a second, and dies away through a dark orange. */
#define WAVE_S (2.0 / 3)
#define WAVE_ACROSS 0.38f   /* (how much of a wave the frame's width shows) */
static unsigned wave_color(float p)
{
    static const struct { float at; unsigned char c[3]; } K[] = {
        {0.000f, {255, 226, 0}}, {0.030f, {255, 240, 0}}, {0.125f, {255, 238, 0}}, {0.165f, {254, 215, 0}}, {0.215f, {246, 187, 0}},
        {0.265f, {219, 154, 0}}, {0.315f, {197, 122, 0}}, {0.365f, {180, 96, 0}}, {0.415f, {177, 80, 0}}, {0.490f, {187, 73, 0}},
        {0.565f, {204, 80, 0}}, {0.690f, {226, 95, 0}}, {0.920f, {226, 96, 0}}, {0.950f, {200, 90, 0}}, {0.975f, {177, 100, 0}}, {1.000f, {255, 226, 0}}};
    p -= floorf(p);
    int k = 0;
    while (k < (int)(sizeof K / sizeof *K) - 2 && p >= K[k + 1].at)
        k++;
    return blend_rgb(K[k].c, K[k + 1].c, (p - K[k].at) / (K[k + 1].at - K[k].at), 255);
}
static void wave_frame(float x, float y, float w, float h)
{
    enum { N = 40 };
    float now = (float)fmod(menu_secs() / WAVE_S, 1.0);
    unsigned c = wave_color(now);
    for (int i = 0; i < N; i++)
    {
        float a = x + w * (float)i / N, b = x + w * (float)(i + 1) / N;
        unsigned d = wave_color(now + 1 - WAVE_ACROSS * (float)(i + 1) / N);
        const float q[8] = {a, y, b, y, b, y + h, a, y + h};
        ovl_quad_grad(q, c, d);
        c = d;
    }
}
/* The band at the top, as the game's: shards that stay where they are, leaning far over, with light going through them from
 * left to right, in each a little out of step with the next. low0, low1: its height at the picture's left and right. */
static float band_light(double t, float x, float step)
{
    float a = (float)fmod(t / 1.6, 1.0), b = (float)fmod(t / 1.07, 1.0), c = (float)fmod(t / 6.4, 1.0), d = (float)fmod(t / 3.2, 1.0);
    return 0.40f + 0.15f * sinf(6.2831853f * (x / 2300 - a + step)) + 0.15f * sinf(6.2831853f * (x / 1560 - b + step * 2.3f))
           + 0.16f * sinf(6.2831853f * (x / 5200 - c + step * 1.6f)) + 0.17f * sinf(6.2831853f * (x / 4100 - d + step * 3.1f));
}
static void band_draw(float w, float up, float low0, float low1, float s, float in)
{
    const unsigned char *DARK = look.band_dark, *LIT = look.band_lit, *PEAK = look.band_peak;
    double t = menu_secs();
    unsigned al = (unsigned)(255 * in);
    float lean = 330 * s;
    const float back[8] = {0, up, w, up, w, up + low1, 0, up + low0};
    ovl_quad(back, blend_rgb(DARK, LIT, 0.3f, al));
    for (int layer = 0; layer < 2; layer++)
    { /* (the shards side by side, then narrow bright ones over them) */
        unsigned r = layer ? 77003u : 9176u;
        for (float x = -lean - 40 * s; x < w;)
        {
            r = r * 1103515245u + 12345u;
            float wide = (layer ? 26 + (float)(r >> 16 & 127) : 90 + (float)(r >> 16 & 255)) * s, skip = 0;
            r = r * 1103515245u + 12345u;
            float step = (float)(r >> 16 & 1023) / 1024;
            if (layer)
                skip = (120 + (float)(r >> 20 & 255) * 1.2f) * s;
            enum { N = 4 };
            for (int i = 0; i < N; i++)
            {
                float a = x + wide * (float)i / N, b = x + wide * (float)(i + 1) / N;
                float ya = up + low0 + (low1 - low0) * a / w, yb = up + low0 + (low1 - low0) * b / w;
                const float q[8] = {a + lean, up, b + lean, up, b, yb, a, ya};
                float la = band_light(t, a / s, step), lb = band_light(t, b / s, step);
                if (layer)
                {
                    la = (la - 0.45f) * 1.7f; lb = (lb - 0.45f) * 1.7f;
                    ovl_quad_grad(q, blend_rgb(LIT, PEAK, 1, la <= 0 ? 0 : (unsigned)((la > 1 ? 1 : la) * (float)al)), blend_rgb(LIT, PEAK, 1, lb <= 0 ? 0 : (unsigned)((lb > 1 ? 1 : lb) * (float)al)));
                }
                else
                    ovl_quad_grad(q, blend_rgb(DARK, LIT, la, al), blend_rgb(DARK, LIT, lb, al));
            }
            x += wide + skip;
        }
    }
}
/* The game's fighters behind it all, as on Smash 4's main menu (its motion measured on a recording): a crowd standing on a
 * floor that mirrors them, each a shape of one solid colour turned to the picture, and a camera flying through it that turns
 * slowly to one side and the other - so they grow, sweep past and are gone at the sides, the far ones pale. The crowd has no
 * end: who stands on a square of the floor comes from the square's number, and from one drawn anew each time the menu opens.
 * A fighter is about 1 high. */
#define CROWD_CELL 2.1f
#define CROWD_FAR 12.0f
#define CROWD_SPEED 1.5
#define CROWD_EYE 0.38f    /* (the camera's height) */
#define CROWD_LENS 1.15f   /* (a height of 1 at a distance of 1, in picture heights) */
typedef struct { float x, z; unsigned r; int who; } Stander;
static int stander_cmp(const void *a, const void *b)
{
    float p = ((const Stander *)a)->z, q = ((const Stander *)b)->z;
    return (p < q) - (p > q);
}
static unsigned crowd_seed;
static unsigned short crowd_who[512]; /* (the fighters, shuffled) */
static unsigned crowd_next(unsigned *r)
{
    *r ^= *r << 13;
    *r ^= *r >> 17;
    return *r ^= *r << 5;
}
static int crowd_row = 1; /* (how many fighters on the next row of squares starts) */
static void crowd_shuffle(int n)
{
    unsigned r = crowd_seed;
    int best = 0;
    for (int row = 1; row < n; row++) /* (the one that keeps two of the same furthest apart) */
    {
        int closest = 1 << 30;
        for (int z = 0; z <= 24; z++)
            for (int x = -24; x <= 24; x++)
                if ((z || x > 0) && (x + z * row) % n == 0 && x * x + z * z < closest)
                    closest = x * x + z * z;
        if (closest > best)
        {
            best = closest;
            crowd_row = row;
        }
    }
    for (int i = 0; i < n; i++)
        crowd_who[i] = (unsigned short)i;
    for (int i = n - 1; i > 0; i--)
    {
        int j = (int)(crowd_next(&r) % (unsigned)(i + 1));
        unsigned short k = crowd_who[i];
        crowd_who[i] = crowd_who[j];
        crowd_who[j] = k;
    }
}
static unsigned square_number(int x, int z)
{
    unsigned r = (unsigned)x * 0x9E3779B1u ^ (unsigned)z * 0x85EBCA77u ^ crowd_seed;
    r = (r ^ r >> 15) * 0x2C1B3C6Du;
    r = (r ^ r >> 12) * 0x297A2D39u;
    return r ^ r >> 15;
}
static void parade_draw(float w, float h, float s, float in)
{
    static const unsigned char INKS[6][3] = {{235, 124, 130}, {118, 221, 143}, {148, 134, 226}, {98, 202, 212}, {236, 200, 104}, {196, 126, 218}};
    const unsigned char *AIR = look.air;
    static double cam_x, cam_z, last;
    static int shuffled;
    static Stander them[1024];
    int sw = 0, sh = 0, n = ovl_shapes(-1, &sw, &sh), count = 0;
    (void)s;
    if (n < 1)
        return;
    if (n > (int)(sizeof crowd_who / sizeof *crowd_who))
        n = (int)(sizeof crowd_who / sizeof *crowd_who);
    double t = menu_secs(), dt = t - last;
    last = t;
    if (!crowd_seed || dt > 1)
    { /* (opened: another crowd, from another place) */
        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        unsigned r = (unsigned)now.QuadPart * 0x9E3779B1u ^ (unsigned)(now.QuadPart >> 32) ^ crowd_seed;
        crowd_seed = r ? r : 1;
        for (int i = 0; i < 4; i++)
            crowd_next(&crowd_seed);
        cam_x = (double)(crowd_seed & 1023) * CROWD_CELL;
        cam_z = (double)(crowd_seed >> 10 & 1023) * CROWD_CELL;
        shuffled = 0;
    }
    if (shuffled != n)
        crowd_shuffle(shuffled = n);
    double yaw = 0.62 * sin(t * 6.283185307 / 23) + 0.24 * sin(t * 6.283185307 / 9.7);
    if (dt > 0 && dt < 0.25)
    { /* (closed for a while: it goes on from where it was) */
        cam_x += sin(yaw) * CROWD_SPEED * dt;
        cam_z += cos(yaw) * CROWD_SPEED * dt;
    }
    float co = (float)cos(yaw), si = (float)sin(yaw), aside = w / h / 2 / CROWD_LENS;
    int cx = (int)floor(cam_x / CROWD_CELL), cz = (int)floor(cam_z / CROWD_CELL), reach = (int)(CROWD_FAR * sqrtf(1 + aside * aside) / CROWD_CELL) + 2;
    for (int gz = cz - reach; gz <= cz + reach; gz++)
        for (int gx = cx - reach; gx <= cx + reach; gx++)
        {
            unsigned r = square_number(gx, gz);
            if ((r & 7) < 2 || count == (int)(sizeof them / sizeof *them)) /* (a quarter of the squares are empty) */
                continue;
            float dx = (float)(((double)gx + 0.15 + 0.7 * (double)(r >> 8 & 255) / 255) * CROWD_CELL - cam_x);
            float dz = (float)(((double)gz + 0.15 + 0.7 * (double)(r >> 16 & 255) / 255) * CROWD_CELL - cam_z);
            float x = dx * co - dz * si, z = dx * si + dz * co;
            if (z < 0.35f || z > CROWD_FAR || fabsf(x) > z * aside + 1.3f)
                continue;
            int who = (gx + gz * crowd_row) % n; /* (nobody twice near each other) */
            them[count++] = (Stander){x, z, r, crowd_who[who < 0 ? who + n : who]};
        }
    qsort(them, (size_t)count, sizeof *them, stander_cmp); /* (the far ones first) */
    for (int k = 0; k < count; k++)
    {
        const Stander *f = &them[k];
        ovl_shapes(f->who, &sw, &sh);
        float unit = CROWD_LENS * h / f->z, tall = sqrtf((float)sh / 260), dh = unit * tall, dw = dh * (float)sw / (float)sh;
        float x = w / 2 + f->x * unit - dw / 2, feet = h * 0.46f + CROWD_EYE * unit;
        if (x > w || x + dw < 0)
            continue;
        float pale = (f->z - 2.5f) / (CROWD_FAR - 2.5f), seen = (CROWD_FAR - f->z) / 2; /* (into the air with distance) */
        float solid = (f->z - 0.42f) / 0.95f; /* (and into dots, fewer and fewer, when it comes up to the camera) */
        solid = solid > 1 ? 1 : solid;
        seen = (seen > 1 ? 1 : seen) * in;
        const unsigned char *c = INKS[(f->r >> 24) % 6];
        pale = pale < 0 ? 0 : pale * 0.8f;
        unsigned ink = blend_rgb(c, AIR, pale, (unsigned)(255 * seen));
        ovl_shape(f->who, x, feet + dh * 0.98f, dw, -dh * 0.98f, blend_rgb(c, AIR, pale, (unsigned)(105 * seen)), blend_rgb(c, AIR, pale, 0), solid);
        ovl_shape(f->who, x, feet - dh, dw, dh, ink, ink, solid);
    }
}
/* a square button's face; sel: the cursor is on it (a wave goes along its frame, as the game's), over: the pointer is */
static void pill(float x, float y, float w, float h, float s, int sel, int over)
{
    if (!sel)
    {
        ovl_rect(x + 3 * s, y + 3 * s, w, h, OVL_RGBA(0, 0, 0, 34));
        ovl_rect(x, y, w, h, EDGE);
        ovl_rect(x + 3 * s, y + 3 * s, w - 6 * s, h - 6 * s, over ? FACE_OVER : FACE);
        return;
    }
    float f = 5 * s, b = 4 * s;
    wave_frame(x - f, y - f, w + 2 * f, h + 2 * f);
    ovl_rect(x, y, w, h, NIGHT);
    x += b; y += b; w -= 2 * b; h -= 2 * b;
    ovl_rect(x, y, w, h, SEA);
    for (float a = x; a + 6 * s + h * 0.5f < x + w; a += 13 * s)
        plate(a, y, 6 * s, h, h * 0.5f, SEA_LINE, SEA_LINE);
}
/* a button's name in the middle of it */
static void pill_text(float x, float y, float w, float h, float size, float s, int sel, const char *t)
{
    ovl_game_font(1);
    float tx = x + (w - ovl_text_w(size, t)) / 2, ty = y + (h - size) / 2;
    if (sel)
        edged(tx, ty, size, 2 * s, SNOW, t);
    else
        ovl_text(tx, ty, size, INK, t);
    ovl_game_font(2);
}
/* text wrapped to a width in pixels at a letter size */
static void wrap_w(const char *text, float size, float width, char *out, size_t cap)
{
    int cols = (int)(width / (size * 0.36f));
    for (;;)
    {
        ui_wrap(ui_text(text), cols, out, cap);
        if (cols <= 20 || ovl_text_w(size, out) <= width)
            return;
        cols -= 2;
    }
}

static void wrap(const char *s, int cols, char *out, size_t size) {
    ui_wrap(ui_text(s), cols, out, size);
}

static void box(float x, float y, float w, float h, float s)
{
    ovl_rect(x - 4 * s, y - 4 * s, w + 8 * s, h + 8 * s, look.look == LOOK_DARK ? EDGE : AIR_(255));
    ovl_rect(x, y, w, h, OVL_RGBA(14, 18, 21, 250));
}

/* The message showing now (its time starting at the first look), or 0. */
static int toast_now(char *t, size_t size)
{
    ULONGLONG now = GetTickCount64();
    AcquireSRWLockExclusive(&toast_lock);
    if (toast_until == 1)
        toast_until = now + toast_ms;
    int show = toast_until && now < toast_until;
    snprintf(t, size, "%s", ui_text(toast));
    ReleaseSRWLockExclusive(&toast_lock);
    return show;
}

/* A question or an editor over the menu: the menu dimmed, the box lighter and solid. */
static void modal_box(float w, float h, float x, float y, float bw, float bh, float s)
{
    nhits = 0; /* (what is behind it can't be pointed at) */
    ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, 120));
    box(x, y, bw, bh, s);
    plate(x + 30 * s, y - 10 * s, 150 * s, 14 * s, 8 * s, SKY, SEA);
}

/* ---- the wait before the first picture: the shaders are prepared --------------------------------------
 * A game started without the launcher (or after a new graphics driver) prepares them itself: what is done, about how long it still
 * takes, and, when it failed, why, with a way on. The texts are the launchers' (OpenSmash.Core/ShaderGate.cs). */
static ShaderPrep wait_p;
static int wait_sel, wait_failed, wait_choice;   /* wait_sel -1: none (while it runs, until a direction is pressed: A alone must not quit) */
static u64 wait_held;
enum { WAIT_QUIT = 3 };
static const char *const WAIT_NAMES[] = {"", "Try again", "Play anyway", "Quit the game"};

static int wait_buttons(int id[3])
{
    int n = 0;
    if (wait_p.state == SHADERS_FAILED)
        id[n++] = MENU_WAIT_AGAIN;
    if (n && wait_p.tries >= 2)
        id[n++] = MENU_WAIT_ANYWAY;
    id[n++] = WAIT_QUIT;
    return n;
}

static void quit_now(void)
{
    fprintf(stderr, "[menu] quit\n");
    { void perf_session_clean_exit(void); perf_session_clean_exit(); }   /* (a clean end: debug_perf_session.c) */
    gfx_closing();
    { void pad_power_off(void); pad_power_off(); }   /* (Switch 1 controllers on Bluetooth: asleep) */
    fflush(stderr);
    ExitProcess(0);
}

int menu_shader_wait(const ShaderPrep *p)
{
    int chosen = wait_choice, id[3], before = wait_buttons(id);
    wait_choice = 0;
    if (!p || (p->state != SHADERS_RUNNING && p->state != SHADERS_FAILED))   /* (ready: over, also when the caller forgets to say so) */
    {
        if (wait_on)
        {
            q_tail = q_head;
            nhits = 0;
            releasing = 1; /* (the button that chose is not the game's first press) */
        }
        wait_on = 0;
        return chosen;
    }
    int first = !wait_on;
    wait_failed = p->state == SHADERS_FAILED;
    wait_p = *p;
    if (first || wait_buttons(id) != before)
    { /* (other buttons: what is still held or queued from before chooses none of them) */
        wait_sel = wait_failed ? 0 : -1;
        wait_held = ~0ull;
        q_tail = q_head;
        nhits = 0;
    }
    wait_on = 1;
    return chosen;
}

static void wait_choose(int i)
{
    int id[3], n = wait_buttons(id);
    if (i < 0 || i >= n || wait_choice)
        return;
    if (id[i] == WAIT_QUIT)
        quit_now();
    wait_choice = id[i];
}

/* (menu_frame, instead of all the rest) nb: the pads' buttons now */
static void wait_input(u64 nb)
{
    int id[3], n = wait_buttons(id);
    if (InterlockedExchange(&mouse_moved, 0))
    {
        const Hit *t = hit_at(NULL);
        if (t && t->a < n)
            wait_sel = t->a;
    }
    int step = 0, enter = 0;
    while (q_tail != q_head)
    {
        LONG v = q[q_tail & 63];
        InterlockedIncrement(&q_tail);
        if (v == MENU_MOUSE_LEFT)
        {
            const Hit *t = hit_at(NULL);
            if (t)
                wait_choose(t->a);
        }
        else if (v == MENU_KEY_LEFT || v == MENU_KEY_UP || v == MENU_KEY_SHIFT_TAB)
            step--;
        else if (v == MENU_KEY_RIGHT || v == MENU_KEY_DOWN || v == MENU_KEY_TAB)
            step++;
        else if (v == MENU_KEY_ENTER)
            enter = 1;
    }
    u64 pressed = nb & ~wait_held;
    wait_held = nb;
    step += ((pressed & (NB_RIGHT | NB_DOWN)) != 0) - ((pressed & (NB_LEFT | NB_UP)) != 0);
    if (step)
        wait_sel = wait_sel < 0 ? 0 : (wait_sel + n + (step > 0 ? 1 : -1)) % n;
    if (enter || pressed & NB_A)
        wait_choose(wait_sel);
}

/* fmt with {0} and {1} in it (the launchers' texts), translated */
static void wait_fill(char *out, size_t size, const char *fmt, int a, int b)
{
    size_t n = 0;
    out[0] = 0;
    for (const char *p = ui_text(fmt); *p && n + 1 < size;)
    {
        if (p[0] == '{' && (p[1] == '0' || p[1] == '1') && p[2] == '}')
        {
            int k = snprintf(out + n, size - n, "%d", p[1] == '0' ? a : b);
            n += k > 0 && (size_t)k < size - n ? (size_t)k : 0;
            p += 3;
        }
        else
            out[n++] = *p++;
    }
    out[n] = 0;
}

/* the buttons side by side; one alone as wide as one of three */
static void wait_row(const int *id, int n, float ix, float by, float iw, float s)
{
    const unsigned WHITE = OVL_RGBA(240, 240, 245, 255);
    float gap = 20 * s, b = n > 1 ? (iw - gap * (float)(n - 1)) / (float)n : iw / 3;
    if (n == 1)
        ix += (iw - b) / 2;
    for (int i = 0; i < n; i++)
    {
        float bx = ix + (float)i * (b + gap), size = 28 * s, tw = text_w(WAIT_NAMES[id[i]], size);
        const Hit *over = hit_add(bx, by, b, 60 * s, HIT_ROW, i, 0);
        if (tw > b - 20 * s)
            size *= (b - 20 * s) / tw, tw = b - 20 * s;
        ovl_rect(bx, by, b, 60 * s, i == wait_sel ? OVL_RGBA(225, 60, 60, 255) : hit_at(NULL) == over ? OVL_RGBA(55, 62, 90, 255) : OVL_RGBA(40, 45, 62, 255));
        ovl_text(bx + (b - tw) / 2, by + (60 * s - size) / 2, size, WHITE, ui_text(WAIT_NAMES[id[i]]));
    }
}

static void wait_draw(float w, float h)
{
    const unsigned WHITE = OVL_RGBA(240, 240, 245, 255), GREY = OVL_RGBA(150, 155, 170, 255);
    float s = h / 1080.0f, bw = 1240 * s, bh = wait_failed ? 470 * s : 350 * s;
    nhits = 0;
    draw_w = w;
    draw_h = h;
    if (bw > w * 0.94f)
        bw = w * 0.94f;
    float x = (w - bw) / 2, y = (h - bh) / 2, ix = x + 40 * s, iw = bw - 80 * s;
    char t[900];
    int id[3], n = wait_buttons(id), cols = (int)(iw / (14 * s));
    ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, 255));
    box(x, y, bw, bh, s);
    if (!wait_failed)
    {
        double done = wait_p.total > 0 ? (double)wait_p.done / wait_p.total : 0;
        done = done < 0 ? 0 : done > 1 ? 1 : done;
        ovl_text(ix, y + 34 * s, 44 * s, WHITE, ui_text("PREPARING SHADERS"));
        if (wait_p.total > 0)
        {
            snprintf(t, sizeof t, "%d %%", (int)(done * 100));
            ovl_text(ix + iw - text_w(t, 44 * s), y + 34 * s, 44 * s, WHITE, t);
        }
        ovl_rect(ix, y + 110 * s, iw, 18 * s, OVL_RGBA(40, 45, 62, 255));
        ovl_rect(ix, y + 110 * s, iw * (float)done, 18 * s, OVL_RGBA(225, 60, 60, 255));
        ovl_text(ix, y + 154 * s, 28 * s, WHITE, ui_text("The game starts by itself when they are done."));
        int left = wait_p.left_s, min = (left + 59) / 60;
        if (left >= 0)
        { /* (as ShaderGate.Left) */
            if (left < 60)
                snprintf(t, sizeof t, "%s", ui_text("less than a minute left"));
            else if (min < 60)
                wait_fill(t, sizeof t, "about {0} min left", min, 0);
            else
                wait_fill(t, sizeof t, "about {0} h {1} min left", (left + 30) / 3600, (left + 30) / 60 % 60);
            ovl_text(ix, y + 196 * s, 28 * s, GREY, t);
        }
        wait_row(id, n, ix, y + bh - 92 * s, iw, s);
        return;
    }
    static const struct { const char *code, *text; } CAUSES[] = {
        {"disk_full", "The disk is full. Free some space, then press Try again. What is done is kept."},
        {"driver", "The graphics driver stopped while it prepared the shaders. Update the driver or restart the PC, then press Try again."},
        {"program", "The preparation could not start: a file of OpenSmash is missing or blocked. Press Try again, or run the update again."},
        {"no_vulkan", "No graphics card with Vulkan was found. Update the graphics driver, then press Try again."}};
    const char *cause = "The preparation of the shaders stopped. Press Try again: it goes on where it stopped.";
    for (u32 i = 0; i < sizeof CAUSES / sizeof *CAUSES; i++)
        if (!strcmp(wait_p.code, CAUSES[i].code))
            cause = CAUSES[i].text;
    ovl_text(ix, y + 34 * s, 40 * s, WHITE, ui_text("The shaders could not be prepared."));
    wrap(cause, cols, t, sizeof t);
    float ty = ovl_text(ix, y + 104 * s, 28 * s, WHITE, t) + 14 * s;
    if (wait_p.why[0])
    {
        ui_wrap(wait_p.why, (int)(iw / (12 * s)), t, sizeof t);
        ty = ovl_text(ix, ty, 24 * s, GREY, t) + 14 * s;
    }
    if (n == 3)
    {
        wrap("Play anyway: missing shaders are made on the loading screens, which take longer then.", cols, t, sizeof t);
        ovl_text(ix, ty, 28 * s, GREY, t);
    }
    wait_row(id, n, ix, y + bh - 92 * s, iw, s);
}

static void draw_toast(float w, float h, float s)
{
    char t[480];
    if (!toast_now(t, sizeof t))
        return;
    float size = 28 * s;
    char lines[600];
    wrap(t, (int)((w - 96 * s) / (size / 2)), lines, sizeof lines);
    float widest = 0;
    int n = 0;
    for (const char *at = lines; at; n++)
    {
        const char *nl = strchr(at, '\n');
        char line[600];
        snprintf(line, sizeof line, "%.*s", nl ? (int)(nl - at) : (int)strlen(at), at);
        float lw = text_w(line, size);
        widest = lw > widest ? lw : widest;
        at = nl ? nl + 1 : NULL;
    }
    float tw = widest + 48 * s, th = (float)n * size + 28 * s;
    float x = (w - tw) / 2, y = h - th - 40 * s;
    box(x, y, tw, th, s);
    ovl_text(x + 24 * s, y + 14 * s, size, OVL_RGBA(240, 240, 240, 255), lines);
}

/* menu_corner's button: from the character select's title to the right, as wide as its text. */
static void draw_corner(float w, float s)
{
    char t[240];
    if (!corner_on)
        return;
    AcquireSRWLockExclusive(&toast_lock);
    snprintf(t, sizeof t, "%s", corner);
    ReleaseSRWLockExclusive(&toast_lock);
    float size = 36 * s, pad = 26 * s, most = CORNER_MOST * s - 2 * pad, tw = text_w(t, size);
    if (tw > most)
    {
        size *= most / tw;
        tw = most;
    }
    float x = w / 2 + CORNER_X * s, y = CORNER_Y * s, bw = tw + 2 * pad, bh = CORNER_H * s;
    int lit = corner_lit;
    InterlockedExchange(&corner_w, (LONG)(bw / s + 0.5f));
    ovl_rect(x, y, bw, bh, lit ? OVL_RGBA(225, 60, 60, 255) : OVL_RGBA(40, 45, 62, 255));
    ovl_rect(x, y + bh - 4 * s, bw, 4 * s, lit ? OVL_RGBA(255, 150, 150, 255) : OVL_RGBA(78, 84, 110, 255));
    ovl_text(x + pad, y + (bh - 4 * s - size) / 2, size, OVL_RGBA(240, 240, 245, 255), t);
}

static void mouse_button(float x, float y, float bw, float bh, float size, float s, int kind, unsigned color, const char *text)
{
    const Hit *t = hit_add(x, y, bw, bh, kind, 0, 0);
    (void)color;
    pill(x, y, bw, bh, s, 0, hit_at(NULL) == t);
    pill_text(x, y, bw, bh, size, s, 0, ui_text(text));
}

/* A pad button's picture (L, R beside the tabs: they switch the pages), and the pointer's too. */
static void button_icon(float x, float y, float bw, float bh, float s, int kind, const char *text)
{
    const Hit *t = hit_add(x, y, bw, bh, kind, 0, 0);
    ovl_round(x, y, bw, bh, 10 * s, OVL_RGBA(31, 42, 47, 255), OVL_RGBA(31, 42, 47, 255));
    if (hit_at(NULL) == t)
        ovl_round(x + 3 * s, y + 3 * s, bw - 6 * s, bh - 6 * s, 8 * s, SEA, SEA);
    float size = 30 * s;
    ovl_text(x + (bw - text_w(text, size)) / 2, y + (bh - size) / 2, size, OVL_RGBA(240, 240, 245, 255), text);
}

/* Restart game, Quit game: under every page's rows (on: the cursor is on it). */
static void foot_button(float x, float y, float bw, float bh, float s, int kind, int on, const char *text)
{
    const Hit *t = hit_add(x, y, bw, bh, kind, 0, 0);
    pill(x, y, bw, bh, s, on, hit_at(NULL) == t);
    float size = 26 * s;
    pill_text(x, y, bw, bh, size, s, on, ui_text(text));
}

/* `s` wrapped to cols columns, at most `lines` lines (the last one ending "..." when cut). Returns the lines. */
static int news_wrap(const char *src, int cols, int lines, char *out, size_t size)
{
    ui_wrap(src, cols, out, size);
    int n = 1;
    for (char *p = out; *p; p++)
        if (*p == '\n' && ++n > lines)
        {
            *p = 0;
            n = lines;
            size_t k = strlen(out);
            if (k + 3 < size)
                memcpy(out + k, "...", 4);
            break;
        }
    return out[0] ? n : 0;
}

/* The news window, full screen over the game (the launcher's NEWS page's look): the post's card as the launcher drew it
 * (OpenSmash.Core/NewsExport.cs), else the same layout in the game's letters. Laid out in the card's pixels (16:9 at the
 * monitor's size; without a card 1920 x 1080), scaled to fit the window, the rest of the window as dark as the card's
 * background. */
static float news_k, news_ox, news_oy;

/* Opened by hand (Y), the window slides down from the top, where the tab hangs. */
#define NEWS_SLIDE_MS 300
#define NEWS_SEL_MS 160 /* a button's look moving to chosen or back */

/* The close's curve: eased in and out, so its last frames are slow and the edge leaves the screen without a jump. */
static float news_close_ease(float u)
{
    u = u < 0 ? 0 : u > 1 ? 1 : u;
    return u * u * (3 - 2 * u);
}
/* How far through the close a slide of sl is (the curve has no simple inverse: halved twenty times). */
static float news_close_from(float sl)
{
    float lo = 0, hi = 1;
    for (int i = 0; i < 20; i++)
    {
        float m = (lo + hi) / 2;
        if (1 - news_close_ease(m) > sl)
            lo = m;
        else
            hi = m;
    }
    return lo;
}

/* How far the slide has got, 0..1 (1: in place; always 1 for the start popup), eased in and out. Closing by hand, the window
 * slides back up the way it came, from where it is, so the tab (riding its bottom edge) ends at rest. */
static float news_slide(void)
{
    if (!news_by_hand)
        return 1;
    if (news_closing)
    {
        float u = news_close_u0 + (float)(GetTickCount64() - news_closing) / NEWS_SLIDE_MS;
        return u >= 1 ? 0 : 1 - news_close_ease(u);
    }
    float t = (float)(GetTickCount64() - news_opened) / NEWS_SLIDE_MS;
    return t >= 1 ? 1 : news_close_ease(t); /* (the close's curve: no fast first frames, the tab rides along smoothly) */
}

/* The post (its card, words and buttons) over the drawer, 0..1: gone in the first 40% of a close, up after 40% of an
 * open (by hand only: the start popup fades from black instead). */
static float news_content_alpha(void)
{
    if (!news_by_hand)
        return 1;
    float a;
    if (news_closing)
        a = 1 - (news_close_u0 + (float)(GetTickCount64() - news_closing) / NEWS_SLIDE_MS) / 0.4f;
    else
        a = ((float)(GetTickCount64() - news_opened) / NEWS_SLIDE_MS - 0.4f) / 0.6f;
    return a < 0 ? 0 : a > 1 ? 1 : a;
}
static void news_tab_draw(float w, float h, float s, float yoff);

/* The close is over: a by-hand window when it has slid out, the start popup when its fade and the black's are done. */
static int news_close_done(void)
{
    ULONGLONG t = GetTickCount64() - news_closing;
    if (news_by_hand)
        return t >= (ULONGLONG)((1 - news_close_u0) * NEWS_SLIDE_MS);
    return t >= NEWS_OUT_MS + NEWS_BACK_MS;
}

/* A slanted button's corners on the window (r: x, y, w, h, slant in the card's pixels), grown by `grow` screen pixels all
 * round: top left, top right, bottom right, bottom left. */
static void news_corners(const float *r, float grow, float p[8])
{
    float x = news_ox + r[0] * news_k - grow, y = news_oy + r[1] * news_k - grow, w = r[2] * news_k + 2 * grow, h = r[3] * news_k + 2 * grow,
          cut = r[4] * news_k;
    float c[8] = {x + cut, y, x + w, y, x + w - cut, y + h, x, y + h};
    memcpy(p, c, sizeof c);
}

static void news_para(const float *r, float grow, unsigned color)
{
    float p[8];
    news_corners(r, grow, p);
    ovl_quad_soft(p, color);
}

static float news_in_alpha(void)
{
    if (news_by_hand)
        return 0; /* (slid in: no black) */
    ULONGLONG t = GetTickCount64() - news_opened;
    const ULONGLONG HOLD = 150, FADE = 650;
    if (t >= HOLD + FADE)
        return 0;
    float a = t <= HOLD ? 1 : 1 - (float)(t - HOLD) / FADE;
    return a * a * (3 - 2 * a); /* (eased) */
}

/* The black over the window (the start popup's): a moment black as it comes, then the post comes up; closing, the post
 * to black (from where the fade-in had got to, so it never brightens). */
static float news_black(void)
{
    if (news_by_hand)
        return 0; /* (it slides: no black) */
    if (news_closing)
    {
        float a = (float)(GetTickCount64() - news_closing) / NEWS_OUT_MS;
        a = a > 1 ? 1 : a;
        a = a * a * (3 - 2 * a);
        return news_close_a0 + (1 - news_close_a0) * a;
    }
    return news_in_alpha();
}
static void news_fade(float w, float h)
{
    float a = news_black();
    if (a > 0)
        ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, (unsigned)(a * 255)));
}

/* ---- shapes and pictures for the news window and its tab ---- */
static float news_ease(float u)
{
    u = u < 0 ? 0 : u > 1 ? 1 : u;
    return u * u * (3 - 2 * u);
}
/* c0 to c1 (r, g, b) by t, alpha a (0..1) */
static unsigned news_mix(const float c0[3], const float c1[3], float t, float a)
{
    a = a < 0 ? 0 : a > 1 ? 1 : a;
    return OVL_RGBA((unsigned)(c0[0] + (c1[0] - c0[0]) * t + 0.5f), (unsigned)(c0[1] + (c1[1] - c0[1]) * t + 0.5f),
                    (unsigned)(c0[2] + (c1[2] - c0[2]) * t + 0.5f), (unsigned)(a * 255 + 0.5f));
}
static unsigned news_rgb(unsigned r, unsigned g, unsigned b, float a) { const float c[3] = {(float)r, (float)g, (float)b}; return news_mix(c, c, 0, a); }

/* A line from (x0, y0) to (x1, y1), t thick, its ends grown by t / 2 (the strokes of a letter meet without gaps). */
static void tab_stroke(float x0, float y0, float x1, float y1, float t, unsigned color)
{
    float dx = x1 - x0, dy = y1 - y0, len = sqrtf(dx * dx + dy * dy);
    if (len <= 0)
        return;
    dx /= len;
    dy /= len;
    float h = t / 2, nx = -dy * h, ny = dx * h;
    x0 -= dx * h, y0 -= dy * h, x1 += dx * h, y1 += dy * h;
    float q[8] = {x0 + nx, y0 + ny, x1 + nx, y1 + ny, x1 - nx, y1 - ny, x0 - nx, y0 - ny};
    ovl_quad(q, color);
}

/* A slice of a disc, angles a0..a1 (radians, y down), as a fan of quads (no overlaps: right with see-through colours). */
static void tab_pie(float cx, float cy, float r, float a0, float a1, unsigned color)
{
    int n = (int)((a1 - a0) / 6.2831853f * 32) + 1;
    n += n & 1;
    for (int i = 0; i < n; i += 2)
    { /* (two slices a quad) */
        float b0 = a0 + (a1 - a0) * (float)i / n, b1 = a0 + (a1 - a0) * (float)(i + 1) / n, b2 = a0 + (a1 - a0) * (float)(i + 2) / n;
        float q[8] = {cx, cy, cx + r * cosf(b0), cy + r * sinf(b0), cx + r * cosf(b1), cy + r * sinf(b1), cx + r * cosf(b2), cy + r * sinf(b2)};
        ovl_quad(q, color);
    }
}
static void tab_circle(float cx, float cy, float r, unsigned color) { tab_pie(cx, cy, r, 0, 6.2831853f, color); }

/* A ring: radius r through its middle, t thick. */
static void tab_ring(float cx, float cy, float r, float t, unsigned color)
{
    enum { N = 32 };
    float r0 = r - t / 2, r1 = r + t / 2;
    for (int i = 0; i < N; i++)
    {
        float a0 = 6.2831853f * (float)i / N, a1 = 6.2831853f * (float)(i + 1) / N;
        float q[8] = {cx + r1 * cosf(a0), cy + r1 * sinf(a0), cx + r1 * cosf(a1), cy + r1 * sinf(a1), cx + r0 * cosf(a1), cy + r0 * sinf(a1),
                      cx + r0 * cosf(a0), cy + r0 * sinf(a0)};
        ovl_quad(q, color);
    }
}

/* A rectangle with round corners (rad), in pieces that do not overlap. */
static void tab_rrect(float x, float y, float w, float h, float rad, unsigned color)
{
    const float PI = 3.1415927f;
    ovl_rect(x + rad, y, w - 2 * rad, h, color);
    ovl_rect(x, y + rad, rad, h - 2 * rad, color);
    ovl_rect(x + w - rad, y + rad, rad, h - 2 * rad, color);
    tab_pie(x + rad, y + rad, rad, PI, 1.5f * PI, color);
    tab_pie(x + w - rad, y + rad, rad, 1.5f * PI, 2 * PI, color);
    tab_pie(x + w - rad, y + h - rad, rad, 0, 0.5f * PI, color);
    tab_pie(x + rad, y + h - rad, rad, 0.5f * PI, PI, color);
}

/* A thick arc around (cx, cy) - radius r through its middle, t thick, angles a0..a1 - turned by rot about (ox, oy), its ends round. */
static void tab_arc(float ox, float oy, float rot, float cx, float cy, float r, float t, float a0, float a1, unsigned color)
{
    enum { N = 14 };
    float cr = cosf(rot), sr = sinf(rot), p[N + 1][2][2];
    for (int i = 0; i <= N; i++)
    {
        float a = a0 + (a1 - a0) * (float)i / N;
        for (int k = 0; k < 2; k++)
        {
            float rr = r + (k ? t / 2 : -t / 2), x = cx + rr * cosf(a), y = cy + rr * sinf(a);
            p[i][k][0] = ox + x * cr - y * sr;
            p[i][k][1] = oy + x * sr + y * cr;
        }
    }
    for (int i = 0; i < N; i++)
    {
        float q[8] = {p[i][1][0], p[i][1][1], p[i + 1][1][0], p[i + 1][1][1], p[i + 1][0][0], p[i + 1][0][1], p[i][0][0], p[i][0][1]};
        ovl_quad(q, color);
    }
    for (int e = 0; e < 2; e++)
    { /* (the round ends) */
        float *a = p[e ? N : 0][0], *b = p[e ? N : 0][1];
        tab_circle((a[0] + b[0]) / 2, (a[1] + b[1]) / 2, t / 2, color);
    }
}

/* The post's small pictures (the launcher's words and letters: gpu_news.h NEWS_PIC_*), when it has this one. */
static int news_has_pic(const NewsPost *p, int pic)
{
#ifdef __APPLE__
    (void)p;
    (void)pic;
    return 0; /* (the Metal overlay draws no picture yet) */
#else
    return p && p->rgba && p->pics >> pic & 1;
#endif
}
/* The pictures' alpha (0..1): they are drawn over the shapes, so over a black that fades out over them too. */
static float news_pic_alpha = 1;
static unsigned news_pic_tint(unsigned color) { return (color & 0xFFFFFFu) | (unsigned)((float)(color >> 24) * news_pic_alpha + 0.5f) << 24; }
/* One of them over the shapes, f screen pixels a picture pixel: its left at x, its middle at cy, tinted. Returns its width. */
static float news_pic(const NewsPost *p, int pic, float x, float cy, float f, unsigned color)
{
    const float *r = p->pic[pic];
    color = news_pic_tint(color);
    ovl_image_tint(p->rgba, p->w, p->h, p->version, r[0], r[1], r[2], r[3], x, cy - r[3] * f / 2, r[2] * f, r[3] * f, color, 1);
    return r[2] * f;
}
/* A pad button's letter centred on (cx, cy), `size` its font size on the screen: the launcher's letter picture (drawn at
 * font_u units: f screen pixels a picture pixel, u screen pixels a unit), else the game's letters. */
static void news_letter(const NewsPost *p, int pic, const char *text, float cx, float cy, float size, float font_u, float f, float u, unsigned color)
{
    if (news_has_pic(p, pic))
    {
        const float *r = p->pic[pic];
        float z = size / (font_u * u), dw = r[2] * f * z, dh = r[3] * f * z;
        ovl_image_tint(p->rgba, p->w, p->h, p->version, r[0], r[1], r[2], r[3], cx - dw / 2, cy - dh / 2, dw, dh, news_pic_tint(color), 1);
    }
    else
        ovl_text(cx - text_w(text, size) / 2, cy - size / 2, size, color, text);
}
#define NEWS_LETTER_Y_U 24.8f /* (the launcher's letter.Y / letter.X: Segoe UI Black at 24.8 units; letter.A at 15) */
#define NEWS_LETTER_A_U 15.0f

/* The pad pressed last, for its button pictures: 0 GameCube, 1 Switch (or any other), 2 Xbox, 3 PlayStation, 4 the keyboard
 * (key: its key for Y). xbox_labels: an Xbox pad set to labels (its Y is the game's Y). */
enum { PADK_GC, PADK_SWITCH, PADK_XBOX, PADK_PS, PADK_KEYS };
static int news_pad_kind(int *xbox_labels, char *key, size_t key_size)
{
    int slot = glyph_slot >= 0 && pads[glyph_slot].connected ? glyph_slot : -1;
    for (int i = 0; slot < 0 && glyph_slot != -2 && i < PAD_SLOTS; i++)
        if (pads[i].connected)
            slot = i;
    *xbox_labels = 0;
    if ((slot < 0 || glyph_slot == -2) && pad_keyboard_slot() >= 0)
    {
        char names[64] = "";
        int i = pad_key_index("Y");
        if (i >= 0)
            pad_key_names(i, names, sizeof names);
        snprintf(key, key_size, "%.*s", (int)strcspn(names, ","), names);
        if (!key[0] || !_stricmp(key, "none"))
            snprintf(key, key_size, "Y");
        return PADK_KEYS;
    }
    const PadInfo *p = slot >= 0 ? &pads[slot] : NULL;
    const char *type = p ? p->type : "";
    if (p && pad_is_gc(p))
        return PADK_GC;
    if (!_strnicmp(type, "ps", 2))
        return PADK_PS;
    if (p && (p->xinput || !_strnicmp(type, "xbox", 4) || !_stricmp(type, "xinput")))
    {
        *xbox_labels = p->layout == 1;
        return PADK_XBOX;
    }
    return PADK_SWITCH;
}

/* The game's Y, as the pad pressed last has it (the default layout is by position: the left face button on Xbox, Switch
 * and PlayStation pads, the top one on a GameCube pad; an Xbox pad set to labels: its Y), r its size, px a screen pixel
 * at 1080p; letters from p's pictures (f, u: see news_letter) or the game's. */
static void tab_glyph(float cx, float cy, float r, float px, const NewsPost *p, float f, float u)
{
    const unsigned DARK = OVL_RGBA(30, 32, 40, 255), WHITE = OVL_RGBA(245, 245, 250, 255);
    int labels;
    char key[16];
    switch (news_pad_kind(&labels, key, sizeof key))
    {
    case PADK_GC: /* the bean-shaped light grey button curving over the right */
        tab_arc(cx, cy, -0.35f, 0, r * 1.05f, r * 1.15f, r * 1.05f + 3 * px, -0.72f * 3.1415927f, -0.28f * 3.1415927f, OVL_RGBA(70, 72, 80, 255));
        tab_arc(cx, cy, -0.35f, 0, r * 1.05f, r * 1.15f, r * 1.05f, -0.72f * 3.1415927f, -0.28f * 3.1415927f, OVL_RGBA(205, 207, 214, 255));
        news_letter(p, NEWS_PIC_Y, "Y", cx, cy - r * 0.08f, r * 0.95f, NEWS_LETTER_Y_U, f, u, DARK);
        break;
    case PADK_SWITCH: /* dark round button, thin light rim, white letter */
        tab_circle(cx, cy, r, DARK);
        tab_ring(cx, cy, r - 1 * px, 2 * px, OVL_RGBA(150, 152, 160, 255));
        news_letter(p, NEWS_PIC_Y, "Y", cx, cy, r * 1.15f, NEWS_LETTER_Y_U, f, u, WHITE);
        break;
    case PADK_XBOX: /* the left face button: blue X on a dark button with a blue rim (set to labels: its yellow Y) */
        tab_circle(cx, cy, r, DARK);
        tab_ring(cx, cy, r - 1.5f * px, 3 * px, labels ? OVL_RGBA(215, 170, 30, 255) : OVL_RGBA(60, 130, 245, 255));
        if (labels)
            news_letter(p, NEWS_PIC_Y, "Y", cx, cy, r * 1.15f, NEWS_LETTER_Y_U, f, u, OVL_RGBA(250, 200, 40, 255));
        else
            news_letter(p, NEWS_PIC_X, "X", cx, cy, r * 1.15f, NEWS_LETTER_Y_U, f, u, OVL_RGBA(90, 155, 255, 255));
        break;
    case PADK_PS:
    { /* the left face button: a pink square outline */
        tab_circle(cx, cy, r, DARK);
        tab_ring(cx, cy, r - 1 * px, 2 * px, OVL_RGBA(120, 122, 132, 255));
        float a = r * 0.9f, t = r * 0.17f > 2.5f * px ? r * 0.17f : 2.5f * px, x0 = cx - a / 2 - t / 2, y0 = cy - a / 2 - t / 2;
        const unsigned PINK = OVL_RGBA(236, 128, 196, 255);
        ovl_rect(x0, y0, a + t, t, PINK);
        ovl_rect(x0, y0 + a, a + t, t, PINK);
        ovl_rect(x0, y0 + t, t, a - t, PINK);
        ovl_rect(x0 + a, y0 + t, t, a - t, PINK);
        break;
    }
    default:
    { /* the keyboard: a key cap with a lit top face and a darker skirt; its key for Y on it */
        float ks = r * 1.05f, kw = r * 2.05f, kh = r * 2.05f;
        if (strcmp(key, "Y"))
        { /* (another key: its name, in the game's letters, the cap as wide as it needs) */
            ks = text_w(key, ks) > 1.6f * r ? ks * 0.7f : ks;
            float need = text_w(key, ks) + 0.7f * r;
            kw = need > kw ? need : kw;
        }
        float x = cx - kw / 2, y = cy - kh / 2, rad = r * 0.32f;
        tab_rrect(x, y, kw, kh, rad, OVL_RGBA(110, 112, 122, 255));
        tab_rrect(x + r * 0.14f, y + r * 0.08f, kw - r * 0.28f, kh - r * 0.38f, rad * 0.8f, OVL_RGBA(222, 224, 230, 255));
        if (strcmp(key, "Y"))
            ovl_text(cx - text_w(key, ks) / 2, cy - r * 0.14f - ks / 2, ks, DARK, key);
        else
            news_letter(p, NEWS_PIC_Y, "Y", cx, cy - r * 0.14f, ks, NEWS_LETTER_Y_U, f, u, DARK);
        break;
    }
    }
}

/* The game's A (confirm) as the pad pressed last has it, alpha al: GameCube green A, PlayStation cross, the keyboard's Enter. */
static void news_glyph_a(float cx, float cy, float r, float al, float px, const NewsPost *p, float f, float u)
{
    const unsigned DARK = news_rgb(30, 32, 40, al), WHITE = news_rgb(245, 245, 250, al);
    int labels;
    char key[16];
    switch (news_pad_kind(&labels, key, sizeof key))
    {
    case PADK_GC:
        tab_circle(cx, cy, r + 1.5f * px, news_rgb(20, 90, 60, al));
        tab_circle(cx, cy, r, news_rgb(40, 175, 120, al));
        news_letter(p, NEWS_PIC_A, "A", cx, cy, r * 1.15f, NEWS_LETTER_A_U, f, u, WHITE);
        break;
    case PADK_SWITCH:
        tab_circle(cx, cy, r, DARK);
        tab_ring(cx, cy, r - 1 * px, 2 * px, news_rgb(150, 152, 160, al));
        news_letter(p, NEWS_PIC_A, "A", cx, cy, r * 1.15f, NEWS_LETTER_A_U, f, u, WHITE);
        break;
    case PADK_XBOX:
        tab_circle(cx, cy, r, DARK);
        tab_ring(cx, cy, r - 1.5f * px, 3 * px, news_rgb(70, 190, 90, al));
        news_letter(p, NEWS_PIC_A, "A", cx, cy, r * 1.15f, NEWS_LETTER_A_U, f, u, news_rgb(100, 210, 110, al));
        break;
    case PADK_PS:
    {
        tab_circle(cx, cy, r, DARK);
        tab_ring(cx, cy, r - 1 * px, 2 * px, news_rgb(120, 122, 132, al));
        float a = r * 0.42f, t = r * 0.17f > 2.5f * px ? r * 0.17f : 2.5f * px;
        unsigned c = news_rgb(110, 160, 255, al);
        tab_stroke(cx - a, cy - a, cx + a, cy + a, t, c);
        tab_stroke(cx - a, cy + a, cx + a, cy - a, t, c);
        break;
    }
    default:
    { /* Enter: a key cap with the bent arrow */
        float kw = r * 2.05f, t = r * 0.16f > 2 * px ? r * 0.16f : 2 * px;
        tab_rrect(cx - kw / 2, cy - kw / 2, kw, kw, r * 0.32f, news_rgb(110, 112, 122, al));
        tab_rrect(cx - kw / 2 + r * 0.14f, cy - kw / 2 + r * 0.08f, kw - r * 0.28f, kw - r * 0.38f, r * 0.26f, news_rgb(222, 224, 230, al));
        float x1 = cx + r * 0.4f, x0 = cx - r * 0.4f;
        ovl_rect(x1 - t / 2, cy - r * 0.5f, t, r * 0.5f + t / 2, DARK);
        ovl_rect(x0, cy - t / 2, x1 - t / 2 - x0, t, DARK);
        float q[8] = {cx - r * 0.62f, cy - r * 0.07f, cx - r * 0.3f, cy - r * 0.3f, cx - r * 0.3f, cy + r * 0.2f, cx - r * 0.62f, cy + r * 0.07f};
        ovl_quad(q, DARK);
        break;
    }
    }
}

/* The small icon on a button's right: x (Close), < (Previous), > (Next), an arrow out (the post's own). */
static void news_btn_icon(int i, float cx, float cy, float sz, unsigned c)
{
    float t = sz * 0.16f > 2 ? sz * 0.16f : 2;
    if (i == NEWS_CLOSE)
    {
        tab_stroke(cx - sz * 0.3f, cy - sz * 0.3f, cx + sz * 0.3f, cy + sz * 0.3f, t, c);
        tab_stroke(cx - sz * 0.3f, cy + sz * 0.3f, cx + sz * 0.3f, cy - sz * 0.3f, t, c);
    }
    else if (i == NEWS_BACK)
    {
        tab_stroke(cx + sz * 0.15f, cy - sz * 0.35f, cx - sz * 0.2f, cy, t, c);
        tab_stroke(cx - sz * 0.2f, cy, cx + sz * 0.15f, cy + sz * 0.35f, t, c);
    }
    else if (i == NEWS_FWD)
    {
        tab_stroke(cx - sz * 0.15f, cy - sz * 0.35f, cx + sz * 0.2f, cy, t, c);
        tab_stroke(cx + sz * 0.2f, cy, cx - sz * 0.15f, cy + sz * 0.35f, t, c);
    }
    else
    {
        tab_stroke(cx - sz * 0.3f, cy + sz * 0.3f, cx + sz * 0.3f, cy - sz * 0.3f, t, c);
        tab_stroke(cx - sz * 0.05f, cy - sz * 0.3f, cx + sz * 0.3f, cy - sz * 0.3f, t, c);
        tab_stroke(cx + sz * 0.3f, cy - sz * 0.3f, cx + sz * 0.3f, cy + sz * 0.05f, t, c);
    }
}

/* Each button's look, 0 (not chosen) .. 1 (chosen), moving toward the cursor over NEWS_SEL_MS. */
static float news_sel_a[NEWS_ITEMS];
static ULONGLONG news_sel_t;
static void news_sel_step(void)
{
    ULONGLONG now = GetTickCount64();
    float d = (float)(now - news_sel_t) / NEWS_SEL_MS;
    d = d > 0.1f ? 0.1f : d;
    news_sel_t = now;
    for (int i = 0; i < NEWS_ITEMS; i++)
    {
        float want = news_open_ && !news_closing && news_cur == i ? 1.0f : 0.0f, step = want - news_sel_a[i];
        news_sel_a[i] += step > d ? d : step < -d ? -d : step;
    }
}

/* The buttons (hit: x, y, w, h, slant in the card's pixels; u screen pixels a unit at 1080p, cu card pixels a unit): each
 * outlined and dark; the chosen one grown, lit (gold for the post's own, blue for the rest), the pad's A fading in, its
 * words moved right. A grown footer button pushes the ones right of it and the page number. ca: the
 * post's alpha (the drawer's open and close), la: its words' too (they are drawn over the black). Card: the words are its
 * pictures; else the game's letters. */
static void news_buttons(const News *n, float hit[NEWS_ITEMS][5], int card, float u, float cu, float ca, float la)
{
    static const char *const LABEL[NEWS_ITEMS] = {"", "Previous", "Next", "Close"};
    static const int ORDER[NEWS_ITEMS] = {NEWS_ACT, NEWS_CLOSE, NEWS_BACK, NEWS_FWD};
    static const float GREY[3] = {150, 150, 150}, DARKF[3] = {9, 9, 9}, INK0[3] = {244, 244, 242}, INK1[3] = {12, 14, 22}, 
                       ICON0[3] = {110, 110, 110};
    const NewsPost *p = &n->post[news_sel];
    float f = news_k, push = 0, right = -1, foot_y = 0, foot_h = 0; /* (f: screen pixels a card pixel) */
    news_sel_step();
    for (int o = 0; o < NEWS_ITEMS; o++)
    {
        int i = ORDER[o];
        if (!news_has(n, i))
            continue;
        float a = news_ease(news_sel_a[i]), grow = 18 * cu * a, wide = 40 * cu * a;
        float r[5] = {hit[i][0] + (i == NEWS_ACT ? 0 : push), hit[i][1] - grow / 2, hit[i][2] + wide, hit[i][3] + grow, hit[i][4]};
        if (i != NEWS_ACT)
        {
            push += wide;
            if (r[0] + r[2] > right)
                right = r[0] + r[2], foot_y = hit[i][1], foot_h = hit[i][3];
        }
        float X = news_ox + r[0] * f, Y = news_oy + r[1] * f, W = r[2] * f, H = r[3] * f, cut = r[4] * f, mid = Y + H / 2;
        hit_add(X, Y, W, H, HIT_NEWS, i, 0);
        float hi[3] = {120, 180, 255}, lit[3];
        if (i == NEWS_ACT)
            hi[0] = 255, hi[1] = 196, hi[2] = 60;
        for (int c = 0; c < 3; c++)
            lit[c] = hi[c] + (255 - hi[c]) * 0.25f;
        news_para(r, 0, news_mix(GREY, hi, a, ca));    /* rim */
        news_para(r, -3 * u, news_mix(DARKF, lit, a, ca)); /* the fill, dark to light */
        float gr = 13 * u, gx = X + cut * 0.5f + 10 * u + gr; /* (fades in where it stays: inside the button) */
        if (a > 0.01f)
            news_glyph_a(gx, mid, gr, a * ca, u, card ? p : NULL, f, u);
        float lx = X + cut * 0.5f + 20 * u + a * (2 * gr + 6 * u), size = (i == NEWS_ACT ? 26 : 24) * u, ly = mid;
        unsigned ink = news_mix(INK0, INK1, a, la);
        if (card)
            news_pic(p, NEWS_PIC_LABEL + i, lx - 3 * f, ly, f, ink);
        else
        {
            char buf[160];
            snprintf(buf, sizeof buf, "%s", i == NEWS_ACT ? p->button : ui_text(LABEL[i]));
            for (char *c = buf; *c; c++)
                if (*c >= 'a' && *c <= 'z')
                    *c -= 32;
            ovl_text(lx, ly - size / 2, size, ink, buf);
        }
        news_btn_icon(i, X + W - cut * 0.5f - 22 * u, mid, 22 * u, news_mix(ICON0, INK1, a, ca));
    }
    if (n->n > 1 && right >= 0)
    { /* the page number, right of the last footer button */
        float x = news_ox + (right + 21 * cu) * f, cy = news_oy + (foot_y + foot_h / 2) * f;
        unsigned c = news_rgb(180, 180, 176, la);
        if (card && news_has_pic(p, NEWS_PIC_PAGE))
            news_pic(p, NEWS_PIC_PAGE, x - 3 * f, cy, f, c);
        else if (!card)
        {
            char buf[32];
            snprintf(buf, sizeof buf, "%d / %d", news_sel + 1, n->n);
            ovl_text(x, cy - 12 * u, 24 * u, c, buf);
        }
    }
}

/* The NEWS tab as the drawer's handle: on the window's bottom edge while it slides (by hand only), so it leaves the
 * screen as the window covers it and comes back to rest as the window goes. */
static void news_handle_draw(float w, float h, float s, float slide)
{
    if (!news_by_hand || slide >= 1 || !news_on_main_menu())
        return;
    news_tab_draw(w, h, s, slide * h);
}

static void news_draw(float w, float h, float s)
{
    const News *n = news_now();
    if (!n || !n->n)
        return;
    if (news_sel >= n->n)
        news_sel = n->n - 1;
    news_cursor_fix(n);
    nhits = 0;
    draw_w = w;
    draw_h = h;
    if (news_closing && !news_by_hand && GetTickCount64() - news_closing >= NEWS_OUT_MS)
    { /* (closing, past black: the black fades to the game) */
        float a = 1 - (float)(GetTickCount64() - news_closing - NEWS_OUT_MS) / NEWS_BACK_MS;
        a = a < 0 ? 0 : a;
        a = a * a * (3 - 2 * a);
        if (news_on_main_menu())
        { /* (the tab is already there under the black, so it does not pop up after it) */
            news_pic_alpha = 1 - a;
            news_tab_draw(w, h, s, 0);
            news_pic_alpha = 1;
        }
        ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, (unsigned)(a * 255)));
        return;
    }
    const NewsPost *p = &n->post[news_sel];
    float slide = news_slide(), ca = news_content_alpha(), la = ca * (1 - news_black());
    const unsigned BG = OVL_RGBA(5, 5, 5, 255);
    int card = news_card(p);
    float cw = card ? (float)p->w : 1920, ch = card ? (float)p->view : 1080, cu = ch / 1080; /* (cu: card pixels a unit) */
    news_k = w / cw < h / ch ? w / cw : h / ch;
    /* (the slide: the whole window offset down from above) */
    float dy = -(1 - slide) * h;
    news_ox = (w - cw * news_k) / 2;
    news_oy = (h - ch * news_k) / 2 + dy;
    float k = news_k, ox = news_ox, oy = news_oy, sw = cw * k, sh = ch * k, u = k * cu;
    if (card)
    { /* (the card has the background in it: the window's edges around it) */
        ovl_image(p->rgba, p->w, p->h, p->version, 0, 0, (float)p->w, (float)p->view, ox, oy, sw, sh);
        if (ca < 1)
            ovl_rect(ox, oy, sw, sh, OVL_RGBA(5, 5, 5, (unsigned)((1 - ca) * 255))); /* (the post fading in or out) */
        if (ox > 0)
        {
            ovl_rect(0, dy, ox, h, BG);
            ovl_rect(ox + sw, dy, w - ox - sw, h, BG);
        }
        if (oy - dy > 0)
        {
            ovl_rect(ox, dy, sw, oy - dy, BG);
            ovl_rect(ox, oy + sh, sw, h - (oy - dy) - sh, BG);
        }
        float hit[NEWS_ITEMS][5];
        memcpy(hit, p->hit, sizeof hit);
        news_buttons(n, hit, 1, u, cu, ca, la);
        news_fade(w, h);
        news_handle_draw(w, h, s, slide);
        return;
    }
    /* no card: the same layout in the game's letters (k: the card's pixels to the window's) */
    ovl_rect(0, dy, w, h, BG);
    const unsigned WHITE = OVL_RGBA(244, 244, 242, 255), MUTED = OVL_RGBA(180, 180, 176, 255), ACCENT = OVL_RGBA(255, 59, 48, 255);
    float x = ox + 156 * k, y = oy + 156 * k, tw = 930 * k;
    char buf[3200];
    ovl_text(x, y, 22 * k, ACCENT, "NEWS");
    y += 50 * k;
    if (p->title[0])
    {
        int lines = news_wrap(p->title, (int)(tw / (38 * k)), 2, buf, sizeof buf);
        for (char *c = buf; *c; c++)
            if (*c >= 'a' && *c <= 'z')
                *c -= 32;
        ovl_text(x, y, 76 * k, WHITE, buf);
        y += lines * 86 * k + 16 * k;
    }
    if (p->subtitle[0])
    {
        int lines = news_wrap(p->subtitle, (int)(tw / (15 * k)), 2, buf, sizeof buf);
        for (char *c = buf; *c; c++)
            if (*c >= 'a' && *c <= 'z')
                *c -= 32;
        ovl_text(x, y, 30 * k, WHITE, buf);
        y += lines * 34 * k + 22 * k;
    }
    float bottom = oy + 690 * k, line = 34 * k;
    int room = (int)((bottom - y) / line);
    if (room > 0)
    {
        int lines = news_wrap(p->text, (int)(840 * k / (13 * k)), room, buf, sizeof buf);
        ovl_text(x, y, 26 * k, MUTED, buf);
        y += lines * line;
    }
    if (ca < 1)
        ovl_rect(0, dy, w, h, OVL_RGBA(5, 5, 5, (unsigned)((1 - ca) * 255))); /* (the post fading in or out) */
    float hit[NEWS_ITEMS][5] = {{0}};
    if (p->button[0])
    {
        float bw = (float)ui_text_columns(p->button) * 13 + 138, by = (y - oy) / k + 42;
        hit[NEWS_ACT][0] = 156, hit[NEWS_ACT][1] = by < 720 ? by : 720, hit[NEWS_ACT][2] = bw, hit[NEWS_ACT][3] = 69, hit[NEWS_ACT][4] = 17;
    }
    /* the foot: Close, then Previous, Next (their places kept when one is not there, as on the card) */
    static const int FOOT[3] = {NEWS_CLOSE, NEWS_BACK, NEWS_FWD};
    static const float WID[3] = {194, 225, 174}, GAP[3] = {42, 21, 21};
    float fx = 156;
    for (int i = 0; i < 3; i++)
    {
        float *r = hit[FOOT[i]];
        r[0] = fx, r[1] = 990, r[2] = WID[i], r[3] = 56, r[4] = 13;
        fx += WID[i] + GAP[i];
    }
    news_buttons(n, hit, 0, k, 1, ca, la);
    news_fade(w, h);
    news_handle_draw(w, h, s, slide);
}

/* ---- the NEWS tab on the game's main menu ----------------------------------------------- */
/* A dark tab hanging from the top left corner (over the game's tips line, which a black bar covers), its lower corners
 * slanted (the launcher's look, after Rocket League's news tab), a red stripe on top, the button that opens the news (the
 * game's Y as the pad pressed last shows it), NEWS, and a red light blinking while a post is not read yet
 * (gpu_news.h news_unread). NEWS and the pad letters are the launcher's pictures (in the post's card's strip), else the
 * game's letters. yoff: the drawer's bottom edge while it slides. */
#define NEWS_BAR_W 920 /* the black bar over the tips line, 1080p units */
#define NEWS_BAR_H 95
#define NEWS_ENTRY_WAIT_MS 400 /* coming onto the main menu: the tab waits, then slides down from above */
#define NEWS_REENTRY_WAIT_MS 900 /* later entries: the scene flips before the menu is on screen */
#define NEWS_BACK_WAIT_MS 100 /* back from a sub-screen: the menu is already on screen */
#define NEWS_ENTRY_MS 300
static void news_tab_draw(float w, float h, float s, float yoff)
{
    (void)w;
    const News *n = news_now();
    const NewsPost *pp = n && n->n ? &n->post[news_sel >= 0 && news_sel < n->n ? news_sel : 0] : NULL; /* (one picture a frame: the window's post's) */
    float S = 1.35f * s, tw = 200 * S, th = 48 * S, cut = 18 * S, x0 = 24 * S;
    float q[8] = {x0, yoff, x0 + tw, yoff, x0 + tw - cut, yoff + th, x0 + cut, yoff + th};
    ovl_quad_soft(q, OVL_RGBA(14, 16, 24, 225));
    ovl_rect(x0 + 2 * S, yoff, tw - 4 * S, 4 * S, OVL_RGBA(225, 60, 60, 255));
    float r = 16 * S, cy = yoff + 4 * S + (th - 4 * S) / 2, gx = x0 + cut + 8 * S + r;
    float f = pp && pp->view ? s * 1080 / (float)pp->view : s; /* (screen pixels a picture pixel) */
    tab_glyph(gx, cy, r, s, pp, f, s);
    float wx = gx + r + 12 * S, len;
    if (news_has_pic(pp, NEWS_PIC_WORD))
        len = news_pic(pp, NEWS_PIC_WORD, wx - 3 * f, cy + 1 * S, f, 0xFFFFFFFFu) - 6 * f; /* (as it is: white, its dark edge; less its margins) */
    else
    {
        float size = 26 * S;
        ovl_text(wx, cy - size / 2, size, OVL_RGBA(240, 240, 245, 255), "NEWS");
        len = text_w("NEWS", size);
    }
    if (news_unread())
    { /* the light: blinking (a second and a fifth a beat) */
        float t = (float)(GetTickCount64() % 1200) / 1200.0f, a = 0.25f + 0.75f * (0.5f + 0.5f * cosf(6.2831853f * t));
        tab_circle(wx + len + 14 * S, cy, 6 * S, OVL_RGBA(240, 50, 50, (unsigned)(255 * a)));
    }
}

#include "gpu_menu_classic.h"   /* (Theme > Style "classic": the menu as it was before 2026-12-22) */

static void settings_draw(float w, float h, float s);
#include "gpu_menu_audio.h" /* (the Audio page) */
#include "gpu_menu_css.h"   /* (the character select's page) */
#include "gpu_menu_tags.h"  /* (a name's own controls) */
#include "gpu_menu_hud.h"   /* (the frame rate display's page; the news tab's setting) */
void menu_draw(float w, float h)
{
    if (wait_on)
    {
        wait_draw(w, h);
        return;
    }
    float s = h / 1080.0f;
    static int entries_seen;
    static ULONGLONG on_menu_since;
    static int entry_wait = NEWS_ENTRY_WAIT_MS;
    int on_menu = news_on_main_menu();
    unsigned long long since;
    int back;
    int entries = news_main_menu_entries(&since, &back); /* (counted by the news thread: this is not drawn on every screen) */
    if (entries != entries_seen)
    {
        entries_seen = entries;
        on_menu_since = since;
        entry_wait = back ? NEWS_BACK_WAIT_MS : entries > 1 ? NEWS_REENTRY_WAIT_MS : NEWS_ENTRY_WAIT_MS;
        fprintf(stderr, "[news] tab entry %d, wait %d ms\n", entries, entry_wait);
        fflush(stderr);
    }
    float k = 1; /* the entry: 0 while the tab waits, then 0 to 1 as it slides in (smoothstep) */
    if (on_menu)
    {
        ULONGLONG el = GetTickCount64() - on_menu_since;
        float u = el <= (ULONGLONG)entry_wait ? 0 : (float)(el - entry_wait) / NEWS_ENTRY_MS;
        if (u < 1)
            k = u * u * (3 - 2 * u);
    }
    k *= news_tab_seen_step(on_menu, k);
    if (!open_)
    {
        if (news_tab_up() || (news_open_ && news_on_main_menu()))
        { /* the tips line: the tab hangs there. Not under the drawer (its card is drawn under every shape: the bar would
           * show over it): only below its bottom edge while it slides, none once it is down or for the start popup. */
            float top = !news_open_ || (news_closing && !news_by_hand && GetTickCount64() - news_closing >= NEWS_OUT_MS) ? 0
                        : news_by_hand ? news_slide() * h : h;
            if (top < NEWS_BAR_H * s)
                ovl_rect(0, top, NEWS_BAR_W * s, NEWS_BAR_H * s - top, OVL_RGBA(0, 0, 0, (unsigned)(255 * k)));
        }
        if (news_open_)
            news_draw(w, h, s);
        else if (news_tab_up() && k > 0)
            news_tab_draw(w, h, s, -(1 - k) * (48 * 1.35f * s + 4 * s));
        draw_corner(w, s);
        look_set();
        if (!news_open_)
            css_button(w, h, s);
        tags_draw(w, h, s);
        if (look.look == LOOK_CLASSIC)
            classic_toast(w, h, s);
        else
            draw_toast(w, h, s);
        return;
    }
    look_set();
    if (look.look == LOOK_CLASSIC && !css_docked() && page != P_HUD && page != P_NONAME)
    {
        classic_draw(w, h, s);
        return;
    }
    ovl_game_font(2);
    if (css_docked())
        css_draw(w, h, s);
    else if (page == P_HUD)
        hud_edit_draw(w, h, s);
    else if (page == P_NONAME)
        noname_draw(w, h, s);
    else
        settings_draw(w, h, s);
    ovl_game_font(0);
}

/* on top of a page: a question, the text being typed, or a control being waited for */
static void boxes_draw(float w, float h, float s)
{
    const unsigned WHITE = OVL_RGBA(240, 240, 245, 255), GREY = OVL_RGBA(150, 155, 170, 255), DIM = OVL_RGBA(110, 115, 130, 255), AMBER = OVL_RGBA(245, 190, 90, 255);
    if (confirm)
    {
        float bw = 820 * s;
        const char *q = confirm == R_RESTART        ? "Start the game again?"
                        : confirm == R_QUIT         ? "Quit the game?"
                        : confirm == R_REMAP_RESET  ? "Reset buttons to defaults?"
                        : confirm == R_STICKS_RESET ? "Reset sticks to defaults?"
                        : confirm == R_RUMBLE_RESET ? "Reset rumble to defaults?"
                        : confirm == R_KEYS_RESET   ? "Reset keyboard keys to defaults?"
                        : confirm == R_PROF_DELETE  ? "Delete this profile?"
                        : confirm >= R_PROF_FIRST && confirm < R_PROF_KEEP ? "Load this profile?"
                                                    : "Reset controller to defaults?";
        const char *q2 = confirm == R_RESTART || confirm == R_QUIT ? "A match in progress is lost."
                         : confirm == R_REMAP_RESET  ? "Every button of this controller goes back to its default control."
                         : confirm == R_STICKS_RESET ? "Dead zone, range, calibration and stick taunts (and a GameCube adapter's scaling) go back to the defaults."
                         : confirm == R_RUMBLE_RESET ? "Rumble goes back on, at this controller's default strength."
                         : confirm == R_KEYS_RESET   ? "Every keyboard key goes back to its default."
                         : confirm == R_PROF_DELETE  ? "The icons stay as they are now; only the saved profile goes."
                         : confirm >= R_PROF_FIRST && confirm < R_PROF_KEEP ? "The icons as they are now are not saved in a profile: they are lost."
                                                     : "This controller's face buttons, buttons, sticks, rumble, D-pad and triggers go back to the defaults.";
        float want = text_w(q2, 26 * s) + 72 * s; /* (as wide as the line, or the picture, then wrapped) */
        if (want > bw)
            bw = want < w - 40 * s ? want : w - 40 * s;
        char wrapped2[400];
        wrap_w(q2, 26 * s, bw - 72 * s, wrapped2, sizeof wrapped2);
        int lines2 = 1;
        for (const char *c = wrapped2; *c; c++)
            lines2 += *c == '\n';
        float extra = (float)(lines2 - 1) * 30 * s, bh = 200 * s + extra, bx = (w - bw) / 2, by = (h - bh) / 2;
        modal_box(w, h, bx, by, bw, bh, s);
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, ui_text(q));
        ovl_text(bx + 36 * s, by + 84 * s, 26 * s, GREY, wrapped2);
        mouse_button(bx + 24 * s, by + 128 * s + extra, text_w("A / Enter: yes", 26 * s) + 44 * s, 50 * s, 26 * s, s, HIT_YES, AMBER, "A / Enter: yes");
        mouse_button(bx + 300 * s, by + 128 * s + extra, text_w("B / Esc: no", 26 * s) + 44 * s, 50 * s, 26 * s, s, HIT_NO, AMBER, "B / Esc: no");
    }
    else if (cal_open)
    { /* a stick's edge as 16 marks, lit where it has been pushed all the way, and the stick as it is now */
        const PadInfo *pad = cal_pad();
        int reach = pad && pad->cal_phase == PAD_CAL_REACH, done = pad ? cal_done(pad) : 0;
        float bw = 900 * s, bh = 520 * s, bx = (w - bw) / 2, by = (h - bh) / 2;
        modal_box(w, h, bx, by, bw, bh, s);
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, ui_text(reach ? "Roll both sticks around their edge" : "Let go of both sticks"));
        for (int k = 0; k < 2 && pad; k++)
        {
            float cx = bx + bw * (k ? 0.72f : 0.28f), cy = by + 240 * s, r = 120 * s;
            for (int i = 0; i < PAD_CAL_TURNS; i++)
            {
                float a = (float)i * 6.2831853f / PAD_CAL_TURNS, m = (reach && pad->cal_turn[k] >> i & 1 ? 22 : 14) * s;
                ovl_rect(cx + cosf(a) * r - m / 2, cy + sinf(a) * r - m / 2, m, m, reach && pad->cal_turn[k] >> i & 1 ? OVL_RGBA(90, 210, 120, 255) : OVL_RGBA(78, 84, 110, 255));
            }
            float x = (float)(pad->axis[k * 2] - (reach ? pad->cal[k][0] : 0)) / 32767, y = (float)(pad->axis[k * 2 + 1] - (reach ? pad->cal[k][1] : 0)) / 32767, d = hypotf(x, y);
            if (d > 1) { x /= d; y /= d; }
            ovl_rect(cx + x * (r - 22 * s) - 11 * s, cy + y * (r - 22 * s) - 11 * s, 22 * s, 22 * s, done >> k & 1 ? OVL_RGBA(90, 210, 120, 255) : WHITE);
        }
        if (done)
            mouse_button(bx + 24 * s, by + bh - 72 * s, text_w(ui_text("A / Enter: save"), 26 * s) + 24 * s, 50 * s, 26 * s, s, HIT_YES, AMBER, "A / Enter: save");
        mouse_button(bx + 300 * s, by + bh - 72 * s, text_w(ui_text("B / Esc: cancel"), 26 * s) + 24 * s, 50 * s, 26 * s, s, HIT_NO, AMBER, "B / Esc: cancel");
    }
    else if (editing && !typed(editing))
    {
        float bw = 900 * s, bh = 600 * s, bx = (w - bw) / 2, by = (h - bh) / 2, cs = 56 * s;
        modal_box(w, h, bx, by, bw, bh, s);
        ovl_text(bx + 36 * s, by + 28 * s, 30 * s, GREY, editing == R_OSK ? osk_title : ui_text(editing == R_NET_NAME ? "Your name"
                                                                                    : editing == R_PROF_NAME  ? "The profile's name"
                                                                                    : editing == R_NET_CODE   ? (net.mode == NET_HOST ? "Room name" : "Lobby code")
                                                                                                              : "Server (host:port)"));
        char t[80];
        snprintf(t, sizeof t, "%s_", edit_buf);
        ovl_rect(bx + 30 * s, by + 72 * s, bw - 60 * s, 56 * s, NIGHT);
        ovl_text(bx + 44 * s, by + 82 * s, 34 * s, WHITE, t);
        float gx = bx + (bw - GRID_COLS * cs) / 2, gy = by + 160 * s;
        for (int r = 0; r < GRID_ROWS; r++)
            for (int c = 0; c < grid_cols(r); c++)
            {
                char cell[16];
                float cx = gx + c * cs, cw = cs - 6 * s;
                if (r < GRID_ROWS - 1)
                    snprintf(cell, sizeof cell, "%c", GRID[r][c]);
                else if (c == 0)
                    snprintf(cell, sizeof cell, ":");
                else
                {
                    snprintf(cell, sizeof cell, "%s", ui_text(GRID_KEYS[c - 1]));
                    cx = gx + cs + (c - 1) * 2.75f * cs;
                    cw = 2.75f * cs - 6 * s;
                }
                int on = r == grid_r && c == grid_c;
                hit_add(cx, gy + r * cs, cw + 6 * s, cs, HIT_GRID, r, c);
                const Hit *o_ = hit_at(NULL);
                pill(cx, gy + r * cs, cw, cs - 6 * s, s, on, o_ && o_->kind == HIT_GRID && o_->a == r && o_->b == c);
                pill_text(cx, gy + r * cs, cw, cs - 6 * s, 28 * s, s, on, cell);
            }
        ovl_text(bx + 36 * s, by + bh - 52 * s, 22 * s, DIM, ui_text("Type, then Enter (Esc: cancel). Pad: A types, B deletes, + done, L cancels."));
    }
    else if (capture_key >= 0)
    {
        static const char *const KEYS = "a letter, digit, arrow, Enter, Space, Shift, Ctrl, Alt, Tab or the number pad";
        float want = text_w(KEYS, 26 * s) + 72 * s, bw = want > 900 * s ? want : 900 * s, bh = 200 * s, bx = (w - bw) / 2, by = (h - bh) / 2; /* (as wide as its longest line) */
        modal_box(w, h, bx, by, bw, bh, s);
        char t[480];
        snprintf(t, sizeof t, ui_text("Press the key for %s"), pad_key_label(capture_key));
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, t);
        ovl_text(bx + 36 * s, by + 84 * s, 26 * s, GREY, ui_text(KEYS));
        ULONGLONG now = GetTickCount64();
        snprintf(t, sizeof t, ui_text("Esc: cancel   (%d s)"), capture_until > now ? (int)((capture_until - now + 999) / 1000) : 0);
        ovl_text(bx + 36 * s, by + 140 * s, 26 * s, AMBER, t);
    }
    else if (capture_button >= 0)
    {
        float bw = 900 * s, bh = 200 * s, bx = (w - bw) / 2, by = (h - bh) / 2;
        modal_box(w, h, bx, by, bw, bh, s);
        char t[480];
        PadInfo *pad = pad_slot >= 0 ? &pads[pad_slot] : NULL;
        snprintf(t, sizeof t, ui_text("Press the control for %s"), pad_button_name(capture_button));
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, t);
        snprintf(t, sizeof t, "on %.60s", pad ? pad->name : "the controller");
        ovl_text(bx + 36 * s, by + 84 * s, 26 * s, GREY, t);
        ULONGLONG now = GetTickCount64();
        snprintf(t, sizeof t, ui_text("Esc: cancel   (%d s)"), capture_until > now ? (int)((capture_until - now + 999) / 1000) : 0);
        ovl_text(bx + 36 * s, by + 140 * s, 26 * s, AMBER, t);
    }
}

static void settings_draw(float w, float h, float s)
{
    nhits = 0;
    draw_w = w;
    draw_h = h;
    const unsigned WHITE = OVL_RGBA(240, 240, 245, 255);
    /* it slides in over a sixth of a second when it opens (drawn after a while of not being) */
    static ULONGLONG drawn_at, opened_at;
    ULONGLONG tick = GetTickCount64();
    if (tick - drawn_at > 250)
        opened_at = tick;
    drawn_at = tick;
    float in = (float)(tick - opened_at) / 160;
    in = in >= 1 ? 1 : 1 - (1 - in) * (1 - in) * (1 - in);
    float slide = (1 - in) * 90 * s, bar_h = 96 * s; /* (the help bar) */
    /* the screen: light grey, let through a little (a match goes on behind it), a wide disc at the right, the band and the bar */
    float thick = look.opacity >= 100 ? 1 : (float)look.opacity / 100, shown = thick * 1.06f > 1 ? 1 : thick * 1.06f; /* (Background opacity: 100 hides the game) */
    ovl_rect(0, 0, w, h, AIR_(255 * thick * in));
    if (look.back == BACK_SMASH4)
    { /* (Smash 4's main menu: the colour at the top, a pale middle, a floor in the colour) */
        const Rgb *T = &look.top, *F = &look.floor_;
        ovl_fade(0, 0, w, h * 0.36f, OVL_RGBA((*T)[0], (*T)[1], (*T)[2], (unsigned)(255 * shown * in)), OVL_RGBA((*T)[0], (*T)[1], (*T)[2], 0));
        ovl_fade(0, h * 0.50f, w, h * 0.24f, OVL_RGBA((*F)[0], (*F)[1], (*F)[2], 0), OVL_RGBA((*F)[0], (*F)[1], (*F)[2], (unsigned)(235 * shown * in)));
        ovl_rect(0, h * 0.74f, w, h * 0.26f, OVL_RGBA((*F)[0], (*F)[1], (*F)[2], (unsigned)(235 * shown * in)));
    }
    {
        float R_ = h * 0.62f, cx = w - h * 0.36f, cy = h * 0.40f;
        for (int k = 0; k < 64 && look.back != BACK_SMASH4; k++)
        { /* (in strips: each a slice of it) */
            float a0 = -1 + (float)k / 32, a1 = -1 + (float)(k + 1) / 32, x0 = R_ * sqrtf(1 - a0 * a0), x1 = R_ * sqrtf(a1 < 1 ? 1 - a1 * a1 : 0);
            float r0 = cx + x0 < w ? cx + x0 : w, r1 = cx + x1 < w ? cx + x1 : w;
            const float q[8] = {cx - x0, cy + R_ * a0, r0, cy + R_ * a0, r1, cy + R_ * a1, cx - x1, cy + R_ * a1};
            ovl_quad(q, OVL_RGBA(0, 0, 0, (unsigned)(7 * thick * in)));
        }
        float up = -slide; /* (the band comes down, the bar up) */
        const float shade[8] = {0, up, w, up, w, up + 48 * s, 0, up + 76 * s};
        if (look.back != BACK_PLAIN)
            parade_draw(w, h, s, in * shown);
        ovl_quad(shade, OVL_RGBA(0, 0, 0, 40));
        band_draw(w, up, 70 * s, 42 * s, s, 1);
    }
    float pw = w * 0.92f < h * 1.68f ? w * 0.92f : h * 1.68f; /* (a very wide picture: the rows stay in the middle, a value near its name) */
    float px = floorf((w - pw) / 2 - slide);
    ovl_rect(0, h - bar_h + slide, w, bar_h, NIGHT);
    {
        ovl_game_font(1);
        const char *title = page == P_PICKS ? picks_title : ui_text("Settings");
        float tw = ovl_text_w(46 * s, title), x0 = px - 6 * s;
        const float q[8] = {x0 - 18 * s, 0, x0 + tw + 250 * s, 0, x0 + tw + 70 * s, 52 * s, x0, 98 * s};
        ovl_quad(q, NIGHT);
        edged(px + 34 * s, 14 * s, 46 * s, 2 * s, SKY, title);
        ovl_game_font(2);
    }
    char banner[600] = "";
    char status[512];
    net_status(status, sizeof status);
    if (strstr(status, "Room:"))
        snprintf(banner, sizeof banner, ui_text("You are in a netplay room: the game keeps running while this menu is open."));
    else if (!strncmp(status, "Netplay: ", 9) && strchr(status, '\n'))
    { /* (refused, with what differs: its first line) */
        const char *nl = strchr(status, '\n') + 1;
        snprintf(banner, sizeof banner, ui_text("Can't join: %.*s (Online > Now)"), (int)strcspn(nl, "\n"), nl);
    }
    else if (restart_pending)
        snprintf(banner, sizeof banner, ui_text("Some changes take effect when the game starts again: Game > Restart the game."));
    char t[480];
    int have_toast = toast_now(t, sizeof t);
    if (have_toast)
        ovl_text(px + 400 * s, 11 * s, 24 * s, WHITE, t); /* (a message, in the menu: here) */
    else if (banner[0])
        ovl_text(px + 400 * s, 11 * s, 24 * s, strstr(status, "Room:") ? WHITE : OVL_RGBA(255, 236, 120, 255), banner);
    { /* a legend in the top right corner: what the amber square on a row means (left out when a message would run into it) */
        const char *key = ui_text("Takes effect on next start");
        float ls = 22 * s, lw = text_w(key, ls), sq = 14 * s, lx0 = px + pw - 32 * s - lw - sq - 10 * s;
        const char *msg = have_toast ? t : banner;
        if (page != P_PICKS && (!msg[0] || px + 400 * s + text_w(msg, 24 * s) + 24 * s < lx0))
        {
            ovl_rect(lx0 - 2 * s, 13 * s, sq + 4 * s, sq + 4 * s, NIGHT);
            ovl_rect(lx0, 15 * s, sq, sq, SUN);
            ovl_text(lx0 + sq + 10 * s, 10 * s, ls, WHITE, key);
        }
    }
    /* the pages: tabs across the top, between the L and R buttons that switch them */
    float tab_y = 108 * s, tab_h = 60 * s, icon = 56 * s;
    float lx = px + 32 * s, rx_icon = px + pw - 32 * s - icon;
    float tabs_x = lx + icon + 16 * s, tab_w = (rx_icon - 16 * s - tabs_x) / PAGES;
    if (page != P_PICKS) /* (the game's page of switches: no tabs, it is answered or backed out of) */
        button_icon(lx, tab_y + 6 * s, icon, tab_h - 12 * s, s, HIT_PREV, "L");
    if (page != P_PICKS)
        button_icon(rx_icon, tab_y + 6 * s, icon, tab_h - 12 * s, s, HIT_NEXT, "R");
    for (int i = 0; i < PAGES && page != P_PICKS; i++)
    {
        int on = page == i || (SUB_PAGE(page) && i == P_PADS) || (page == P_CSS && i == P_THEME);
        float x = tabs_x + (float)i * tab_w;
        const Hit *t = hit_add(x, tab_y, tab_w, tab_h, HIT_PAGE, i, 0);
        static const int ICON[] = {OVL_ICON_DISPLAY, OVL_ICON_CONTROLLERS, OVL_ICON_ONLINE, OVL_ICON_GAME, OVL_ICON_AUDIO, OVL_ICON_LOBBY, OVL_ICON_MODS, OVL_ICON_EXPERIMENTAL, OVL_ICON_THEME};
        float bx = x + 7 * s, bw = tab_w - 14 * s, side = 52 * s, edge = on ? 4 * s : 3 * s;
        pill(bx, tab_y, bw, tab_h, s, on, hit_at(NULL) == t);
        /* its picture, on a darker end with a slanted edge */
        const float q[8] = {bx + edge, tab_y + edge, bx + side + 10 * s, tab_y + edge, bx + side - 4 * s, tab_y + tab_h - edge, bx + edge, tab_y + tab_h - edge};
        ovl_quad(q, on ? NIGHT : FACE_SIDE);
        if (!ovl_icon(ICON[i], bx + 9 * s, tab_y + 11 * s, side - 14 * s, tab_h - 22 * s, on ? SNOW : SEA_INK))
        {
            char key[8];
            snprintf(key, sizeof key, "%d", i + 1);
            ovl_text(bx + 18 * s, tab_y + (tab_h - 30 * s) / 2, 30 * s, on ? SNOW : SEA_INK, key);
        }
        const char *name = ui_text(PAGE_NAMES[i]);
        float ns = 27 * s, room_ = bw - side - 16 * s;
        ovl_game_font(1);
        while (ns > 13 * s && ovl_text_w(ns, name) > room_)
            ns -= 0.5f * s;
        pill_text(bx + side + 6 * s, tab_y, room_ + 4 * s, tab_h, ns, s, on, name);
    }
    /* the rows */
    float rx = px + 32 * s, ry = tab_y + tab_h + 26 * s, rw = pw - 64 * s, rh = (page == P_AUDIO ? 86 : 52) * s, size = (page == P_AUDIO ? 38 : 29) * s; /* (the Audio page: large, as the game's Sound screen) */
    /* under the rows: Restart game and Quit game, on every page (the cursor goes there past the last row) */
    float fb_w = 220 * s, fb_h = 46 * s, fb_y = h - bar_h - 64 * s, quit_x = px + pw - 32 * s - fb_w, restart_x = quit_x - 16 * s - fb_w;
    foot_button(restart_x, fb_y, fb_w, fb_h, s, HIT_RESTART, at_foot() && foot == 1, "Restart game");
    foot_button(quit_x, fb_y, fb_w, fb_h, s, HIT_QUIT, at_foot() && foot == 2, "Quit game");
    float avail = fb_y - 10 * s - ry;
    /* (how many rows fit from row a: a section's name is slimmer than a row) */
#define FIT_FROM(a, out)                                                      do                                                                        {                                                                             float used_ = 0;                                                          (out) = 0;                                                                for (int q_ = (a); q_ < nrows; q_++)                                      {                                                                             used_ += rows[q_].id == R_HEADER ? (q_ == 0 ? rh * 1.1f : rh * 1.7f) : rh;                       if (used_ > avail + 0.01f)                                                    break;                                                                (out)++;                                                              }                                                                     } while (0)
    int fit;
    int *t0 = &top[page];
    if (*t0 < 0 || *t0 >= (nrows ? nrows : 1))
        *t0 = 0;
    FIT_FROM(*t0, fit);
    if (fit < 1)
        fit = 1;
    if (wheel_free_page == page && wheel_free_sel != sel[page])
        wheel_free_page = -1; /* (the cursor moved: the view follows it again) */
    int free_view = wheel_free_page == page && wheel_free_sel == sel[page]; /* the wheel scrolled; the cursor has not moved since */
    if (!free_view && sel[page] < *t0)
        *t0 = sel[page];
    while (!free_view && sel[page] >= *t0 + fit && *t0 < nrows - 1)
    {
        (*t0)++;
        FIT_FROM(*t0, fit);
        if (fit < 1)
            fit = 1;
    }
    while (*t0 > 0)
    { /* not further down than the last row at the bottom of the view */
        int f2;
        FIT_FROM(*t0 - 1, f2);
        if (*t0 - 1 + f2 < nrows)
            break;
        (*t0)--;
    }
    FIT_FROM(*t0, fit);
    if (fit < 1)
        fit = 1;
    view_fit = fit;
    { /* the cursor cannot go onto a row that cannot be chosen: when only such rows are above the view, show the top of the page */
        int above = 0;
        for (int k = 0; k < *t0; k++)
            above |= rows[k].kind != K_INFO;
        if (!free_view && !above && sel[page] < fit)
            *t0 = 0;
    }
    float vx = rx + rw * 0.46f, ycur = ry;
    for (int i = *t0; i < nrows && i < *t0 + fit; i++)
    {
        const Row *r = &rows[i];
        float y = ycur;
        ycur += r->id == R_HEADER ? (i == 0 ? rh * 1.1f : rh * 1.7f) : rh; /* (a section's name: space above it, but not at the top of the page) */
        int on = i == sel[page] && !at_foot();
        int pick = r->kind != K_INFO; /* a row that cannot be chosen is dimmed, with a line where the two kinds meet */
        float lx = rx + 16 * s;
        if (r->id == R_SPACER)
        { /* an empty row, a line across its middle: the rows that can be chosen meet those that cannot */
            ovl_rect(rx, y - 6 * s + (rh - 4 * s) / 2 - s, rw, 2 * s, look.rule);
            continue;
        }
        if (r->id == R_HEADER)
        { /* a section's name: on a black plate, with space above it (not at the top of the page) */
            float hy = y + (i == 0 ? -3 * s : 29 * s);
            ovl_game_font(1);
            float hw = ovl_text_w(26 * s, r->label) + 54 * s;
            ovl_rect(rx, hy + 33 * s, rw, 3 * s, look.line);
            plate(rx, hy, hw, 36 * s, 12 * s, NIGHT, NIGHT);
            ovl_letter_shadow(0);
            ovl_text(rx + 28 * s, hy + 5 * s, 26 * s, SKY, r->label);
            ovl_letter_shadow(1);
            ovl_game_font(2);
            continue;
        }
        const Hit *over = hit_at(NULL);
        if (page == P_AUDIO)
        {
            audio_row(r, rx, floorf(y - 2 * s), rw, rh - 14 * s, s, on, over && over->kind != HIT_PAGE && over->a == r->id);
            continue;
        }
        float ph_ = rh - 11 * s, py_ = floorf(y - 2 * s);
        if (pick)
        {
            pill(rx, py_, rw, ph_, s, on, over && over->kind == HIT_ROW && over->a == (int)r->id);
            float e_ = on ? 4 * s : 3 * s;
            const float q[8] = {rx + e_, py_ + e_, vx - 28 * s, py_ + e_, vx - 40 * s, py_ + ph_ - e_, rx + e_, py_ + ph_ - e_};
            if (!on)
                ovl_quad(q, over && over->kind == HIT_ROW && over->a == (int)r->id ? FACE : FACE_SIDE);
        }
        else
        {
            ovl_rect(rx, py_, rw, ph_, OVL_RGBA(look.info[0], look.info[1], look.info[2], 226)); /* (the fighters going by show through only a little) */
            if (on)
                ovl_rect(rx, py_, 6 * s, ph_, SEA);
        }
        {
            char label[480];
            snprintf(label, sizeof label, "%s", r->label);
            ovl_game_font(1);
            while (label[0] && ovl_text_w(size, label) > vx - 44 * s - lx)
            { /* (a long name: cut before the value) */
                size_t n_ = strlen(label);
                if (n_ > 3 && !strcmp(label + n_ - 3, "..."))
                    label[n_ - 3] = 0;
                label[ui_prefix_bytes(label, ui_text_columns(label) - 1)] = 0;
                strcat(label, "...");
                if (strlen(label) <= 3)
                    break;
            }
            if (pick && on)
                edged(lx, y + 4 * s, size, 1.8f * s, SNOW, label);
            else
                ovl_text(lx, y + 4 * s, size, pick ? INK : INK_SOFT, label);
            ovl_game_font(2);
        }
        char v[480];
        if (r->kind == K_CHOICE && on)
            snprintf(v, sizeof v, "< %s >", (r->kind == K_TEXT || r->id == R_NET_NAME || r->id == R_NET_STATUS || r->id == R_MOD_CODE ? r->value : ui_text(r->value)));
        else
            snprintf(v, sizeof v, "%s", (r->kind == K_TEXT || r->id == R_NET_NAME || r->id == R_NET_STATUS || r->id == R_MOD_CODE ? r->value : ui_text(r->value)));
        /* the right edge: a note in words; otherwise nothing for "now" (most rows) and a small amber square for "next start"
         * (the help line says so in words) */
        const char *tag = r->note[0] ? r->note : "";
        float tag_size = 22 * s, tag_w = tag[0] ? text_w(tag, tag_size) : r->when == W_RESTART ? 14 * s : 0;
        float room = rx + rw - 32 * s - tag_w - vx;
        ovl_game_font(1); /* (as the names: the Options screens' heavy face) */
        for (int cols = ui_text_columns(v); ovl_text_w(size, v) > room && cols > 3; cols--)
        {
            v[ui_prefix_bytes(v, cols - 1)] = 0;
            if (cols - 1 <= 3 || ovl_text_w(size, v) + ovl_text_w(size, "...") <= room)
            {
                strcat(v, "...");
                break;
            }
        }
        Hit *t = hit_add(rx, y - 6 * s, rw, rh, HIT_ROW, r->id, 0);
        snprintf(t->label, sizeof t->label, "%s", r->label);
        t->value_x = vx;
        t->value_mid = vx + ovl_text_w(size, v) / 2; /* (a choice: its left half steps back, the rest forward) */
        if (typed(r->id))
        {
            t->num0 = vx + (on ? ovl_text_w(size, "< ") : 0);
            t->num1 = t->num0 + ovl_text_w(size, r->value);
        }
        if (editing == r->id && typed(r->id))
            typed_text(vx + ovl_text_w(size, "< "), y + 4 * s, size, s);
        else if (pick && on)
            edged(vx, y + 4 * s, size, 1.8f * s, r->warn ? OVL_RGBA(255, 150, 140, 255) : OVL_RGBA(255, 232, 60, 255), v);
        else
            ovl_text(vx, y + 4 * s, size, r->warn ? (look.look == LOOK_DARK ? OVL_RGBA(255, 128, 128, 255) : OVL_RGBA(196, 0, 24, 255)) : INK, v);
        ovl_game_font(2);
        if (tag[0])
            ovl_text(rx + rw - 18 * s - tag_w, y + 8 * s, tag_size, on && pick ? SNOW : INK_SOFT, tag);
        else if (r->when == W_RESTART)
        {
            ovl_rect(rx + rw - 24 * s - tag_w, py_ + (ph_ - 18 * s) / 2, 18 * s, 18 * s, NIGHT);
            ovl_rect(rx + rw - 22 * s - tag_w, py_ + (ph_ - 14 * s) / 2, 14 * s, 14 * s, SUN);
        }
    }
    if (nrows > fit)
    { /* a scroll bar at the right, outside the rows: the track the height of the visible rows, the thumb how much of the page shows and where */
        float tx = rx + rw + 12 * s, tw = 8 * s, ty = ry - 6 * s, th = (float)fit * rh - 4 * s;
        float thumb = th * (float)fit / (float)nrows;
        if (thumb < 30 * s)
            thumb = 30 * s;
        float at = ty + (th - thumb) * (float)*t0 / (float)(nrows - fit);
        ovl_rect(tx, ty, tw, th, look.look == LOOK_DARK ? OVL_RGBA(255, 255, 255, 40) : OVL_RGBA(0, 0, 0, 50));
        ovl_rect(tx, at, tw, thumb, SEA);
    }
    /* the selected row's help, and the keys */
    const char *help = at_foot() ? (foot == 1 ? "Starts the game again (for the settings with an amber square). A match in progress is lost."
                                               : "Closes the game. A match in progress is lost.")
                       : sel[page] < nrows ? rows[sel[page]].help : NULL;
    if (help)
    {
        char wrapped[1800], full[1700];
        if (!at_foot() && sel[page] < nrows && rows[sel[page]].when == W_RESTART && !rows[sel[page]].note[0])
        { /* (the amber square at the row's right edge, in words) */
            snprintf(full, sizeof full, "%s %s", help, ui_text("Takes effect when the game starts again."));
            help = full;
        }
        ovl_game_font(3);
        float hs = 29 * s, hy_; /* (at most three lines of it: smaller when it is longer) */
        for (;; hs -= s)
        {
            int n_ = 1;
            wrap_w(help, hs, pw - 64 * s, wrapped, sizeof wrapped);
            for (const char *c = wrapped; *c; c++)
                n_ += *c == '\n';
            hy_ = h - bar_h / 2 + slide - (float)n_ * hs / 2;
            if ((float)n_ * hs <= 84 * s || hs <= 15 * s)
                break;
        }
        for (const char *c = wrapped; c; hy_ += hs)
        { /* (each line in the middle, as the game's) */
            const char *nl = strchr(c, '\n');
            char line_[1800];
            snprintf(line_, sizeof line_, "%.*s", nl ? (int)(nl - c) : (int)strlen(c), c);
            ovl_text((w - ovl_text_w(hs, line_)) / 2, hy_, hs, SNOW, line_);
            c = nl ? nl + 1 : NULL;
        }
        ovl_game_font(2);
    }
    const char *keys_ = ui_text(
             typed(editing) ? "0-9: type   Up/Down: 1   Left/Right: 10   Enter/A: done   Esc/B: as it was"
             : page == P_AUDIO ? "Up/Down: choose   Left/Right: change   A/Enter: type a number   L/R, Q/E or Tab: page   B/Esc: close" :
             page == P_REMAP    ? "Up/Down: choose   A/Enter: press a new control   Y/Delete: default   B/Backspace: back   Esc: close"
             : page == P_KEYS   ? "Up/Down: choose   A/Enter: press a new key   Y/Delete: default   B/Backspace: back   Esc: close"
             : page == P_INPUTS ? "The numbers update live   B/Backspace: back   Esc: close"
             : page == P_PICKS && picks_live ? "Up/Down: choose   Left/Right, A/Enter: switch   A on Done: use   B/Esc: back"
             : page == P_PICKS  ? "Up/Down: choose   Left/Right, A/Enter: switch   A on Play!: start   B/Esc: back"
             : page == P_ASSIGN ? "A on a controller: its player (not on Back)   B/Backspace or A on Back: done   Esc: close"
             : page == P_STICKS || page == P_RUMBLE || page == P_CUSTOM || page == P_CTRLS ? "Up/Down: choose   Left/Right: change   A/Enter: select   B/Backspace: back   Esc: close"
                                : "Up/Down: choose   Left/Right: change   A/Enter: select   L/R, Q/E or Tab: page   B/Esc: close");
    float ks = 22 * s;
    while (ks > 12 * s && ovl_text_w(ks, keys_) > restart_x - px - 56 * s)
        ks -= 0.5f * s;
    { /* (on a pale plate: the fighters go by behind it) */
        float kw = ovl_text_w(ks, keys_) + 28 * s;
        ovl_rect(px + 22 * s, fb_y + 5 * s, kw, fb_h - 10 * s, AIR_(look.back == BACK_PLAIN && look.opacity > 60 ? 0 : 215));
    }
    ovl_text(px + 36 * s, fb_y + (fb_h - ks) / 2, ks, INK_SOFT, keys_);
    boxes_draw(w, h, s);
}

/* (hle_applet.c, on the game's thread) the game's software keyboard on the menu's text grid, the last frame
 * shown again under it while the game waits. title: the header (or ""), guide: the title when there is no
 * header, initial: the text it starts with (UTF-8), min_len / max_len in characters. 1 typed
 * (out, UTF-8), 0 cancelled, -1 not here (the renderer can't show a frame again: the caller uses its dialog). */
int gfx_present_again(void); /* (the renderer) the last frame once more, with the overlay and the menu */
int menu_osk_run(const char *title, const char *guide, const char *initial, int min_len, int max_len, char *out, size_t cap)
{
    if (!gfx_present_again())
        return -1;
    snprintf(osk_title, sizeof osk_title, "%s", title && *title ? title : guide && *guide ? guide : "Enter text");
    snprintf(osk_text, sizeof osk_text, "%s", initial ? initial : "");
    osk_max = max_len > 0 && max_len < (int)sizeof osk_text / 4 ? max_len : (int)sizeof osk_text / 4 - 1;
    osk_min = min_len > 0 && min_len <= osk_max ? min_len : 0;
    osk_scripted = 0;
    InterlockedExchange(&osk_state, 1);
    while (osk_state == 1 || osk_state == 2)
    {
        gfx_present_again();
        Sleep(16);
    }
    int ok = osk_state == 3;
    if (ok)
        snprintf(out, cap, "%s", osk_text);
    InterlockedExchange(&osk_state, 0);
    return ok;
}

int menu_picks_busy(void) { return picks_state != 0; }

int menu_picks_open(const char *title, const MenuPick *toggles, int ntoggles, int max_on, const MenuPick *cycle, int ncycle,
                    const int *on, int cycle_at, int live)
{
    if (picks_state)
        return 0;
    snprintf(picks_title, sizeof picks_title, "%s", title && *title ? title : "Choose");
    picks_toggles = toggles;
    picks_n = ntoggles < MENU_PICKS ? ntoggles : MENU_PICKS;
    picks_cycle = cycle;
    picks_ncycle = ncycle;
    picks_max = max_on;
    picks_live = live;
    picks_cycle_at = cycle_at >= 0 && cycle_at < ncycle ? cycle_at : 0;
    for (int k = 0; k < MENU_PICKS; k++)
        picks_on[k] = k < picks_n && on ? on[k] != 0 : 0;
    InterlockedExchange(&picks_state, 1);
    return 1;
}

int menu_picks_done(int *on, int *cycle_at)
{
    if (picks_state == 1 || picks_state == 2)
        return -1;
    int ok = picks_state == 3;
    if (ok)
    {
        for (int k = 0; k < picks_n && on; k++)
            on[k] = picks_on[k];
        if (cycle_at)
            *cycle_at = picks_cycle_at;
    }
    InterlockedExchange(&picks_state, 0);
    return ok;
}

int menu_picks_run(const char *title, const MenuPick *toggles, int ntoggles, int max_on, const MenuPick *cycle, int ncycle,
                   int *on, int *cycle_at)
{
    if (!gfx_present_again() || !menu_picks_open(title, toggles, ntoggles, max_on, cycle, ncycle, on, cycle_at ? *cycle_at : 0, 0))
        return -1;
    int ok;
    while ((ok = menu_picks_done(on, cycle_at)) < 0)
    {
        gfx_present_again();
        Sleep(16);
    }
    return ok;
}
