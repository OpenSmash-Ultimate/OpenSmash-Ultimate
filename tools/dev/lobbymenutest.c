/* The settings menu (runtime/gpu_menu.c) with no game around it, for tests/test_lobby_menu.py: its
 * Lobby page (the room browser and matchmaking) and Online > Netplay version, over the game's own
 * netplay client (runtime/net_relay.c) and settings files (runtime/hle_settings.c), as the game runs
 * them. The menu's keys are pressed and its rows read line by line; the client joins the lobby the
 * environment names (SSBU_NET_RELAY, SSBU_NET_HOST, SSBU_NET_PROTOCOL, ...: net.h), or, with
 * --online, the one in online_server.txt. The settings files are read and written in the folder it
 * runs in. Made-up data only: the build id it says is LOBBYMENUTEST_BUILD's (none without it).
 *
 *   Windows: clang-cl /O1 <cc.CFLAGS> tools/dev/lobbymenutest.c runtime/net_relay.c runtime/hle_settings.c
 *   Linux:   clang -O1 -I <stubs> -I runtime/macos/include -I runtime/linux/include -I runtime tools/dev/lobbymenutest.c
 *            runtime/net_relay.c runtime/hle_settings.c runtime/linux/win32.c -lpthread
 *   macOS:   the same with runtime/macos/memory.c and runtime/macos/platform.c in place of -lpthread
 *   (<stubs>: a folder with a d3d11.h that names the three types gpu_overlay.h needs; the test writes it)
 *
 * Commands (a line each), and their answers:
 *   key NAME [N]   press a key N times (ESC UP DOWN LEFT RIGHT ENTER BKSP TAB SHTAB DEL PGUP PGDN), a frame after each: "ok"
 *   pad BUTTONS [N] press pad 1's buttons (A B X Y L R PLUS UP DOWN LEFT RIGHT, joined by +) N times: held a frame,
 *                  let go a frame: "ok"
 *   type TEXT      type the characters (5: the Lobby page), then a frame: "ok"
 *   frame SECS     the menu's frames for that long, as the vsync thread runs them (0: one): "ok"
 *   rows           a frame, then "rows OPEN PAGE SEL N FOOT" (FOOT: 1 on Restart game, 2 on Quit game, else 0) and N
 *                  lines "row ID KIND|LABEL|VALUE|NOTE|HELP"
 *                  (a HELP of several lines on one, " / " between them)
 *   draw           the menu drawn at 1920 x 1080: "draw N", then N lines, the text drawn
 *   mouse X Y [W H] the pointer moved to X, Y in a window of W x H (1920 x 1080), after a draw, then a frame: "ok"
 *   click L|R      a button pressed, after a draw, then a frame: "ok"
 *   wheel U|D      a wheel notch, then a frame: "ok"
 *   toast          the last message since the last "toast" ("" for none): "toast TEXT"
 *   net SECS       wait until joined: "net WANTED SPOKEN LOBBY" (net_protocol_wanted, _spoken, net_lobby)
 *   osk MIN MAX INITIAL|TITLE|GUIDE   the game asks for text (menu_osk_run, on a thread of its own, as the game's):
 *                  frames until the keyboard is open: "ok"
 *   oskstate       a frame, then "oskstate EDITING ROW COL|TEXT" (EDITING: 1 the game's text box is open)
 *   oskresult SECS wait for the game's answer: "oskresult OK|TEXT" (OK 1 typed, 0 cancelled; "oskresult pending")
 *   wait STATE TRIES DONE TOTAL LEFT CODE [WHY]   the wait for the shaders before the first picture (menu_shader_wait; STATE:
 *                  gpu_backend.h's number; "wait off": over), then a frame: "wait CHOSEN BLOCKS" (what the player had chosen
 *                  before it; whether the game's input is held back)
 *   shapes FILE    the menu drawn at 1920 x 1080 into FILE: "R x y w h colour" and "T x y size colour text" lines: "ok"
 *   picks MAX N CYCLE  the game asks for its page of switches (menu_picks_run, on a thread of its own, as hle_applet.c's
 *                  web pages): N made-up switches "Mode 1".. (ids m1..), at most MAX on, and with CYCLE 1 an "Overhaul"
 *                  row cycling none / Big / Small; frames until the page is open: "ok"
 *   picksresult SECS wait for the answer: "picksresult OK CYCLE ONS" (OK 1 Play, 0 backed out; ONS a 0 or 1 a
 *                  switch; "picksresult pending")
 *   corner [MODES] the character select's button (menu_corner; "corner -": no modes on, none without MODES): "ok"
 *   cornerhit X Y  whether a hand there is on it, as drawn last: "cornerhit 0|1"
 *   livepicks      the same page over a running game (menu_picks_open, live), two modes: "ok"; livedone: "livedone
 *                  OK ONS" once it is answered, "livedone -1" before
 *   quit           ends (net_relay.c's exit handler sends LEAVE)
 * Anything else: "error". */
#ifdef __APPLE__   /* (macos/platform.c has a menu_blocks_input of its own: the Mac program has no menu yet) */
#define menu_blocks_input lobbymenutest_menu_blocks_input
#endif
#ifndef MENU_PICTURE
#define NEWS_TAB_SHOWN 700   /* (shorter than the game's: a test need not wait) */
#endif
#include "../../runtime/gpu_menu.c"

#ifdef _WIN32
#pragma comment(lib, "ws2_32.lib")
#pragma comment(lib, "iphlpapi.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#else
#include <time.h>
#endif

/* ---- what the menu and net_relay.c reach outside themselves ---------------------------------- */
static char build_text[41];
const char *rt_data_dir = ".";
const RtModule rt_module_main = {.build_id = build_text};
#include "../../runtime/net_backend.h"
static const char *const FILES[CONFIG_FILES] = {"display.ini", "controllers.ini", "launcher.ini", "online_server.txt",
                                                "online_name.txt", "online_direct.txt", "online_protocol.txt",
                                                "online_rollback.txt", "online_delay.txt"};
const char *config_path(enum ConfigFile file) { return (unsigned)file < CONFIG_FILES ? FILES[file] : NULL; }   /* (this folder's) */
#ifdef _WIN32
u64 rt_now_ns(void) {
    static LARGE_INTEGER freq, t0;
    LARGE_INTEGER t;
    if (!freq.QuadPart) { QueryPerformanceFrequency(&freq); QueryPerformanceCounter(&t0); }
    QueryPerformanceCounter(&t);
    return (u64)((double)(t.QuadPart - t0.QuadPart) * 1e9 / (double)freq.QuadPart);
}
int gfx_adapter_names(char names[][64], int max) { (void)names; (void)max; return 0; }
#else
u64 rt_now_ns(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (u64)t.tv_sec * 1000000000ull + (u64)t.tv_nsec; }
int rt_upnp_add(u16 port_, const char *lan, const char *what, char *pub, size_t n) { (void)port_; (void)lan; (void)what; (void)pub; (void)n; return 2; }
void rt_upnp_remove(void) {}
SHORT GetAsyncKeyState(int vk) { (void)vk; return 0; }   /* (no keys held: the window's) */
#endif
int online_delay_setting(void) { return -1; }   /* (hle_online_delay.c: auto) */
int online_delay_last_auto(void) { return -1; }
void display_fit(unsigned w, unsigned h, unsigned *x, unsigned *y, unsigned *fw, unsigned *fh) {   /* (gpu_display.c's: the picture's 16:9 place) */
    if ((unsigned long long)w * 9 > (unsigned long long)h * 16) { *fh = h; *fw = h * 16 / 9; }
    else { *fw = w; *fh = w * 9 / 16; }
    *x = (w - *fw) / 2;
    *y = (h - *fh) / 2;
}
int gfx_window_focused(void) { return 1; }
void gfx_closing(void) {}
static volatile LONG osk_frames;   /* (osk: a "renderer" that shows frames again, so the keyboard is the menu's) */
int gfx_present_again(void) { return osk_frames; }
static int renderer_saved;   /* (the Display page's Renderer row: what it saved, shown again) */
void display_settings(DisplaySettings *out) {
    memset(out, 0, sizeof *out);
    out->width = 1920; out->height = 1080; out->latency = 1; out->render_scale = 1;
    snprintf(out->gpu, sizeof out->gpu, "auto");
    out->renderer = renderer_saved;
}
const char *display_ini_path(void) { return FILES[CONFIG_DISPLAY]; }
void display_set_mode(int mode) { (void)mode; }
void display_set_pacing(Pacing pacing) { (void)pacing; }
void display_set_hide_cursor(int on) { (void)on; }
int display_mouse_cursor(void) { return 1; }   /* (gpu_display.c: the Display page's Mouse rows) */
void display_set_mouse_cursor(int on) { (void)on; }
int display_mouse_lock(void) { return 1; }
void display_set_mouse_lock(int on) { (void)on; }
void display_set_latency(int frames) { (void)frames; }
int display_runahead(void) { return 0; }                     /* (run-ahead: gpu_display.c, hle_rb_core.c) */
int display_clipboard_copy(const char *text) { (void)text; return 0; }
void display_set_runahead(int frames) { (void)frames; }
static int frame_rate_saved = 60, motion_saved;                /* (frame rate and motion between frames: gpu_display.c) */
int display_frame_rate(void) { return frame_rate_saved; }
void display_set_frame_rate(int fps) { frame_rate_saved = fps; }
int display_motion(void) { return motion_saved; }
void display_set_motion(int mode) { motion_saved = mode; }
static int motion_fighters_saved = 1, frame_preview_saved, online_high_fps_saved = 1;   /* (the Smoothness and Experimental pages' rows: gpu_display.c) */
static int motion_lead_saved = 1;
int display_motion_lead(void) { return motion_lead_saved; }
void display_set_motion_lead(int v) { motion_lead_saved = v; }
int display_motion_fighters(void) { return motion_fighters_saved; }
void display_set_motion_fighters(int on) { motion_fighters_saved = on; }
int display_frame_preview(void) { return frame_preview_saved; }
void display_set_frame_preview(int on) { frame_preview_saved = on; }
static int motion_replay_saved;
int display_motion_replay(void) { return motion_replay_saved; }
void display_set_motion_replay(int on) { motion_replay_saved = on; }
int display_online_high_fps(void) { return online_high_fps_saved; }
void display_set_online_high_fps(int on) { online_high_fps_saved = on; }
static int online_only_two_saved;
int display_online_only_two(void) { return online_only_two_saved; }
void display_set_online_only_two(int on) { online_only_two_saved = on; }
static int online_omega_fd_saved;
int display_online_omega_fd(void) { return online_omega_fd_saved; }
void display_set_online_omega_fd(int on) { online_omega_fd_saved = on; }
static int online_hold_rate_saved;
int display_online_hold_rate(void) { return online_hold_rate_saved; }
void display_set_online_hold_rate(int on) { online_hold_rate_saved = on; }
int kernel_rb_switch(void) { return 0; }
int kernel_rb_auto_allowed(void) { return 1; }   /* (kernel.c: rollback netplay by the Online setting; the toggle row, as on Windows) */
void display_set_render_scale(float scale) { (void)scale; }
void display_set_renderer(int renderer) { renderer_saved = renderer; }
void display_set_gpu(const char *gpu) { (void)gpu; }
int display_renderer(void) { return RENDERER_DEFAULT; }   /* (the setting this start began with: auto, which drew with Direct3D 11) */
/* (gpu_display.c: the picture shape, view, timer and window size, as a fresh install has them) */
float display_aspect(void) { return 16.0f / 9; }
int display_shape_locked(void) { return 0; }
const char *display_aspect_setting(void) { return "16:9"; }
void display_set_aspect(const char *text) { (void)text; }
int display_view(void) { return VIEW_HYBRID; }
void display_set_view(int view) { (void)view; }
int display_timer(void) { return TIMER_RIGHT; }
void display_set_timer(int timer) { (void)timer; }
int display_uw_online_saved(void) { return 0; }
void display_set_uw_online(int on) { (void)on; }
static int game_audio[4] = {1, 70, 70, 70};
int game_audio_get(int what) { return game_audio[what]; }
void game_audio_set(int what, int v) { game_audio[what] = v; }
int game_audio_known(void) { return 1; }
static int menu_bg = 100;
int menu_bg_speed(void) { return menu_bg; }
void menu_bg_speed_set(int p) { menu_bg = p < 5 ? 5 : p > 100 ? 100 : p; }
int display_window_height_fits(int height) { (void)height; return 1; }
void display_set_window_height(int height) { (void)height; }
int gfx_renderer(void) { return RENDERER_D3D11; }
int audio_master_volume(void) { return 80; }                 /* (ipc_audio.c: the master volume) */
void audio_set_master_volume(int percent) { (void)percent; }
/* (hle_mod_switch.c: no mods here) */
int mods_switch_list(ModSwitch *out, int max, int *code) { (void)out; (void)max; *code = -1; return 0; }
int mods_switch_set(const char *name, int on) { (void)name; (void)on; return 0; }
int mods_switch_state(char *msg, size_t n) { if (msg && n) msg[0] = 0; return MODS_SWITCH_IDLE; }
int mods_running_count(void) { return 0; }
int rt_code_patches_on(void) { return 0; }
static int cal_phase, cal_turned[2];   /* (cal <left> <right>: the directions, in hex, as rolled by now) */
void pad_cal_start(u32 slot) { (void)slot; cal_phase = PAD_CAL_CENTRE; }
void pad_cal_stop(u32 slot) { (void)slot; cal_phase = PAD_CAL_OFF; }
/* (no controllers; with LOBBYMENUTEST_PCPAD=1 (scaled) or 2 (a zone of its own), one GameCube adapter in PC mode as player 1) */
static int fake_home;   /* (home: 1 let go, 2 held) */
int pad_info(u32 slot, PadInfo *out) {
    memset(out, 0, sizeof *out);
    if (!slot && fake_home) { out->connected = 1; out->usb_port = -1; out->raw = fake_home > 1 ? 1u << PAD_RAW_GUIDE_BIT : 0; return 1; }
    const char *e = getenv("LOBBYMENUTEST_PCPAD");
    if (slot || !e || !*e) return 0;
    if (*e == '3') {   /* an Xbox pad with sticks to calibrate */
        out->connected = 1; out->usb_port = -1; out->cal_phase = cal_phase;
        out->cal_turn[0] = cal_phase == PAD_CAL_REACH ? (u32)cal_turned[0] : 0; out->cal_turn[1] = cal_phase == PAD_CAL_REACH ? (u32)cal_turned[1] : 0;
        static const i32 CAL[2][PAD_CAL_N] = {{100, -200, 30000, 31000, 29000, 32000}, {1, 2, 20000, 21000, 22000, 23000}};
        memcpy(out->cal, CAL, sizeof CAL);
        snprintf(out->name, sizeof out->name, "Xbox pad");
        snprintf(out->guid, sizeof out->guid, "0300");
        snprintf(out->cal_section, sizeof out->cal_section, "0300");
        return 1;
    }
    out->connected = 1; out->slot = 0; out->usb_port = -1; out->gc = 1; out->pc_mode = 1;
    out->dz_default = *e == '1'; out->pc_scaled = *e == '1';
    out->deadzone = *e == '1' ? 10 : 25;
    snprintf(out->name, sizeof out->name, "PC mode adapter");
    return 1;
}
static PadState fake_pad;   /* (pad: player 1's pad, its buttons held for a frame) */
int pad_get(u32 slot, PadState *out) {
    memset(out, 0, sizeof *out);
    if (slot || !fake_pad.connected) return 0;
    *out = fake_pad;
    return 1;
}
void pad_reset_axes(u32 slot) { (void)slot; }
int padusb_axes(int port, PadUsbAxes *out) { (void)port; memset(out, 0, sizeof *out); return 0; }
void padusb_recalibrate(int port) { (void)port; }
int padusb_rate(int port) { (void)port; return 0; }
void pad_rumble(u32 slot, int side, float amplitude) { (void)slot; (void)side; (void)amplitude; }
void pad_reload(void) {}
const char *pad_ini_path(void) { return FILES[CONFIG_CONTROLLERS]; }
const char *pad_button_name(int npad) { (void)npad; return "A"; }
const char *pad_raw_name(int bit) { (void)bit; return "south"; }
const char *pad_key_label(int i) { (void)i; return "A"; }
void pad_key_names(int i, char *out, int size) { (void)i; snprintf(out, (size_t)size, "Z"); }
void pad_key_name(int vk, char *out, int size) { (void)vk; snprintf(out, (size_t)size, "Z"); }
int pad_rumble_on(void) { return 1; }
/* (the row's own setting, read back from the file the menu writes) */
int pad_keyboard_movement(void) {
    char line[128];
    int m = PAD_MOVE_LEVERLESS;
    FILE *f = fopen(pad_ini_path(), "r");
    while (f && fgets(line, sizeof line, f))
        for (int i = 0; i < PAD_MOVES; i++) {
            char want[40];
            snprintf(want, sizeof want, "movement = %s\n", pad_movement_name(i));
            if (!strncmp(line, want, strlen(want))) m = i;
        }
    if (f) fclose(f);
    return m;
}
const char *pad_movement_name(int m) { static const char *const N[] = {"full", "ssf2", "leverless"}; return N[m]; }
const char *pad_key_section(void) { int m = pad_keyboard_movement(); return m >= PAD_MOVE_LEVERLESS ? pad_movement_name(m) : "keyboard"; }
int pad_key_count(void) { return pad_keyboard_movement() >= PAD_MOVE_LEVERLESS ? PAD_KEYS : PAD_KEYS - 1; }
int pad_gc_switch(void) { return 1; }
int pad_keyboard_slot(void) { return 0; }
int pad_background(void) { return 0; }
u64 pad_keyboard_buttons(int (*down)(int vk)) { (void)down; return 0; }   /* (the news window's keyboard Y: none here) */
int pad_key_index(const char *label) { (void)label; return -1; }
void vsock_deliver(u32 src_ip, u16 src_port, u32 dst_ip, u16 dst_port, const void *data, u32 len) {
    (void)src_ip; (void)src_port; (void)dst_ip; (void)dst_port; (void)data; (void)len;
}
int ldn_in_network(u32 ip) { (void)ip; return 0; }
void ldn_listing(u32 seq, u32 owner, const u8 *info) { (void)seq; (void)owner; (void)info; }
void ldn_list_end(u32 seq) { (void)seq; }

/* The overlay: the text the menu draws, kept while "draw" asks for it. */
static char drawn[64][700];
static int ndrawn, drawing;
#ifndef MENU_PICTURE   /* (tools/dev/menushot.sh: the real overlay, for a picture of the menu) */
static FILE *shapes;
void ovl_rect(float x, float y, float w, float h, unsigned color) { if (shapes) fprintf(shapes, "R %.1f %.1f %.1f %.1f %08x\n", x, y, w, h, color); }
float ovl_text(float x, float y, float size, unsigned color, const char *s) {
    if (shapes) {   /* (its lines one by one; the return is the y below the last, as gpu_overlay.c's) */
        for (;; s++) {
            size_t n = strcspn(s, "\n");
            fprintf(shapes, "T %.1f %.1f %.1f %08x %.*s\n", x, y, size, color, (int)n, s);
            y += size;
            if (!s[n]) return y;
            s += n;
        }
    }
    if (drawing && ndrawn && !strcmp(drawn[ndrawn - 1], s)) return y + size;   /* (a letter's black edge: the same words again) */
    if (drawing && ndrawn < (int)(sizeof drawn / sizeof *drawn)) snprintf(drawn[ndrawn++], sizeof drawn[0], "%s", s);
    return y + size;
}
void ovl_quad(const float p[8], unsigned color) { (void)p; (void)color; }
void ovl_quad_soft(const float p[8], unsigned color) { (void)p; (void)color; }
void ovl_image(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh, float x, float y,
               float dw, float dh) {
    (void)rgba; (void)w; (void)h; (void)version; (void)sx; (void)sy; (void)sw; (void)sh; (void)x; (void)y; (void)dw; (void)dh;
}
void ovl_image_tint(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh, float x,
                    float y, float dw, float dh, unsigned color, int over) {
    (void)rgba; (void)w; (void)h; (void)version; (void)sx; (void)sy; (void)sw; (void)sh; (void)x; (void)y; (void)dw; (void)dh;
    (void)color; (void)over;
}
void ovl_game_font(int on) { (void)on; }
void ovl_letter_shadow(int on) { (void)on; }
void ovl_fade(float x, float y, float w, float h, unsigned top, unsigned bottom) { (void)top; ovl_rect(x, y, w, h, bottom); }
int ovl_shapes(int i, int *w, int *h) { (void)i; (void)w; (void)h; return 0; }
void ovl_shape(int i, float x, float y, float w, float h, unsigned top, unsigned bottom, float solid) { (void)solid; (void)i; (void)x; (void)y; (void)w; (void)h; (void)top; (void)bottom; }
int ovl_icon(int icon, float x, float y, float w, float h, unsigned color) { (void)icon; (void)x; (void)y; (void)w; (void)h; (void)color; return 0; }
float ovl_text_w(float size, const char *s) { int ui_text_columns(const char *); return (float)ui_text_columns(s) * size / 2; }
void ovl_quad_grad(const float p[8], unsigned c0, unsigned c1) { (void)p; (void)c0; (void)c1; }
void ovl_round(float x, float y, float w, float h, float r, unsigned c0, unsigned c1) { (void)x; (void)y; (void)w; (void)h; (void)r; (void)c0; (void)c1; }
void ovl_dot(float cx, float cy, float r, unsigned color) { (void)cx; (void)cy; (void)r; (void)color; }
/* (the frame rate display's own settings and layout, not drawn) */
#include <stddef.h>
#define TEXT_W 12
#define TEXT_H 24
#define HISTORY 240
static int lines_of(const char *s, int *widest) {
    int n = 1, w = 0;
    *widest = 0;
    for (; *s; s++) { if (*s == '\n') { n++; w = 0; } else if (++w > *widest) *widest = w; }
    return n;
}
#include "gpu_overlay_hud.h"
#endif

/* The game's news (gpu_news.c, not built here): no popup; "news <on the main menu> <a post's id, or -> [read]" says the rest. */
static News fake_news;
static int fake_on_menu, fake_entries, fake_unread;
void news_start(void) {}
int news_take_start(void) { return -1; }
const News *news_now(void) { return fake_news.n ? &fake_news : NULL; }
int news_unread(void) { return fake_unread; }
int news_on_main_menu(void) { return fake_on_menu; }
int news_main_menu_entries(unsigned long long *since, int *back) { if (since) *since = GetTickCount64() - 60000; if (back) *back = 0; return fake_entries; }
int news_first_unread(const News *n) { (void)n; return -1; }
void news_ask_read(const char *id) { (void)id; }
int news_open_url(const char *url) { (void)url; return 0; }
int news_open_page(const char *page) { (void)page; return 0; }

/* ---- the commands ----------------------------------------------------------------------------- */
static void say(const char *fmt, ...) {
    va_list a;
    va_start(a, fmt);
    vprintf(fmt, a);
    va_end(a);
    putchar('\n');
    fflush(stdout);
}

static void one_line(const char *s, char *out, size_t n) {   /* (newlines as " / ", and no '|' inside a field) */
    size_t k = 0;
    for (; *s && k + 4 < n; s++) {
        if (*s == '\n') { memcpy(out + k, " / ", 3); k += 3; }
        else out[k++] = *s == '|' ? '/' : *s;
    }
    out[k] = 0;
}

static int overlay_switch, details_switch;
static void frame(void) { menu_overlay_details(&details_switch); menu_frame(&overlay_switch, 0); }

static void frames(double secs) {
    u64 end = GetTickCount64() + (u64)(secs * 1000);
    do { frame(); Sleep(16); } while (GetTickCount64() < end);
}

static void cmd_rows(void) {
    frame();
    /* (the empty rows between choosable and other rows are left out, and the counts are without them) */
    int spacers = 0, before = 0;
    for (int i = 0; i < nrows; i++) {
        spacers += rows[i].id == R_SPACER || rows[i].id == R_HEADER;
        if (i < sel[page]) before += rows[i].id == R_SPACER || rows[i].id == R_HEADER;
    }
    say("rows %d %d %d %d %d", open_, page, sel[page] - before, nrows - spacers, at_foot() ? foot : 0);
    float gaps = 0; /* (the empty rows and section names above this one: its place on the screen is its index plus these) */
    for (int i = 0; i < nrows; i++) {
        char label[120], value[240], note[140], help[900];
        if (rows[i].id == R_SPACER) { gaps += 1; continue; }
        if (rows[i].id == R_HEADER) { gaps += i == 0 ? 1.1f : 1.7f; continue; }
        one_line(rows[i].label, label, sizeof label);
        one_line(rows[i].value, value, sizeof value);
        one_line(rows[i].note, note, sizeof note);
        one_line(rows[i].help ? rows[i].help : "", help, sizeof help);
        say("row %d %d %.2f|%s|%s|%s|%s", rows[i].id, rows[i].kind, gaps, label, value, note, help);
    }
}

static void cmd_draw(void) {
    frame();
    ndrawn = 0;
    drawing = 1;
    menu_draw(1920, 1080);
    drawing = 0;
    say("draw %d", ndrawn);
    for (int i = 0; i < ndrawn; i++) {
        char t[1000];
        one_line(drawn[i], t, sizeof t);
        say("%s", t);
    }
}

#ifdef MENU_PICTURE   /* "shot <w> <h> <file.ppm>": the menu as the renderer would draw it, over a plain picture */
int menu_visible(void);
static void cmd_shot(int w, int h, const char *file) {
    const OverlayVertex *v;
    unsigned aw, ah, n = 0;
    const unsigned char *cov = overlay_coverage(&aw, &ah);
    for (int k = 0; k < 8; k++) { frame(); n = overlay_quads((unsigned)w, (unsigned)h, overlay_switch, "F2 details  Esc settings", &v); Sleep(40); }
    float *px = malloc((size_t)w * h * 3 * sizeof *px);
    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {
        float *p = px + (y * w + x) * 3;
        p[0] = 90 + 60.0f * x / w; p[1] = 130 + 50.0f * y / h; p[2] = 190 - 70.0f * y / h;
    }
    for (unsigned i = 0; i + 2 < n; i += 3) {
        const OverlayVertex *a = v + i, *b = a + 1, *c = a + 2;
        float d = (b->x - a->x) * (c->y - a->y) - (c->x - a->x) * (b->y - a->y);
        if (d == 0) continue;
        float x0 = fminf(a->x, fminf(b->x, c->x)), x1 = fmaxf(a->x, fmaxf(b->x, c->x)), y0 = fminf(a->y, fminf(b->y, c->y)), y1 = fmaxf(a->y, fmaxf(b->y, c->y));
        for (int y = y0 < 0 ? 0 : (int)y0; y < h && y <= y1; y++) for (int x = x0 < 0 ? 0 : (int)x0; x < w && x <= x1; x++) {
            float X = x + 0.5f, Y = y + 0.5f;
            float q = ((X - a->x) * (c->y - a->y) - (c->x - a->x) * (Y - a->y)) / d, r = ((b->x - a->x) * (Y - a->y) - (X - a->x) * (b->y - a->y)) / d, o = 1 - q - r;
            if (q < 0 || r < 0 || o < 0 || (q == 0 && i % 6 >= 3)) continue;
            float u = o * a->u + q * b->u + r * c->u, level = floorf(u / 2);   /* (the programs' dots) */
            if (level >= 0.5f) {
                int gx = x / 2 & 7, gy = y / 2 & 7, rank = 0;
                for (int k = 0; k < 3; k++) { int bx = gx >> k & 1, by = gy >> k & 1; rank |= ((bx ^ by) << 1 | by) << (4 - 2 * k); }
                if ((rank + 0.5f) / 64 > level / 64) continue;
            }
            float U = (u - 2 * level) * aw - 0.5f, V = (o * a->v + q * b->v + r * c->v) * ah - 0.5f;
            int iu = (int)floorf(U), iv = (int)floorf(V);
            float fu = U - iu, fv = V - iv, s[2][2];
            for (int j = 0; j < 2; j++) for (int k = 0; k < 2; k++) {
                int cu = iu + k, cv = iv + j;
                cu = cu < 0 ? 0 : cu >= (int)aw ? (int)aw - 1 : cu; cv = cv < 0 ? 0 : cv >= (int)ah ? (int)ah - 1 : cv;
                s[j][k] = cov[cv * aw + cu];
            }
            float t = ((s[0][0] * (1 - fu) + s[0][1] * fu) * (1 - fv) + (s[1][0] * (1 - fu) + s[1][1] * fu) * fv) / 255, col[4];
            for (int k = 0; k < 4; k++) col[k] = o * (a->color >> 8 * k & 255) + q * (b->color >> 8 * k & 255) + r * (c->color >> 8 * k & 255);
            t *= col[3] / 255;
            for (int k = 0; k < 3; k++) px[(y * w + x) * 3 + k] += (col[k] - px[(y * w + x) * 3 + k]) * t;
        }
    }
    FILE *f = fopen(file, "wb");
    fprintf(f, "P6 %d %d 255\n", w, h);
    for (int i = 0; i < w * h * 3; i++) fputc((int)(px[i] + 0.5f), f);
    fclose(f);
    free(px);
    say("shot %u quads", n / 6);
}
#endif

static void cmd_toast(void) {
    char t[160];
    AcquireSRWLockExclusive(&toast_lock);
    snprintf(t, sizeof t, "%s", toast);
    toast[0] = 0;
    ReleaseSRWLockExclusive(&toast_lock);
    for (char *c = t; *c; c++) if (*c == '\n') *c = '/';
    say("toast %s", t);
}

/* The game's thread asking for text (hle_applet.c), as menu_osk_run is called there. */
static struct { char title[160], guide[160], initial[200], out[1024]; int min, max; volatile LONG done; int ok; } osk_ask;
static DWORD WINAPI osk_thread(LPVOID p) {
    (void)p;
    osk_ask.ok = menu_osk_run(osk_ask.title, osk_ask.guide, osk_ask.initial, osk_ask.min, osk_ask.max, osk_ask.out, sizeof osk_ask.out);
    InterlockedExchange(&osk_ask.done, 1);
    return 0;
}

static void cmd_osk(const char *line) {
    char rest[600] = "";
    int at = 0;
    memset((void *)&osk_ask, 0, sizeof osk_ask);
    if (sscanf(line, "osk %d %d %n", &osk_ask.min, &osk_ask.max, &at) < 2 || !at) { say("error"); return; }
    snprintf(rest, sizeof rest, "%s", line + at);
    char *f[3] = {rest, NULL, NULL};
    for (int i = 1; i < 3 && f[i - 1]; i++) {
        char *bar = strchr(f[i - 1], '|');
        if (bar) { *bar = 0; f[i] = bar + 1; }
    }
    snprintf(osk_ask.initial, sizeof osk_ask.initial, "%s", f[0]);
    snprintf(osk_ask.title, sizeof osk_ask.title, "%s", f[1] ? f[1] : "");
    snprintf(osk_ask.guide, sizeof osk_ask.guide, "%s", f[2] ? f[2] : "");
    osk_frames = 1;
    CloseHandle(CreateThread(NULL, 0, osk_thread, NULL, 0, NULL));
    for (int i = 0; i < 300 && !(editing == R_OSK && osk_state == 2); i++) { frame(); Sleep(5); }
    say(editing == R_OSK ? "ok" : "error");
}

/* The game's thread asking for its page of switches (hle_applet.c), as menu_picks_run is called there. */
static struct { MenuPick toggles[MENU_PICKS], cycle[3]; int n, ncycle, most, on[MENU_PICKS], cycle_at, ok; volatile LONG done; } picks_ask;
static DWORD WINAPI picks_thread(LPVOID p) {
    (void)p;
    picks_ask.ok = menu_picks_run("Made-up Modes", picks_ask.toggles, picks_ask.n, picks_ask.most, picks_ask.cycle, picks_ask.ncycle,
                                  picks_ask.on, &picks_ask.cycle_at);
    InterlockedExchange(&picks_ask.done, 1);
    return 0;
}

static void cmd_picks(const char *line) {
    int most = 0, n = 0, cycle = 0;
    if (sscanf(line, "picks %d %d %d", &most, &n, &cycle) < 3 || n < 1 || n > MENU_PICKS) { say("error"); return; }
    memset((void *)&picks_ask, 0, sizeof picks_ask);
    for (int k = 0; k < n; k++) {
        snprintf(picks_ask.toggles[k].id, sizeof picks_ask.toggles[k].id, "m%d", k + 1);
        snprintf(picks_ask.toggles[k].label, sizeof picks_ask.toggles[k].label, "Mode %d", k + 1);
        snprintf(picks_ask.toggles[k].help, sizeof picks_ask.toggles[k].help, "What mode %d does.", k + 1);
    }
    static const char *const CYCLE[3] = {"Overhaul", "Big", "Small"};
    for (int k = 0; cycle && k < 3; k++) {
        snprintf(picks_ask.cycle[k].label, sizeof picks_ask.cycle[k].label, "%s", CYCLE[k]);
        snprintf(picks_ask.cycle[k].help, sizeof picks_ask.cycle[k].help, "%s help.", CYCLE[k]);
    }
    picks_ask.n = n;
    picks_ask.ncycle = cycle ? 3 : 0;
    picks_ask.most = most;
    osk_frames = 1;
    CloseHandle(CreateThread(NULL, 0, picks_thread, NULL, 0, NULL));
    for (int i = 0; i < 300 && !(page == P_PICKS && picks_state == 2); i++) { frame(); Sleep(5); }
    say(page == P_PICKS ? "ok" : "error");
}

static void cmd_pad(const char *names, int n) {
    static const struct { const char *name; u64 bit; } B[] = {{"A", 1ull << 0}, {"B", 1ull << 1}, {"X", 1ull << 2}, {"Y", 1ull << 3},
        {"L", 1ull << 6}, {"R", 1ull << 7}, {"PLUS", 1ull << 10}, {"MINUS", 1ull << 11}, {"LEFT", 1ull << 12}, {"UP", 1ull << 13},
        {"RIGHT", 1ull << 14}, {"DOWN", 1ull << 15}};
    u64 held = 0;
    char copy[200];
    snprintf(copy, sizeof copy, "%s", names);
    for (char *t = strtok(copy, "+"); t; t = strtok(NULL, "+")) {
        u64 bit = 0;
        for (u32 i = 0; i < sizeof B / sizeof *B; i++) if (!strcmp(t, B[i].name)) bit = B[i].bit;
        if (!bit) { say("error"); return; }
        held |= bit;
    }
    fake_pad.connected = 1;
    for (int i = 0; i < n; i++) {
        fake_pad.buttons = held;
        frame();
        fake_pad.buttons = 0;
        frame();
    }
    say("ok");
}

static int fight;
int game_fight_on(void) { return fight; }      /* (hle_fight_test.c's, not linked here) */
int game_fight_stale(void) { return 0; }

int main(int argc, char **argv) {
    settings_args(argc, argv);   /* (--online: the lobby from online_server.txt, as Play SSBU.bat starts the game) */
    const char *b = getenv("LOBBYMENUTEST_BUILD");
    snprintf(build_text, sizeof build_text, "%s", b ? b : "");
    static const struct { const char *name; int key; } KEYS[] = {
        {"ESC", MENU_KEY_ESC}, {"UP", MENU_KEY_UP}, {"DOWN", MENU_KEY_DOWN}, {"LEFT", MENU_KEY_LEFT}, {"RIGHT", MENU_KEY_RIGHT},
        {"ENTER", MENU_KEY_ENTER}, {"BKSP", MENU_KEY_BACKSPACE}, {"TAB", MENU_KEY_TAB}, {"SHTAB", MENU_KEY_SHIFT_TAB}, {"DEL", MENU_KEY_DELETE},
        {"PGUP", MENU_KEY_PAGE_UP}, {"PGDN", MENU_KEY_PAGE_DOWN}};
    char line[512];
    while (fgets(line, sizeof line, stdin)) {
        char what[16] = "", arg[400] = "";
        double secs = 0;
        int n = 1;
        line[strcspn(line, "\r\n")] = 0;
        sscanf(line, "%15s", what);
        if (!strcmp(what, "key") && sscanf(line, "key %399s %d", arg, &n) >= 1) {
            int key = 0;
            for (u32 i = 0; i < sizeof KEYS / sizeof *KEYS; i++) if (!strcmp(arg, KEYS[i].name)) key = KEYS[i].key;
            if (!key) { say("error"); continue; }
            for (int i = 0; i < n; i++) { menu_key(key); frame(); }
            say("ok");
        } else if (!strcmp(what, "type") && sscanf(line, "type %399s", arg) == 1) {
            for (const char *c = arg; *c; c++) menu_char((unsigned char)*c);
            frame();
            say("ok");
        } else if (!strcmp(what, "frame") && sscanf(line, "frame %lf", &secs) == 1) { frames(secs); say("ok"); }
        else if (!strcmp(what, "rows")) cmd_rows();
        else if (!strcmp(what, "draw")) cmd_draw();
        else if (!strcmp(what, "toast")) cmd_toast();
        else if (!strcmp(line, "wait off")) { int c = menu_shader_wait(NULL); frame(); say("wait %d %d", c, menu_blocks_input()); }
        else if (sscanf(line, "home %d", &n) == 1) {   /* pad 1's Home button held (1) or let go (0) */
            fake_pad.connected = 1;
            fake_home = n ? 2 : 1;
            frame();
            say("ok");
        }
        else if (!strcmp(what, "wait")) {
            ShaderPrep p;
            memset(&p, 0, sizeof p);
            if (sscanf(line, "wait %d %d %d %d %d %15s %159[^\n]", &p.state, &p.tries, &p.done, &p.total, &p.left_s, p.code, p.why) < 6) { say("error"); continue; }
            int c = menu_shader_wait(&p);
            frame();
            say("wait %d %d", c, menu_blocks_input());
        }
#ifndef MENU_PICTURE
        else if (!strcmp(what, "shapes") && sscanf(line, "shapes %399s", arg) == 1) {
            shapes = fopen(arg, "wb");
            if (shapes) { menu_draw(1920, 1080); fclose(shapes); }
            shapes = NULL;
            say("ok");
        }
#endif
        else if (!strcmp(what, "fight")) { fight = atoi(line + 5); say("ok"); }
        else if (!strcmp(what, "refused")) say("refused %d", menu_lobby_refused());
        else if (!strcmp(what, "old")) say("old %d", menu_too_old());
        else if (!strcmp(what, "present")) { menu_visible(); say("ok"); }   /* (as every present asks: private_play_notices) */
        else if (!strcmp(what, "mouse")) {
            int x = 0, y = 0, w = 1920, h = 1080;
            if (sscanf(line, "mouse %d %d %d %d", &x, &y, &w, &h) < 2) { say("error"); continue; }
            frame();
            menu_draw(1920, 1080);
            menu_mouse_move(x, y, w, h);
            frame();
            say("ok");
        }
        else if (!strcmp(what, "click") || !strcmp(what, "wheel")) {
            int key = !strcmp(line, "click L") ? MENU_MOUSE_LEFT : !strcmp(line, "click U") ? MENU_MOUSE_LEFT_UP : !strcmp(line, "click R") ? MENU_MOUSE_RIGHT
                    : !strcmp(line, "wheel U") ? MENU_WHEEL_UP : !strcmp(line, "wheel D") ? MENU_WHEEL_DOWN : 0;
            if (!key) { say("error"); continue; }
            frame();
            menu_draw(1920, 1080);
            menu_key(key);
            frame();
            say("ok");
        }
        else if (!strcmp(what, "news") && sscanf(line, "news %d %71s", &n, arg) == 2) {
            fake_entries += n && !fake_on_menu;
            fake_on_menu = n;
            fake_news.n = strcmp(arg, "-") != 0;
            snprintf(fake_news.post[0].id, sizeof fake_news.post[0].id, "%s", arg);
            say("ok");
        }
        else if (!strcmp(what, "tab")) { menu_draw(1920, 1080); say("tab %d", news_tab_up()); }
#ifndef MENU_PICTURE
        else if (!strcmp(what, "under")) { char t[1500]; frame();
            hud_lay(strcmp(line, "under room") ? "F2 details  Esc settings\nOnline: 9 players, 2 rooms - you are A, ping B, ping 40 ms\nRoom: Someone direct"
                                               : "F2 details  Esc settings\nNetplay: room den, 2 players, A, B 10.13.4.5, ping 40 ms", 1920, 1080);
            one_line(hud_under, t, sizeof t); say("%s", t); }
#endif
        else if (!strcmp(what, "hud")) {   /* the frame rate display: its place and its graph's, whole pixels */
            HudBox w, g;
            frame();
#ifndef MENU_PICTURE
            hud_lay("F2 details  Esc settings\nPing 40 ms", 1920, 1080);
#endif
            menu_draw(1920, 1080);
            hud_boxes(&w, &g);
            say("hud %.0f %.0f %.0f %.0f  %.0f %.0f %.0f %.0f", w.x, w.y, w.w, w.h, g.x, g.y, g.w, g.h);
        }
        else if (!strcmp(what, "net") && sscanf(line, "net %lf", &secs) == 1) {
            u64 end = GetTickCount64() + (u64)(secs * 1000);
            if (net_configured()) while (!net_local_ip() && GetTickCount64() < end) Sleep(20);
            say("net %d %d %d", net_protocol_wanted(), net_protocol_spoken(), net_lobby());
        } else if (!strcmp(what, "cal") && sscanf(line, "cal %x %x", (unsigned *)&cal_turned[0], (unsigned *)&cal_turned[1]) == 2) {
            cal_phase = PAD_CAL_REACH; frame(); say("ok");
        } else if (!strcmp(what, "pad") && sscanf(line, "pad %399s %d", arg, &n) >= 1) cmd_pad(arg, n);
        else if (!strcmp(what, "osk")) cmd_osk(line);
#ifdef MENU_PICTURE
        else if (!strcmp(what, "shot") && sscanf(line, "shot %d %lf %399s", &n, &secs, arg) == 3) cmd_shot(n, (int)secs, arg);
#endif
        else if (!strcmp(what, "oskstate")) {
            frame();
            say("oskstate %d %d %d|%s", editing == R_OSK, grid_r, grid_c, edit_buf);
        } else if (!strcmp(what, "oskresult") && sscanf(line, "oskresult %lf", &secs) == 1) {
            u64 end = GetTickCount64() + (u64)(secs * 1000);
            while (!osk_ask.done && GetTickCount64() < end) { frame(); Sleep(5); }
            if (osk_ask.done) say("oskresult %d|%s", osk_ask.ok, osk_ask.ok == 1 ? osk_ask.out : "");
            else say("oskresult pending");
        } else if (!strcmp(what, "corner")) {
            const char *modes = line[6] ? line + 7 : NULL;
            menu_corner(modes && !strcmp(modes, "-") ? "" : modes, 0);
            say("ok");
        } else if (!strcmp(what, "cornerhit")) {
            float x = 0, y = 0;
            if (sscanf(line, "cornerhit %f %f", &x, &y) < 2) { say("error"); continue; }
            say("cornerhit %d", menu_corner_hit(x, y));
        } else if (!strcmp(what, "livepicks")) {
            static const MenuPick two[2] = {{"m1", "Mode 1", "One."}, {"m2", "Mode 2", "Two."}};
            int opened = menu_picks_open("Made-up Modes", two, 2, 0, NULL, 0, NULL, 0, 1);
            frame();
            say(opened ? "ok" : "error");
        } else if (!strcmp(what, "livedone")) {
            int on[MENU_PICKS] = {0};
            frame();
            int ok = menu_picks_done(on, NULL);
            say("livedone %d %d%d", ok, on[0], on[1]);
        }
        else if (!strcmp(what, "picks")) cmd_picks(line);
        else if (!strcmp(what, "picksresult") && sscanf(line, "picksresult %lf", &secs) == 1) {
            u64 end = GetTickCount64() + (u64)(secs * 1000);
            while (!picks_ask.done && GetTickCount64() < end) { frame(); Sleep(5); }
            if (!picks_ask.done) { say("picksresult pending"); continue; }
            char ons[MENU_PICKS + 1];
            for (int k = 0; k < picks_ask.n; k++) ons[k] = picks_ask.on[k] ? '1' : '0';
            ons[picks_ask.n] = 0;
            say("picksresult %d %d %s", picks_ask.ok, picks_ask.cycle_at, ons);
        } else if (!strcmp(what, "quit")) break;
        else say("error");
    }
    fflush(stdout);
    exit(0);   /* (net_relay.c's exit handler: LEAVE) */
}

/* (debug_perf_session.c, not linked here: the session summary's clean end, kernel.c svcExitProcess, gpu_menu.c Quit, hle_settings.c restart) */
void perf_session_clean_exit(void) {}
int online_room_now(void) { return 0; }   /* (hle_rb_core.c: the Online page's Leave online play) */
void pad_power_off(void) {}   /* (hle_pad.c: Quit's Switch 1 controllers asleep) */
int online_drop_server(void) { return 0; }
int online_session_state(void) { return 0; }
void leave_popup_arm(void) {}

int net_match_now(void) { return 0; }
#ifndef MENU_PICTURE   /* (menushot.sh links the real ones, hle_select_screens.c, hle_tag_controls.c) */
#include "tag_controls.h"
int tagc_view(TagView *v) { v->open = 0; return 0; }
int tagc_gears(TagGear *g, int max) { (void)g; (void)max; return 0; }
void tagc_key(int k) { (void)k; }
int tagc_point(float x, float y) { (void)x; (void)y; return -1; }
int tagc_click(float x, float y) { (void)x; (void)y; return 0; }
int tagc_open_noname(void) { return 0; }
void tagc_close(void) {}
int tagc_is_open(void) { return 0; }
#include "select_screens.h"
SelCfg sel_cfgs[2] = {{0, 0, 0, 138, 82, 5, 1, -1}, {0, 0, 0, 112, 86, 4, 1, -1}};
int sel_scr;
int sel_any_up(void) { return 0; }
int sel_mode_now(void) { return SEL_GAME; }
int sel_css_up(void) { return 0; }
int sel_count(void) { return 0; }
int sel_icon_box(int i, float box[4]) { (void)i; (void)box; return 0; }
const char *sel_icon_name(int i) { (void)i; return ""; }
int sel_icon_at(float x, float y) { (void)x; (void)y; return -1; }
void sel_icon_size(int i, int *w, int *h) { (void)i; *w = sel_cfg.w; *h = sel_cfg.h; }
void sel_icon_resize(int i, int w, int h) { if (i < 0) { sel_cfg.w = w; sel_cfg.h = h; } }
void sel_icon_move(int i, int to) { (void)i; (void)to; }
int sel_icon_place(int i) { (void)i; return 0; }
void sel_edit_begin(void) {}
void sel_edit_cancel(void) {}
void sel_edit_save(void) {}
void sel_edit_reset(void) {}
int sel_edit_changed(void) { return 0; }
int sel_online_mode(void) { return sel_cfgs[1].online; }
int sel_online_keep(int m) { sel_cfgs[1].online = m; return 1; }
void sel_online_next(int dir) { (void)dir; }
int sel_online_stage(int i) { (void)i; return -1; }
int sel_online_count(void) { return 0; }
void sel_online_flip(int i) { (void)i; }
int sel_prof_count(void) { return 0; }
const char *sel_prof_name(int k) { (void)k; return ""; }
int sel_prof_now(void) { return -1; }
int sel_prof_kept(void) { return 0; }
int sel_prof_new(void) { return 0; }
int sel_prof_load(int k) { (void)k; return 0; }
int sel_prof_rename(const char *n) { (void)n; return 0; }
void sel_prof_delete(void) {}
int sel_button_box(float box[4]) { (void)box; return 0; }
int sel_button_hand(void) { return 0; }
int sel_take_open(void) { return 0; }
#endif
