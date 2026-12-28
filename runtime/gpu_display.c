/* Display options: display.ini (SSBU_DISPLAY=<file>, else config/display.ini: config_folder.h), written
 * with the defaults and their documentation when it does not exist.
 *
 * The window: windowed (resizable, kept 16:9 while dragged), borderless over its monitor, or
 * "fullscreen" (borderless and topmost: no display mode change). F11 or Alt+Enter switches
 * between the window and the full-screen form and back. The game's picture is drawn 16:9,
 * centred, with black bars when the window or monitor has another shape.
 *
 * Pacing: the game sees one display refresh per frame at 60 a second (ipc_vi.c's vsync thread
 * waits in display_wait_tick).
 *   clock    a precise 60.000 Hz clock; a frame is shown at the monitor's next refresh.
 *   vrr      the same clock, and each frame goes to the screen the moment it is ready
 *            (DXGI_PRESENT_ALLOW_TEARING): with G-Sync / FreeSync it is shown for exactly
 *            16.7 ms; without, it tears.
 *   display  the monitor's own refreshes (every 1st/2nd/4th at 60/120/240 Hz): every frame is
 *            on screen equally long, but the game then runs at the monitor's real rate (59.94
 *            frames a second on a 59.94 Hz monitor). Falls back to the clock on other rates.
 * frame_rate (60, 120 or 240) multiplies the refreshes the game sees: 120 or 240 a second, the game's
 * main loop running once at each and its logic still 60 times a second (hle_frame_rate.c sets the
 * game's frame scheduler for it, as Smash Ultimate's 120/240 FPS exefs mods do on the console). The
 * clock then ticks 120/240 times a second; `display` pacing follows a monitor whose rate is that
 * many refreshes or a multiple of it, else the clock; the renderers never block on the monitor
 * (FIFO / sync interval 1) then. Online matches, SSBU_SPEED and run-ahead stay at 60 (display_refresh_mult).
 * SSBU_WINDOW, SSBU_WINDOW_SIZE (WxH) and SSBU_PACING override the file (test runs).
 *
 * Linux: the window is SDL's, made and run by linux/window.c with this file's settings
 * (display_window_mode ...); borderless and fullscreen are both SDL's desktop full screen.
 * DXVK presents at once at sync interval 0 (Vulkan's immediate mode) whatever the pacing, so
 * clock and vrr differ only in the flag; display falls back to the clock (DXVK's WaitForVBlank
 * only sleeps a refresh).
 *
 * macOS: the window is SDL's too, made and run by macos/window.m; its size is in points (a
 * Retina display has 2 x 2 pixels a point), and borderless and fullscreen are both macOS's own
 * full screen, a space of its own. vrr asks the renderer to show each frame at once rather than
 * at the display's next refresh (the flag), and display waits for the display's refreshes with
 * a display link (rt_window_wait_vblank). The clock sleeps on the shim's waitable timer, as on
 * Linux: a kqueue timer marked critical (macos/platform.c's rt_sleep_until_ns), which the system
 * does not put off to wake with others (mach_wait_until's sleeps come a millisecond or more late). */
#define _WIN32_WINNT 0x0A00
#define COBJMACROS
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>

#include "config_folder.h"
#include "display.h"
#include "host.h"
#include "settings.h"
#include "testrun.h"
#include <wchar.h>
#ifndef __APPLE__
#include <dxgi.h>
#endif
#ifdef _WIN32
#include "monitor_rate.h"
#include "gpu_display_loading.inc"   /* (the loading animation until the game's first present, Windows) */
#endif

enum { MODE_WINDOWED = DISPLAY_WINDOWED, MODE_BORDERLESS = DISPLAY_BORDERLESS, MODE_FULLSCREEN = DISPLAY_FULLSCREEN };

static struct {
    int mode, width, height, latency, hide_cursor, overlay, low_latency;
    Pacing pacing;
    int loaded;
    char gpu[64];
    float render_scale;   /* 0: auto */
    double speed;         /* SSBU_SPEED (test runs): 1 normal */
    int renderer;         /* RENDERER_* (renderer.h) */
    char aspect[16];      /* the picture shape: "16:9", "auto" or "W:H" (docs/ULTRAWIDE-CONTEXT.md) */
    int view;             /* VIEW_* (display.h) */
    int uw_online;        /* experimental_ultrawide_online: the picture shape kept in online matches (read at the start) */
    int timer;            /* TIMER_* (display.h): where a fight's timer is drawn */
} cfg = {MODE_WINDOWED, 1280, 720, 3, 1, 1, 1, PACING_CLOCK, 0, "auto", 1.0f, 1.0, RENDERER_DEFAULT, "16:9", VIEW_HYBRID, 0, TIMER_RIGHT};
static int cfg_mouse_cursor = 1, cfg_mouse_lock = 1;   /* (display.ini mouse_cursor, mouse_lock: on unless 0) */

static int cfg_runahead;   /* display.ini's runahead (display_runahead) */
static int cfg_frame_rate = 60;   /* display.ini's frame_rate: 60 to 360, any whole number (display_frame_rate) */
static int cfg_motion;             /* display.ini's motion: 0 off, 1 interpolate, 2 extrapolate (display_motion) */
static int cfg_frame_preview;      /* display.ini's frame_preview: 0 off, 1 on (display_frame_preview) */
static int cfg_motion_replay;      /* display.ini's motion_replay: 0 off, 1 on (display_motion_replay) */
static int cfg_online_high_fps = 1;   /* display.ini's online_high_fps: 0 off, 1 on - the default (display_online_high_fps) */
static int cfg_online_hold_rate;      /* display.ini's online_hold_rate: 1 never steps down online (display_online_hold_rate) */
static int cfg_online_only_two = 1;       /* display.ini's online_1v1_only (display_online_only_two) */
static int cfg_online_omega_fd;       /* display.ini's online_omega_fd: 1 Final Destination alone (display_online_omega_fd) */
static int cfg_motion_lead = 1;        /* display.ini's motion_lead: with motion = real, the fighters drawn ahead (display_motion_lead) */
static int cfg_motion_fighters = 1;   /* display.ini's motion_fighters: the characters' own animation blended too (display_motion_fighters) */

static const char DEFAULT_INI[] =
    "; display.ini: the game's window and the pacing of its frames. Read when the game starts; the\n"
    "; settings menu (Esc in the game) changes it too.\n"
    "; Delete this file to get it written again with the defaults. A line starting with ';' is a comment.\n"
    "\n"
    "; window = windowed | borderless | fullscreen\n"
#ifdef _WIN32
    ";   windowed:   a normal window, kept 16:9 while you resize it.\n"
    ";   borderless: no frame, covering the monitor the window is on.\n"
    ";   fullscreen: borderless and always on top (the monitor keeps its resolution).\n"
#elif defined __APPLE__
    ";   windowed:   a normal window, kept 16:9 while you resize it.\n"
    ";   borderless, fullscreen: macOS's full screen, a space of its own on the window's display (it keeps\n"
    ";               its resolution, and Game Mode turns on): what the window's green button does.\n"
    "; Option+Return or Ctrl+Cmd+F (also fn+F, and F11 if macOS leaves it to the game) switches between\n"
    "; the window and full screen while playing.\n"
#else
    ";   windowed:   a normal window; the picture stays 16:9 inside it, with black bars.\n"
    ";   borderless, fullscreen: the desktop's full screen on the window's monitor (it keeps its resolution).\n"
#endif
#ifndef __APPLE__
    "; F11 or Alt+Enter switches between the window and full screen while playing.\n"
#endif
    "window = windowed\n"
#ifdef _WIN32
    "; width, height: the window's inside, at 100% display scaling (scaled with Windows' setting).\n"
#elif defined __APPLE__
    "; width, height: the window's inside in points (macOS's screen units: 2 x 2 pixels on a Retina display).\n"
#else
    "; width, height: the window's inside, in the desktop's units (scaled ones on a scaled Wayland desktop).\n"
#endif
    "width = 1280\n"
    "height = 720\n"
    "\n"
    "; pacing = clock | vrr | display\n"
#ifdef _WIN32
    ";   clock:   a steady 60 frames a second; each is shown at the monitor's next refresh.\n"
    ";   vrr:     for G-Sync / FreeSync monitors: each frame is shown the moment it is ready, so every\n"
    ";            frame stays on screen exactly 16.7 ms. Best with window = borderless. Tears without VRR.\n"
    ";   display: follow the monitor's refreshes (60, 120 or 240 Hz only; else as clock). The game then\n"
    ";            runs at the monitor's exact rate, e.g. 59.94 frames a second.\n"
#elif defined __APPLE__
    ";   clock:   a steady 60 frames a second; each is shown at the display's next refresh.\n"
    ";   vrr:     the same clock, and each frame is shown the moment it is ready: in full screen on a ProMotion\n"
    ";            or Adaptive-Sync display every frame stays on screen exactly 16.7 ms (without one it may\n"
    ";            tear). A window is still shown at the desktop's refreshes.\n"
    ";   display: follow the display's refreshes (60, 120 or 240 Hz only; else as clock). The game then\n"
    ";            runs at the display's exact rate, e.g. 59.94 frames a second.\n"
#else
    ";   clock:   a steady 60 frames a second, each presented the moment it is ready. A compositing\n"
    ";            desktop shows it at its next refresh; in full screen without one it may tear\n"
    ";            (DXVK_CONFIG=\"dxgi.tearFree = True\" in the environment prevents that).\n"
    ";   vrr:     the same clock, for FreeSync / G-Sync monitors with VRR on in the desktop or driver:\n"
    ";            every frame stays on screen exactly 16.7 ms. Best with window = fullscreen.\n"
    ";   display: as clock (Linux has no wait for the monitor's refresh here).\n"
#endif
    "pacing = clock\n"
    "; frame_rate = 60 to 360, any whole number (90, 144, 165, 240...): how many frames a second the game draws and reads the controllers.\n"
    ";   Its logic stays at 60 frames a second (the game's own frame scheduler, set as Smash Ultimate's\n"
    ";   120/240 FPS mods set it), so it plays at its normal speed. Online matches always run at 60.\n"
    ";   The PC has to keep up: a frame it misses is a slowdown. Smoothest on a 120/240 Hz or VRR monitor.\n"
    "frame_rate = 60\n"
    "; motion = off | interpolate | extrapolate | real: with frame_rate 120 or 240, the pictures between two logic frames show\n"
    ";   the characters and the camera moving between them instead of standing still (the logic, and every timing in it,\n"
    ";   is the same). interpolate: smooth, each logic frame fully shown when a 60 frames a second picture would show it.\n"
    ";   extrapolate: no later than the game's own picture, guessing ahead (a slight overshoot when something turns at once).\n"
    ";   real: at 120, 240 and 360 in offline fights the game itself poses every picture; in online matches the same poses are\n"
    ";   drawn from its whole frames, the game untouched. Elsewhere as extrapolate.\n"
    "motion = off\n"
    "; motion_lead = on | off | more: with motion = real, the fighters are drawn ahead by the time their steps take: no later than\n"
    ";   extrapolate (on), or 12.5 ms sooner still (more). off: the game's own poses, up to 3/4 of a 60 Hz frame later.\n"
    "motion_lead = on\n"
    "; motion_fighters = on | off: with motion on, the characters' own animation (their bones) blended too, joint by joint.\n"
    ";   off: the camera, the stage and the effects move at frame_rate and the characters animate at the game's 60.\n"
    "motion_fighters = on\n"
    "; motion_replay = off | on (Vulkan): with motion on and frame_rate above 60, in offline fights the game prepares 60\n"
    ";   pictures a second and the renderer draws the ones between by running each picture's work again with the moving\n"
    ";   parts blended: about a quarter of the game's per-picture work. Logic and timing are the same. Off online.\n"
    "motion_replay = off\n"
    "; frame_preview = off | on (experimental, offline fights, a game started offline): the pictures between logic frames\n"
    ";   drawn by the game itself, run ahead on a copy (SSBU_FRAME_PREVIEW=1 was its switch).\n"
    "; online_high_fps = on | off: frame_rate kept in online matches, rollback on or off, whatever the others have set; a PC\n"
    ";   that cannot hold its rate for 5 s in a fight steps down (240 to 120) for the rest of it. Off: online at 60.\n"
    "frame_preview = off\n"
    "online_high_fps = on\n"
    "; online_hold_rate = off | on (experimental): with High frame rate online, never step down in a fight that can't hold\n"
    ";   the rate (the 5 s rule): only for a PC strong enough to hold frame_rate.\n"
    "online_hold_rate = off\n"
    "; online_omega_fd = off | on: online, when the match is on an Omega stage and this game draws it, Final Destination\n"
    ";   itself is drawn. The other player's draw, and stages of the other forms, stay as they are.\n"
    "online_omega_fd = off\n"
    "; online_1v1_only = on | off: in Quickplay the preferred rules are 1-on-1, and a room of three or four players is\n"
    ";   left by itself (rollback plays two)\n"
    "online_1v1_only = on\n"
    "; latency = 1-3: how many frames the graphics card may work ahead. Lower is more responsive.\n"
    ";   (the Vulkan renderer keeps 2 at least: with 1 the processor and the card wait for each other every frame)\n"
    "latency = 3\n"
    "; low_latency = 1: the game starts each frame later, as late as it can and still be ready for the next\n"
    ";   refresh, so it reads the controller later: up to most of a frame less input delay. 0: at the refresh.\n"
    "low_latency = 1\n"
    "; hide_cursor = 1: hide the mouse pointer over the game after 2 seconds without moving it.\n"
    "hide_cursor = 1\n"
    "; overlay = 1: show the frame rate in the corner from the start (F1 shows or hides it while playing).\n"
    ";   2: with the details that F2 adds.\n"
    "overlay = 1\n"
    "; volume = 0-100: the game's whole sound, over its own sound settings (0 is silent). The settings menu changes it while playing.\n"
    "volume = 100\n"
    "; ui_language: auto follows the system UI language; en and zh-CN are supplied (locales/ adds more).\n"
    ";   Shared by the launcher and external menu; independent of the game's language. SSBU_UI_LANGUAGE overrides it.\n"
    "ui_language = auto\n"
    "; overlay_...: how the frame rate display looks, where it is and how big (Settings > Display > Frame rate display changes these with the mouse).\n"
    "overlay_scale = 1\n"
    "; net_ping = 1: in an online rollback fight, each other player's ping and the input delay in use, by the HUD\n"
    ";   (0: hidden; SSBU_NET_PING=0/1 wins over it).\n"
    "net_ping = 1\n"
    "\n"
    "; render_scale = 1 | auto | a number from 0.5 to 4\n"
    ";   The game draws its pictures at 1920x1080. render_scale draws them this many times as wide and\n"
    ";   as tall: sharper on a bigger screen, more work for the graphics card (2 = four times the pixels).\n"
#ifdef __APPLE__
    ";   auto: as many pixels as the picture has in the window when the game starts, at least 1: 1.33 for\n"
    ";   a 1280x720 window on a Retina display (2 x 2 pixels a point); in full screen, the screen's. A\n"
    ";   bigger picture than the window is shrunk to fit.\n"
#else
    ";   auto: as many pixels as the picture has in the window when the game starts (1.33 on a 2560x1440\n"
    ";   monitor with window = borderless), at least 1. A bigger picture than the window is shrunk to fit.\n"
#endif
    "render_scale = 1\n"
    "\n"
    "; aspect = 16:9 | auto | 21:9 | 32:9 (or any width:height up to 32:9) | window\n"
    ";   The picture's shape. 16:9 is the game as it was made. A wider shape shows more at the sides\n"
    ";   without stretching anything, and fights play exactly as at 16:9. 21:9 and 32:9 match the\n"
    ";   monitor when it is close to that shape; auto is the monitor's. Online matches are at 16:9.\n"
    ";   window: whatever shape the window has - drag it to any size, wider than 32:9 too.\n"
    "aspect = 16:9\n"
    "; view = wide | zoomed | hybrid (with a picture wider than 16:9)\n"
    ";   wide:   the 16:9 view with the sides added at the same zoom (it can show past the stage).\n"
    ";   zoomed: the game frames the fight for the wider picture: closer, kept on the stage.\n"
    ";   hybrid: wide, but zoomed in just enough to keep the picture on the stage.\n"
    "view = hybrid\n"
    "; timer = right | center | left | hidden\n"
    ";   Where a fight's timer is drawn: right is the game's own place, at the picture's top-right corner.\n"
    "timer = right\n"
#ifdef _WIN32
    "\n"
    "; gpu = auto, or part of a graphics card's name (e.g. nvidia, radeon, intel)\n"
    ";   auto: the fastest card. On a laptop with two, the NVIDIA or AMD one, not the processor's own.\n"
    ";   The game's log (build\\play.log) lists the cards it found at its start.\n"
    "gpu = auto\n"
#endif
#ifndef __APPLE__
    "\n"
#ifdef _WIN32
    "; renderer = auto | direct3d11 | vulkan\n"
    ";   auto:       Vulkan on an AMD, NVIDIA or Intel graphics card, Direct3D 11 on any other (and whenever Vulkan cannot\n"
    ";               start, or stopped the game in its first seconds twice in a row).\n"
    ";   direct3d11: Direct3D 11 on any card.\n"
    ";   vulkan:     Vulkan on any card (Direct3D 11 if it cannot start; the log says why).\n"
#elif defined(__linux__)
    "; renderer = auto | direct3d11 | vulkan\n"
    ";   auto:       Vulkan, and DXVK (Direct3D 11 on Vulkan) whenever Vulkan cannot start, or stopped the game in its\n"
    ";               first seconds twice in a row.\n"
    ";   direct3d11: DXVK.\n"
    ";   vulkan:     Vulkan (DXVK if it cannot start; the log says why).\n"
#else
    "; renderer = dxvk | vulkan\n"
    ";   dxvk:   Direct3D 11 through DXVK, the renderer the game is played and tested with.\n"
    ";   vulkan: the Vulkan renderer, in development. Until it can draw the game, the game checks Vulkan\n"
    ";           on this PC at its start, says what it found in its log, and draws as before.\n"
#endif
    "renderer = " RENDERER_DEFAULT_NAME "\n"
#endif
    ;

static void parse_window(const char *v) {
    if (!_stricmp(v, "windowed")) cfg.mode = MODE_WINDOWED;
    else if (!_stricmp(v, "borderless")) cfg.mode = MODE_BORDERLESS;
    else if (!_stricmp(v, "fullscreen")) cfg.mode = MODE_FULLSCREEN;
    else fprintf(stderr, "[display] window is windowed, borderless or fullscreen, not '%s'\n", v);
}

/* motion = off | interpolate | extrapolate */
static int parse_motion(const char *v, const char *where) {
    if (!_stricmp(v, "off") || !strcmp(v, "0")) return 0;
    if (!_stricmp(v, "interpolate") || !strcmp(v, "1")) return 1;
    if (!_stricmp(v, "extrapolate") || !strcmp(v, "2")) return 2;
    if (!_stricmp(v, "real") || !strcmp(v, "3")) return 3;   /* (hle_frame_rate.c native_frame; blended as extrapolate where it can't be) */
    fprintf(stderr, "[display] %s: motion is off, interpolate, extrapolate or real, not '%s': off it is\n", where, v);
    return 0;
}

/* frame_rate = 60 to 360 */
static int parse_frame_rate(const char *v, const char *where) {
    char *end;
    long n = strtol(v, &end, 10);
    while (*end == ' ' || *end == '\t') end++;
    if (end != v && !*end && n >= 60 && n <= 360) return (int)n;
    fprintf(stderr, "[display] %s: frame_rate is a whole number from 60 to 360, not '%s': %d it is\n", where, v, end != v && n > 360 ? 360 : 60);
    return end != v && n > 360 ? 360 : 60;
}

static void parse_pacing(const char *v) {
    if (!_stricmp(v, "clock")) cfg.pacing = PACING_CLOCK;
    else if (!_stricmp(v, "vrr")) cfg.pacing = PACING_VRR;
    else if (!_stricmp(v, "display")) cfg.pacing = PACING_DISPLAY;
    else fprintf(stderr, "[display] pacing is clock, vrr or display, not '%s'\n", v);
}

/* render_scale = auto, or a number from 0.5 to 4 (1: the game's own 1920x1080). */
static void parse_render_scale(const char *v) {
    char *end;
    double x = strtod(v, &end);
    if (!_stricmp(v, "auto")) cfg.render_scale = 0;
    else if (end != v && x >= 0.5 && x <= 4) cfg.render_scale = (float)x;
    else { fprintf(stderr, "[display] render_scale is auto or a number from 0.5 to 4, not '%s': 1 it is\n", v); cfg.render_scale = 1; }
}

/* view = wide | zoomed | hybrid */
static void parse_view(const char *v, const char *where) {
    if (!_stricmp(v, "wide")) cfg.view = VIEW_WIDE;
    else if (!_stricmp(v, "zoomed")) cfg.view = VIEW_ZOOMED;
    else if (!_stricmp(v, "hybrid")) cfg.view = VIEW_HYBRID;
    else fprintf(stderr, "[display] %s: view is wide, zoomed or hybrid, not '%s': hybrid it is\n", where, v);
}

/* timer = right | center | left | hidden */
static void parse_timer(const char *v, const char *where) {
    if (!_stricmp(v, "right")) cfg.timer = TIMER_RIGHT;
    else if (!_stricmp(v, "center")) cfg.timer = TIMER_CENTER;
    else if (!_stricmp(v, "left")) cfg.timer = TIMER_LEFT;
    else if (!_stricmp(v, "hidden")) cfg.timer = TIMER_HIDDEN;
    else fprintf(stderr, "[display] %s: timer is right, center, left or hidden, not '%s': right it is\n", where, v);
}

/* renderer = d3d11 | dxvk | metal (the system's own: renderer.h) | vulkan */
static void parse_renderer(const char *v, const char *where) {
    int r = renderer_parse(v);
#ifndef __APPLE__
    if (r < 0) fprintf(stderr, "[display] %s: renderer is auto, direct3d11 or vulkan, not '%s': auto it is\n", where, v);
#else
    if (r < 0) fprintf(stderr, "[display] %s: renderer is %s or vulkan, not '%s': %s it is\n", where, RENDERER_DEFAULT_NAME, v, RENDERER_DEFAULT_NAME);
#endif
    cfg.renderer = r < 0 ? RENDERER_DEFAULT : r;
}

static float overlay_scale = 1;   /* overlay_scale = 0.25-2 */
static int net_ping = 1;          /* net_ping = 0/1: the ping overlay (net_ping.h) */
static void parse_overlay_scale(const char *v) {
    char *end;
    double x = strtod(v, &end);
    if (end != v && x >= 0.25 && x <= 6) overlay_scale = (float)x;
    else fprintf(stderr, "[display] overlay_scale is a number from 0.25 to 6, not '%s': 1 it is\n", v);
}

static char *trim(char *s) {
    while (*s == ' ' || *s == '\t') s++;
    char *e = s + strlen(s);
    while (e > s && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r' || e[-1] == '\n')) *--e = 0;
    return s;
}

const char *display_ini_path(void) {
    const char *env = getenv("SSBU_DISPLAY");
    return env && *env ? env : config_path(CONFIG_DISPLAY);
}

const char *display_default_ini(void) { return DEFAULT_INI; }

static BOOL CALLBACK load_once(PINIT_ONCE once, PVOID param, PVOID *ctx) {
    (void)once; (void)param; (void)ctx;
    const char *env = getenv("SSBU_DISPLAY"), *path = display_ini_path();
    FILE *f = fopen(path, "r");
    if (!f && !(env && *env)) {
        FILE *w = fopen(path, "w");
        if (w) { fputs(DEFAULT_INI, w); fclose(w); fprintf(stderr, "[display] wrote the default %s\n", path); }
        f = fopen(path, "r");
    }
    char line[256], renderer_line[64] = "", renderer_menu[64] = "";
    while (f && fgets(line, sizeof line, f)) {
        char *s = trim(line), *eq;
        if (*s == ';' || *s == '#' || *s == '[' || !(eq = strchr(s, '='))) continue;
        *eq = 0;
        char *key = trim(s), *value = trim(eq + 1);
        for (char *p = value; *p; p++) if ((*p == ';' || *p == '#') && p > value && (p[-1] == ' ' || p[-1] == '\t')) { *p = 0; value = trim(value); break; }
        if (!_stricmp(key, "window")) parse_window(value);
        else if (!_stricmp(key, "width")) cfg.width = atoi(value);
        else if (!_stricmp(key, "height")) cfg.height = atoi(value);
        else if (!_stricmp(key, "pacing")) parse_pacing(value);
        else if (!_stricmp(key, "frame_rate")) cfg_frame_rate = parse_frame_rate(value, path);
        else if (!_stricmp(key, "motion")) cfg_motion = parse_motion(value, path);
        else if (!_stricmp(key, "frame_preview")) cfg_frame_preview = !_stricmp(value, "on") || !strcmp(value, "1") || !_stricmp(value, "true");
        else if (!_stricmp(key, "motion_replay")) cfg_motion_replay = !_stricmp(value, "on") || !strcmp(value, "1") || !_stricmp(value, "true");
        else if (!_stricmp(key, "online_high_fps")) cfg_online_high_fps = !_stricmp(value, "on") || !strcmp(value, "1") || !_stricmp(value, "true");
        else if (!_stricmp(key, "online_hold_rate")) cfg_online_hold_rate = !_stricmp(value, "on") || !strcmp(value, "1") || !_stricmp(value, "true");
        else if (!_stricmp(key, "motion_lead")) cfg_motion_lead = !_stricmp(value, "more") || !strcmp(value, "2") ? 2 : !(!_stricmp(value, "off") || !strcmp(value, "0"));
        else if (!_stricmp(key, "motion_fighters")) cfg_motion_fighters = !(!_stricmp(value, "off") || !_stricmp(value, "0") || !_stricmp(value, "false"));
        else if (!_stricmp(key, "latency")) cfg.latency = atoi(value);
        else if (!_stricmp(key, "low_latency")) cfg.low_latency = atoi(value) != 0;
        else if (!_stricmp(key, "runahead")) (void)value;   /* (ignored: run-ahead is off for everyone, issue #250; SSBU_RUNAHEAD only) */
        else if (!_stricmp(key, "hide_cursor")) cfg.hide_cursor = atoi(value) != 0;
        else if (!_stricmp(key, "mouse_cursor")) cfg_mouse_cursor = atoi(value) != 0;
        else if (!_stricmp(key, "mouse_lock")) cfg_mouse_lock = atoi(value) != 0;
        else if (!_stricmp(key, "overlay")) cfg.overlay = atoi(value) == 2 ? 2 : atoi(value) != 0;
        else if (!_stricmp(key, "overlay_scale")) parse_overlay_scale(value);
        else if (!_strnicmp(key, "overlay_", 8) || !_strnicmp(key, "news_tab", 8) || !_stricmp(key, "show_advanced")) {}   /* (gpu_overlay.c's hud_load; gpu_menu.c) */
        else if (!_stricmp(key, "net_ping")) net_ping = atoi(value) != 0;
        else if (!_stricmp(key, "gpu")) snprintf(cfg.gpu, sizeof cfg.gpu, "%s", value);
        else if (!_stricmp(key, "render_scale")) parse_render_scale(value);
        else if (!_stricmp(key, "renderer")) { parse_renderer(value, path); snprintf(renderer_line, sizeof renderer_line, "%s", value); }
        else if (!_stricmp(key, "renderer_menu")) snprintf(renderer_menu, sizeof renderer_menu, "%s", value);
        else if (!_strnicmp(key, "menu_", 5) || !_stricmp(key, "music_volume") || !_stricmp(key, "effects_volume") || !_stricmp(key, "voice_volume") || !_stricmp(key, "equalization") || !_stricmp(key, "main_menu_text")) {}   /* (Settings > Theme: gpu_menu.c's look_load, hle_menu_bg.c) */
        else if (!_stricmp(key, "ui_language")) {}   /* (ui_locale.h reads it for the external menu) */
        else if (!_stricmp(key, "aspect")) snprintf(cfg.aspect, sizeof cfg.aspect, "%s", value);
        else if (!_stricmp(key, "view")) parse_view(value, path);
        else if (!_stricmp(key, "timer")) parse_timer(value, path);
        else if (!_stricmp(key, "volume")) {}   /* (the master volume: ipc_audio.c's audio_master_volume reads it) */
        else if (!_stricmp(key, "language")) {}   /* (the game's language: hle_env.c reads it) */
        else if (!_stricmp(key, "online_1v1_only")) cfg_online_only_two = !_stricmp(value, "on") || !strcmp(value, "1") || !_stricmp(value, "true");
        else if (!_stricmp(key, "online_omega_fd")) cfg_online_omega_fd = !_stricmp(value, "on") || !strcmp(value, "1") || !_stricmp(value, "true");
        else if (!_stricmp(key, "experimental_ultrawide_online")) cfg.uw_online = atoi(value) != 0;
        else fprintf(stderr, "[display] %s: unknown setting '%s'\n", path, key);
    }
    if (f) fclose(f);
#ifdef _WIN32
    /* (#429) renderer = d3d11 is the old spelling, auto since #245 (renderer.h). The launcher of the v0.3.0 alphas still
     * writes it at every Play for its "Direct3D 11 (default)", which also put the settings menu's choice back to auto -
     * Vulkan on an AMD card - at the next start. renderer_menu is the menu's last choice, a key that launcher never
     * writes: under that old spelling the menu's choice stands. Any other renderer value (auto, direct3d11, vulkan:
     * the menu's, today's launcher's, a hand-written one) is taken as it is, and a d3d11 never touched stays auto. */
    if (renderer_menu[0] && !_stricmp(renderer_line, "d3d11") && renderer_parse(renderer_menu) >= 0) {
        cfg.renderer = renderer_parse(renderer_menu);
        fprintf(stderr, "[display] %s: renderer = d3d11 (written by an older launcher) and renderer_menu = %s (the settings menu's choice): %s\n",
                path, renderer_menu, renderer_name(cfg.renderer));
    }
#endif
    if ((env = getenv("SSBU_GPU")) && *env) snprintf(cfg.gpu, sizeof cfg.gpu, "%s", env);
    if ((env = getenv("SSBU_WINDOW")) && *env) parse_window(env);
    if ((env = getenv("SSBU_PACING")) && *env) parse_pacing(env);
    if ((env = getenv("SSBU_FRAME_RATE")) && *env) cfg_frame_rate = parse_frame_rate(env, "SSBU_FRAME_RATE");
    if ((env = getenv("SSBU_MOTION")) && *env) cfg_motion = parse_motion(env, "SSBU_MOTION");
    if ((env = getenv("SSBU_MOTION_REPLAY")) && *env) cfg_motion_replay = *env == '1';
    if ((env = getenv("SSBU_FRAME_PREVIEW")) && *env) cfg_frame_preview = *env == '1';   /* (the old test switches: over the settings when set) */
    if ((env = getenv("SSBU_RB_HIGH_FPS")) && *env) cfg_online_high_fps = *env == '1';
    if ((env = getenv("SSBU_MOTION_LEAD")) && *env) cfg_motion_lead = !_stricmp(env, "more") || *env == '2' ? 2 : !(!_stricmp(env, "off") || *env == '0');
    if ((env = getenv("SSBU_MOTION_FIGHTERS")) && *env) cfg_motion_fighters = !(!_stricmp(env, "off") || *env == '0');
    if ((env = getenv("SSBU_LOW_LATENCY")) && *env) cfg.low_latency = atoi(env) != 0;
    if ((env = getenv("SSBU_WINDOW_SIZE")) && *env) sscanf(env, "%dx%d", &cfg.width, &cfg.height);
    if ((env = getenv("SSBU_RENDER_SCALE")) && *env) parse_render_scale(env);
    if ((env = getenv("SSBU_RENDERER")) && *env) parse_renderer(env, "SSBU_RENDERER");
    if ((env = getenv("SSBU_ASPECT")) && *env) snprintf(cfg.aspect, sizeof cfg.aspect, "%s", env);
    if ((env = getenv("SSBU_VIEW")) && *env) parse_view(env, "SSBU_VIEW");
    if ((env = getenv("SSBU_TIMER")) && *env) parse_timer(env, "SSBU_TIMER");
    if (!speed_parse(env = getenv("SSBU_SPEED"), &cfg.speed))
        fprintf(stderr, "[display] SSBU_SPEED is a number of times 60 frames a second, up to %g (0: uncapped), not '%s': normal speed\n", SPEED_MAX, env);
    if (cfg.width < 320) cfg.width = 320;
    if (cfg.height < 180) cfg.height = 180;
    if (cfg.latency < 1) cfg.latency = 1;
    if (cfg.latency > 3) cfg.latency = 3;
    cfg.loaded = 1;
    return TRUE;
}

static void load(void) {
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    InitOnceExecuteOnce(&once, load_once, NULL, NULL);
}

int display_latency(void) { load(); return cfg.latency; }
int display_low_latency(void) { load(); return cfg.low_latency; }
/* run-ahead's frames (display.ini; hle_rb_core.c reads it at each fight frame, SSBU_RUNAHEAD over it) */
static volatile LONG saved_runahead = -1;
int display_runahead(void) {
    load();
    int n = saved_runahead >= 0 ? (int)saved_runahead : cfg_runahead;
    return n < 0 ? 0 : n > 3 ? 3 : n;
}
void display_set_runahead(int frames) { InterlockedExchange(&saved_runahead, frames < 0 ? 0 : frames > 3 ? 3 : frames); }
/* frame_rate (display.ini, SSBU_FRAME_RATE over it; the settings menu changes it at once) */
static volatile LONG saved_frame_rate = -1;
int display_frame_rate(void) { load(); return saved_frame_rate > 0 ? (int)saved_frame_rate : cfg_frame_rate; }
static volatile LONG saved_motion = -1;
int display_motion(void) { load(); return saved_motion >= 0 ? (int)saved_motion : cfg_motion; }
static volatile LONG saved_motion_lead = -1;
int display_motion_lead(void) { load(); return saved_motion_lead >= 0 ? (int)saved_motion_lead : cfg_motion_lead; }   /* 0 off, 1 as extrapolate, 2 a picture more */
void display_set_motion_lead(int v) { InterlockedExchange(&saved_motion_lead, v < 0 ? 0 : v > 2 ? 2 : v); }
static volatile LONG saved_motion_fighters = -1;
int display_motion_fighters(void) { load(); return saved_motion_fighters >= 0 ? (int)saved_motion_fighters : cfg_motion_fighters; }
void display_set_motion_fighters(int on) { InterlockedExchange(&saved_motion_fighters, on ? 1 : 0); }
static volatile LONG saved_frame_preview = -1, saved_online_high_fps = -1;
int display_frame_preview(void) { load(); return saved_frame_preview >= 0 ? (int)saved_frame_preview : cfg_frame_preview; }
void display_set_frame_preview(int on) { InterlockedExchange(&saved_frame_preview, on ? 1 : 0); }
static volatile LONG saved_motion_replay = -1;
int display_motion_replay(void) { load(); return saved_motion_replay >= 0 ? (int)saved_motion_replay : cfg_motion_replay; }
void display_set_motion_replay(int on) { InterlockedExchange(&saved_motion_replay, on ? 1 : 0); }
int display_online_high_fps(void) { load(); return saved_online_high_fps >= 0 ? (int)saved_online_high_fps : cfg_online_high_fps; }
void display_set_online_high_fps(int on) { InterlockedExchange(&saved_online_high_fps, on ? 1 : 0); }
static volatile LONG saved_online_hold_rate = -1;
int display_online_hold_rate(void) { load(); return saved_online_hold_rate >= 0 ? (int)saved_online_hold_rate : cfg_online_hold_rate; }
void display_set_online_hold_rate(int on) { InterlockedExchange(&saved_online_hold_rate, on ? 1 : 0); }
static volatile LONG saved_online_only_two = -1;
int display_online_only_two(void) { load(); return saved_online_only_two >= 0 ? (int)saved_online_only_two : cfg_online_only_two; }
void display_set_online_only_two(int on) { InterlockedExchange(&saved_online_only_two, on ? 1 : 0); }
static volatile LONG saved_online_omega_fd = -1;
int display_online_omega_fd(void) { load(); return saved_online_omega_fd >= 0 ? (int)saved_online_omega_fd : cfg_online_omega_fd; }
void display_set_online_omega_fd(int on) { InterlockedExchange(&saved_online_omega_fd, on ? 1 : 0); }
void display_set_motion(int mode) { InterlockedExchange(&saved_motion, mode < 0 ? 0 : mode > 3 ? 3 : mode); }
void display_set_frame_rate(int fps) { InterlockedExchange(&saved_frame_rate, fps > 360 ? 360 : fps < 60 ? 60 : fps); }
int net_match_now(void);     /* (host.c: a networked match set up or under way) */
/* The refreshes the game sees in a 60 Hz frame now: frame_rate / 60, but 1 while a networked match is set up or under way
 * (both games count one main-loop pass a logic frame: rollback's safe points, its fixed clock, the delay netcode's
 * frames), with SSBU_SPEED (its refresh per frame shown) and with run-ahead (SSBU_RUNAHEAD: a pass is a logic frame). */
volatile int display_frame_rate_refused;   /* (hle_frame_rate.c: not this game's build or speed table: 60 stays) */
int game_fight_on(void);     /* (hle_fight_test.c) */
/* A movie (a Final Smash's, the menus') while frame_rate is above 60: the game's movie player is paced by its main loop's
 * passes as at 60, so at 240 refreshes a second it decoded 8 pictures a second instead of 24 and the movie crawled (and
 * ran too fast when a heavy stage made the PC miss refreshes): 2026-11-28 play.log, [movie] pace. So while the video
 * decoder works (gpu_host1x.c calls display_movie_job at each decode job) the game runs at 60 a second, and goes back
 * to frame_rate a second and a half after the last job. SSBU_MOVIE_AT_60=0: left at frame_rate. */
static volatile long long movie_job_at;   /* (rt_now_ns of the last decode job; 0: none yet) */
void display_movie_job(void) { movie_job_at = (long long)rt_now_ns(); }
int display_movie_playing(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_MOVIE_AT_60"); on = !(e && *e == '0'); }
    long long at = movie_job_at;
    if (!on || !at) return 0;
    long long since = (long long)rt_now_ns() - at;
    static volatile int said;
    int playing = since >= 0 && since < 1500000000ll;
    if (playing != said) {
        said = playing;
        fprintf(stderr, playing ? "[movie] a movie plays: the game at its own 60 frames a second until it ends\n"
                                : "[movie] the movie ended: frame_rate again\n");
    }
    return playing;
}
/* (2026-12-23: any rate, 90, 144, 165...) frame_rate as set, 60 to 360, in every offline
 * scene. Online the rate goes down to the nearest of 120, 240 and 360 under it: rollback counts whole passes a logic frame. */
static int refresh_wanted(void);
int display_refresh_hz(void) {
    int hz = refresh_wanted();
    return hz < 60 ? 60 : hz;
}
/* the refreshes a 60 Hz frame, a part of one counted whole (144: 3): what only asks whether it is above 60, or needs room */
int display_refresh_mult(void) { return (display_refresh_hz() + 59) / 60; }
static int refresh_wanted(void) {
    load();
    int fps = display_frame_rate();
    if (fps <= 60 || display_frame_rate_refused) return 60;
#ifndef _WIN32
    return 60;   /* (120/240 are Windows-only for now: net_match_now() does not see every networked match elsewhere) */
#endif
    static int runahead = -1;
    if (runahead < 0) { const char *e = getenv("SSBU_RUNAHEAD"); runahead = e && *e ? atoi(e) > 0 : 0; }
    if (cfg.speed != 1 || (runahead && !display_frame_preview())) return 60;   /* (frame preview: run-ahead 1's schedule at frame_rate's pictures, hle_rb_core.c) */
    static volatile int net_fight;   /* (a networked match seen: 60 until its fight is over, even if the match flag drops mid-fight) */
    /* SSBU_RB_HIGH_FPS=1 (experimental, both PCs): frame_rate 120/240 kept in rollback net matches. The rollback keys
     * pads, saves, hashes and the fight clock by logic frame then (hle_rb_core.c rb_high_fps_net), so a game at 120 and
     * one at 60 run the same logic frames. Without it, a net match runs at 60 as before. */
    /* (2026-12-06: the settings' online_high_fps only when every game of the match has it on - the handshake's flag,
     * hle_rb_core.c rb_high_fps_agreed - and kept through a fight there) */
    int rb_high_fps_net_on(void);
    int rb_high = rb_high_fps_net_on();
    /* (2026-12-11) High frame rate online on: this game keeps its frame rate in every online match - rollback's or the
     * game's own netcode, whatever the other games have set. The logic stays at 60 either way (the frame scheduler's
     * steps, rollback's pads keyed by logic frame), and a match with one game at 240 and the other at 60 stayed in step
     * (the owner's matches, both netcodes). Until then a match fell to 60 when the other game had it off, its flag had
     * not arrived as the fight started, or rollback was off. SSBU_ONLINE_HIGH_FPS_STRICT=1: as before (only when every
     * game has it on, and rollback only). */
    static int strict = -1;
    if (strict < 0) { const char *e = getenv("SSBU_ONLINE_HIGH_FPS_STRICT"); strict = e && *e == '1'; }
    if (!strict && display_online_high_fps()) rb_high = 1;
    if (rb_high && (net_match_now() || net_fight)) {
        net_fight = 0;
        if (display_movie_playing()) return 60;
        extern volatile LONG rt_online_cap;   /* (hle_frame_rate.c: a fight that could not hold the rate stepped down) */
        LONG cap = rt_online_cap;
        int on = fps >= 360 ? 360 : fps >= 240 ? 240 : fps >= 120 ? 120 : 60;
        return cap > 0 && 60 * cap < on ? 60 * (int)cap : on;
    }
    if (net_match_now()) { net_fight = 1; return 60; }
    if (net_fight) { if (game_fight_on()) return 60; net_fight = 0; }
    if (display_movie_playing()) return 60;   /* (a movie: at the game's own 60, display_movie_job) */
    return fps;
}
Pacing display_pacing(void) { load(); return cfg.pacing; }
const char *display_gpu(void) { load(); return cfg.gpu; }
float display_render_scale(void) { load(); return cfg.render_scale; }
int display_renderer(void) { load(); return cfg.renderer; }
/* The picture shape (display.ini aspect, SSBU_ASPECT over it): "W:H", a number, or auto (the primary
 * monitor's shape); 16:9 for anything not wider, at most 32:9 (the widest supported). 16:9 for online
 * matches (display_aspect_take) and, for the whole session, on macOS (Metal not ported yet): display_shape_locked. */
int game_fight_on(void);     /* (hle_fight_test.c) */
static void window_follow_shape(void);   /* (the window section: a windowed window takes the new shape) */
static volatile LONG size_pending;       /* (the menu's window size: the window's timer takes it, after an online fight) */
static volatile LONG window_sizing;      /* (Windows: the window or its edge being dragged) */
int display_window_sizing(void) { return window_sizing; }
int net_match_now(void);     /* (host.c: a networked match set up or under way) */
int display_shape_locked(void) {
    static int locked = -1;
    if (locked < 0) {
        load();
#ifdef __APPLE__
        locked = 1;   /* (Direct3D 11 and Vulkan draw wider pictures, on Windows and Linux; Metal not yet) */
#else
        locked = 0;
#endif
        if (locked && _stricmp(cfg.aspect, "16:9"))
            fprintf(stderr, "[display] picture shape 16:9 (aspect = %s set): not on macOS yet\n", cfg.aspect);
    }
    return locked;
}
/* The shape a setting names on a monitor of shape `monitor` (0: unknown). "21:9" is a name for several
 * shapes (2560x1080 is 2.37, 3440x1440 2.39, true 21:9 2.33: docs/ULTRAWIDE-CONTEXT.md), so a shape in
 * one of these ranges takes the monitor's own when that is in the same range: no bars in fullscreen. */
static float shape_for(const char *e, float monitor) {
    static const float RANGES[][2] = {{2.22f, 2.45f}, {3.38f, 3.73f}};   /* (the 21:9 class, the 32:9 class) */
    float a = 0, w, h;
    if (!_stricmp(e, "auto")) a = monitor;
    else if (sscanf(e, "%f:%f", &w, &h) == 2 && h > 0) a = w / h;
    else a = (float)atof(e);
    for (int i = 0; i < 2; i++)
        if (a >= RANGES[i][0] && a <= RANGES[i][1] && monitor >= RANGES[i][0] && monitor <= RANGES[i][1]) a = monitor;
    if (a > 32.0f / 9) a = 32.0f / 9;
    return a > 16.0f / 9 + 1e-3f ? a : 16.0f / 9;
}
/* aspect = window (2026-12-23): the picture has the shape of the window's inside, whatever the player
 * drags it to, wider than 32:9 too. The fight's camera and HUD follow it; the menus stop at 32:9 (host.c, menu_widening).
 * Taken once the size has been the same for a fifth of a second and nobody is dragging: every full-size target is made
 * again for it. Not narrower than 16:9 (bars above and below then). */
static volatile float window_shape;       /* (width over height of the window's inside, 0 not known yet) */
static volatile u64 window_shape_at;
int display_shape_free(void) { load(); return !_stricmp(cfg.aspect, "window") && !display_shape_locked(); }
static void note_inside(unsigned w, unsigned h) {
    if (!w || !h) return;
    float a = (float)w / (float)h;
    if (a != window_shape) { window_shape = a; window_shape_at = rt_now_ns(); }
}
static float free_shape(float a) {
    /* (past what a 16384-pixel target holds at this scale, the picture is drawn smaller - display_scale_for - down to
     * half the game's size: up to 29:1) */
    float most = 16000 / (1080 * 0.5f);
    if (a > most) a = most;
    return a > 16.0f / 9 + 0.004f ? a : 16.0f / 9;
}
static float shape_of(const char *e) {
    float monitor = 0;
    if (!_stricmp(e, "window")) {
        if (window_shape > 0) return free_shape(window_shape);
        if (cfg.mode == MODE_WINDOWED && cfg.height > 0) return free_shape((float)cfg.width / (float)cfg.height);
        e = "auto";   /* (full screen, before the window is up: the monitor's) */
    }
#ifdef _WIN32
    int mw = GetSystemMetrics(SM_CXSCREEN), mh = GetSystemMetrics(SM_CYSCREEN);   /* ponytail: the primary monitor's; the window's own if that matters */
    if (mw > 0 && mh > 0) monitor = (float)mw / (float)mh;
#elif defined(__linux__)
    float rt_monitor_shape(void);   /* (linux/window.c: the window's monitor, 0 before SDL's video starts) */
    monitor = rt_monitor_shape();
#endif
    return shape_for(e, monitor);
}
/* The shape drawn now, and the one asked for (the settings menu): the renderer takes it between two
 * frames (display_aspect_take). Offline at once, in fights too (only the picture changes: the fight is
 * the same, checked by replay); 16:9 for an online match, and around one never in its fight (a hitch). */
static volatile float shape_now, shape_want;
float display_aspect(void) {
    if (shape_now == 0) {
        load();
        shape_want = display_shape_locked() ? 16.0f / 9 : shape_of(cfg.aspect);
        shape_now = shape_want;
        if (shape_now != 16.0f / 9) fprintf(stderr, "[display] picture shape %.4g (aspect = %s), view %s\n", shape_now, cfg.aspect,
                                            cfg.view == VIEW_WIDE ? "wide" : cfg.view == VIEW_ZOOMED ? "zoomed" : "hybrid");
    }
    return shape_now;
}
/* the render scale to draw a picture of this shape at: no 1920x1080 target more than 16000 pixels wide */
float display_scale_for(float scale) {
    float most = 16000 / (1080 * display_aspect());
    return scale > most ? most : scale;
}
int display_aspect_take(void) {
    display_aspect();
    /* SSBU_TEST_ASPECT_CYCLE=<s> (test): 16:9, 21:9 and 32:9 asked for in turn, every s seconds */
    static double cycle = -1;
    if (cycle < 0) { const char *e = getenv("SSBU_TEST_ASPECT_CYCLE"); cycle = e ? atof(e) : 0; }
    if (cycle > 0 && !display_shape_locked()) {
        static const float SHAPES[] = {16.0f / 9, 21.0f / 9, 32.0f / 9};
        shape_want = SHAPES[(unsigned long long)((double)rt_now_ns() / (cycle * 1e9)) % 3];
    }
    static int for_online;   /* (the shape now is the one taken for an online match) */
    int net = !display_shape_locked() && net_match_now(), online = net && !cfg.uw_online;
    static int was_net;
    if (net != was_net) {   /* (the shape and view of each online match, in the log: docs/adr/0002) */
        was_net = net;
        if (net) fprintf(stderr, "[display] online match: picture shape %.4g, view %s%s\n", online ? 16.0f / 9 : shape_want,
                         cfg.view == VIEW_WIDE ? "wide" : cfg.view == VIEW_ZOOMED ? "zoomed" : "hybrid",
                         cfg.uw_online ? " (experimental: ultrawide online)" : " (held at 16:9)");
    }
    if (cycle <= 0 && display_shape_free() && !window_sizing && window_shape > 0 && rt_now_ns() - window_shape_at > 200000000ull) {
        float a = free_shape(window_shape);
        if (fabsf(a - shape_want) > 0.002f) shape_want = a;
    }
    float want = online ? 16.0f / 9 : shape_want;   /* (online matches: 16:9, owner 2026-11-11; unless the experimental unlock) */
    if (want == shape_now || ((net || for_online) && game_fight_on())) return 0;   /* (an online fight: never a hitch in it) */
    fprintf(stderr, "[display] picture shape now %.4g (was %.4g)%s%s\n", want, shape_now, online ? ", for an online match" : "",
            game_fight_on() ? ", in a fight" : "");
    shape_now = want;
    for_online = net;
    if (!display_shape_free()) window_follow_shape();   /* (free: the picture follows the window, not the window the picture) */
    return 1;
}
int display_view(void) { load(); return cfg.view; }
const char *display_aspect_setting(void) { load(); return cfg.aspect; }
/* The experimental unlock (settings' Experimental tab): this session's, and the one saved for the next start. */
static int uw_online_saved = -1;
int display_uw_online(void) { load(); return cfg.uw_online; }
int display_uw_online_saved(void) { load(); return uw_online_saved < 0 ? cfg.uw_online : uw_online_saved; }
void display_set_uw_online(int on) { uw_online_saved = on != 0; }
void display_set_aspect(const char *text) {
    display_aspect();
    snprintf(cfg.aspect, sizeof cfg.aspect, "%s", text);
    if (!display_shape_locked()) shape_want = shape_of(text);   /* (taken at the next frame: display_aspect_take) */
}
void display_set_view(int view) { load(); cfg.view = view; }   /* (at once: the views read it every frame) */
int display_timer(void) { load(); return cfg.timer; }
void display_set_timer(int timer) { load(); cfg.timer = timer; }   /* (at once: the HUD reads it every frame) */

/* (the settings menu) the render scale it saved: shown from now on, the renderer's own counts
 * only at the next start */
static float saved_render_scale;
static int render_scale_saved;
void display_set_render_scale(float scale) { load(); saved_render_scale = scale; render_scale_saved = 1; cfg.render_scale = scale; }
static int saved_renderer = -1;   /* (the same for the renderer: -1 none saved) */
void display_set_renderer(int renderer) { saved_renderer = renderer == RENDERER_VULKAN || renderer == RENDERER_D3D11 ? renderer : RENDERER_DEFAULT; }
static char saved_gpu[64];   /* (and the graphics card: the menu shows its choice at once, the card is picked at the next start) */
void display_set_gpu(const char *gpu) { snprintf(saved_gpu, sizeof saved_gpu, "%s", gpu && *gpu ? gpu : "auto"); }
int display_overlay(void) { load(); return cfg.overlay; }
float display_overlay_scale(void) { load(); return overlay_scale; }
int display_net_ping(void) {   /* (SSBU_NET_PING=0/1 wins over display.ini's net_ping; read once) */
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_NET_PING"); load(); on = e && *e ? e[0] != '0' : net_ping; }
    return on;
}

/* ---- the settings menu's changes ------------------------------------------------------- */
static volatile LONG asked_mode = -1, asked_latency;
/* The mode the window is in or was last asked for, for the menu. cfg.mode can't say: it keeps the
 * full-screen mode F11 goes back to, so it stays there while the window is windowed. */
static volatile int shown_mode = -1;
void display_note_mode(int mode) { shown_mode = mode; }

void display_settings(DisplaySettings *out) {
    load();
    *out = (DisplaySettings){shown_mode >= 0 ? shown_mode : cfg.mode, cfg.width, cfg.height, cfg.latency, cfg.hide_cursor, cfg.overlay, cfg.pacing, "", render_scale_saved ? saved_render_scale : cfg.render_scale};
    snprintf(out->gpu, sizeof out->gpu, "%s", saved_gpu[0] ? saved_gpu : cfg.gpu);
    out->renderer = saved_renderer >= 0 ? saved_renderer : cfg.renderer;
}

void display_set_pacing(Pacing pacing) { load(); cfg.pacing = pacing; }
void display_set_hide_cursor(int on) { load(); cfg.hide_cursor = on != 0; }
void display_set_latency(int frames) {
    load();
    cfg.latency = frames < 1 ? 1 : frames > 3 ? 3 : frames;
    InterlockedExchange(&asked_latency, cfg.latency);
}
int display_take_latency(void) { return (int)InterlockedExchange(&asked_latency, 0); }
int display_take_mode(void) { return (int)InterlockedExchange(&asked_mode, -1); }
void *gfx_window_handle(void);

#ifdef _WIN32
void display_dpi_aware(void) {
    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    BOOL (WINAPI *set)(DPI_AWARENESS_CONTEXT) =
        user32 ? (BOOL (WINAPI *)(DPI_AWARENESS_CONTEXT))(void *)GetProcAddress(user32, "SetProcessDpiAwarenessContext") : NULL;
    if (set) set(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
}
#else
void display_dpi_aware(void) {}   /* (SDL gives the window's pixels: linux/window.c) */
#endif

/* ---- the window --------------------------------------------------------------------- */
static volatile LONG pending_size;          /* client w << 16 | h, 0 = none */
#ifdef _WIN32
static volatile LONG monitor_changed = 1;
static MonitorRate rate;   /* (its thread: rate_on, below) */
static int current_mode, hidden_cursor;
static WINDOWPLACEMENT windowed_place = {sizeof(WINDOWPLACEMENT)};
static int have_place;
static POINT last_mouse;
static ULONGLONG last_mouse_at;

/* (FULL_STYLE's WS_MINIMIZEBOX | WS_SYSMENU: without them the borderless or full-screen window does not minimise from
 * its taskbar button or with Win+Down; with them it does, seen with the borderless window (the Alt+Space menu still
 * has no Minimize entry). Nothing is drawn, a WS_POPUP window has no title bar) */
static const DWORD WINDOWED_STYLE = WS_OVERLAPPEDWINDOW | WS_VISIBLE, FULL_STYLE = WS_POPUP | WS_VISIBLE | WS_MINIMIZEBOX | WS_SYSMENU;
static HWND game_window;

/* The frame's thickness around a client area at this DPI. */
static RECT frame_of(DWORD style, UINT dpi) {
    RECT r = {0, 0, 0, 0};
    AdjustWindowRectExForDpi(&r, style, FALSE, 0, dpi);
    return r;
}

static RECT monitor_rect(HWND h) {
    MONITORINFO mi = {sizeof mi};
    GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi);
    return mi.rcMonitor;
}

/* The configured windowed size at this window's DPI, centred on its monitor's work area. */
static RECT windowed_rect(HWND h) {
    UINT dpi = GetDpiForWindow(h);
    MONITORINFO mi = {sizeof mi};
    GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi);
    /* (the height is the setting; the width the picture's shape, so a wider shape gets no bars) */
    int ch = MulDiv(cfg.height, (int)dpi, 96), cw = display_shape_free() ? MulDiv(cfg.width, (int)dpi, 96) : (int)((float)ch * display_aspect() + 0.5f);
    RECT f = frame_of(WINDOWED_STYLE, dpi);
    RECT wa = mi.rcWork;
    int aw = wa.right - wa.left - (f.right - f.left), ah = wa.bottom - wa.top - (f.bottom - f.top);
    if (cw > aw && aw > 0) { ch = (int)((float)ch * aw / cw); cw = aw; }   /* (wider than the monitor: smaller, same shape) */
    if (ch > ah && ah > 0) { cw = (int)((float)cw * ah / ch); ch = ah; }
    int ww = cw + f.right - f.left, wh = ch + f.bottom - f.top;
    int x = wa.left + ((wa.right - wa.left) - ww) / 2, y = wa.top + ((wa.bottom - wa.top) - wh) / 2;
    if (x < wa.left) x = wa.left;
    if (y < wa.top) y = wa.top;
    return (RECT){x, y, x + ww, y + wh};
}

/* (SSBU_HEADLESS=1, test runs: the window stays off every screen whatever happens - two headless games came onto
 * the owner's desktop, 11-04; a monitor of another DPI sends WM_DPICHANGED with a rectangle on it) */
static int win_headless(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_HEADLESS"); v = e && !strcmp(e, "1"); }
    return v;
}
static void set_mode(HWND h, int mode) {
    if (mode == current_mode || win_headless()) return;
    if (current_mode == MODE_WINDOWED) have_place = GetWindowPlacement(h, &windowed_place);
    current_mode = mode;
    display_note_mode(mode);
    if (mode == MODE_WINDOWED) {
        SetWindowLongPtrW(h, GWL_STYLE, WINDOWED_STYLE);
        if (have_place) {
            SetWindowPos(h, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_FRAMECHANGED | SWP_NOACTIVATE);
            SetWindowPlacement(h, &windowed_place);
        } else {
            RECT r = windowed_rect(h);
            SetWindowPos(h, HWND_NOTOPMOST, r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_FRAMECHANGED | SWP_NOACTIVATE);
        }
    } else {
        RECT m = monitor_rect(h);
        SetWindowLongPtrW(h, GWL_STYLE, FULL_STYLE);
        SetWindowPos(h, mode == MODE_FULLSCREEN ? HWND_TOPMOST : HWND_NOTOPMOST, m.left, m.top, m.right - m.left, m.bottom - m.top,
                     SWP_FRAMECHANGED | SWP_NOACTIVATE);
    }
    fprintf(stderr, "[display] %s\n", mode == MODE_WINDOWED ? "windowed" : mode == MODE_BORDERLESS ? "borderless" : "fullscreen");
}

/* (the window thread) the menu's choice: the window's mode now, and F11's full-screen form */
#define WM_DISPLAY_MODE (WM_APP + 1)
#define WM_DISPLAY_SHOW (WM_APP + 2)
#define WM_DISPLAY_SIZE (WM_APP + 3)

/* The windowed size (display.ini height; the width follows the picture's shape), now if windowed, else
 * the next time it is: the menu's Window size, and a new picture shape. */
static void window_follow_shape(void) {
    HWND h = (HWND)gfx_window_handle();
    if (h) PostMessageW(h, WM_DISPLAY_SIZE, 0, 0);
}
void display_set_window_height(int height) {
    load();
    cfg.height = height;
    cfg.width = (int)((float)height * display_aspect() + 0.5f);
    InterlockedExchange(&size_pending, 1);   /* (the window's timer takes it, never inside an online fight) */
}
/* Whether a windowed window of this height (at 100% scaling) fits the game window's monitor at the shape now. */
int display_window_height_fits(int height) {
    HWND h = (HWND)gfx_window_handle();
    MONITORINFO mi = {sizeof mi};
    if (!h || !GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi)) return height <= 1080;
    UINT dpi = GetDpiForWindow(h);
    RECT f = frame_of(WINDOWED_STYLE, dpi ? dpi : 96);
    int ch = MulDiv(height, (int)(dpi ? dpi : 96), 96), cw = (int)((float)ch * display_aspect() + 0.5f);
    return cw + f.right - f.left <= mi.rcWork.right - mi.rcWork.left && ch + f.bottom - f.top <= mi.rcWork.bottom - mi.rcWork.top;
}

void display_set_mode(int mode) {
    load();
    if (mode != MODE_WINDOWED) cfg.mode = mode;
    display_note_mode(mode);
    HWND h = (HWND)gfx_window_handle();
    if (h) PostMessageW(h, WM_DISPLAY_MODE, (WPARAM)mode, 0);
}

HWND display_create_window(HINSTANCE inst, const wchar_t *cls, const wchar_t *title) {
    load();
    /* A plugin probe (tools/skyline.py, SSBU_SKYLINE_PROBE) only needs the plugins to load.
     * The window stays unshown and off the taskbar, and it is not sent full screen. */
    int probe = getenv("SSBU_SKYLINE_PROBE") != NULL;
    int headless = getenv("SSBU_HEADLESS") && !strcmp(getenv("SSBU_HEADLESS"), "1");
    /* made at the system DPI first, then sized for its own monitor's */
    /* WS_EX_APPWINDOW: a top-level game window gets a taskbar button. A probe stays off the taskbar. */
    /* Shown at create (black class brush) so the taskbar button exists from boot; first Present then
     * activates/focuses it. Hidden windows do not get a taskbar button on Windows. */
    HWND h = CreateWindowExW(probe ? WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW : WS_EX_APPWINDOW, cls, title,
                             probe || headless ? (WINDOWED_STYLE & ~WS_VISIBLE) : WINDOWED_STYLE,   /* (headless: shown below, off screen) */
                             CW_USEDEFAULT, CW_USEDEFAULT, 640, 360, NULL, NULL, inst, NULL);
    if (!h) return NULL;
    game_window = h;
    current_mode = MODE_WINDOWED;
    if (headless) {   /* (test runs: shown off every screen, never focused, so it still draws) */
        SetWindowLongPtrW(h, GWL_EXSTYLE, GetWindowLongPtrW(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);   /* (no taskbar button either) */
        SetWindowPos(h, NULL, -32000, -32000, 640, 360, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        /* (not shown: a test watchdog takes any visible window for one on screen; Direct3D draws and presents a hidden one alike) */
        SetTimer(h, 1, 500, NULL);
        InterlockedExchange(&g_la_off, 1);   /* (no loading animation off screen) */
        return h;
    }
    RECT r = windowed_rect(h);
    SetWindowPos(h, NULL, r.left, r.top, r.right - r.left, r.bottom - r.top,
                 SWP_NOZORDER | SWP_NOACTIVATE | (probe ? 0 : SWP_SHOWWINDOW));
    if (!probe && cfg.mode != MODE_WINDOWED) set_mode(h, cfg.mode);
    if (!probe) ShowWindow(h, SW_SHOW);
    SetTimer(h, 1, 500, NULL);   /* the idle pointer */
    la_start(h, !probe);         /* the loading animation (gpu_display_loading.inc) */
    return h;
}

void display_show_window(void) {
    /* First Present only: raise once. Posting every frame steals focus so nothing can sit above the game. */
    static LONG shown;
    if (!game_window || getenv("SSBU_SKYLINE_PROBE")) return;
    if (getenv("SSBU_HEADLESS") && !strcmp(getenv("SSBU_HEADLESS"), "1")) return;   /* (off screen, no taskbar button, never focused) */
    if (InterlockedCompareExchange(&shown, 1, 0) != 0) return;
    PostMessageW(game_window, WM_DISPLAY_SHOW, 0, 0);
}
#endif

int display_take_size(unsigned *w, unsigned *h) {
    LONG v = InterlockedExchange(&pending_size, 0);
    if (!v) return 0;
    *w = (unsigned)v >> 16;
    *h = (unsigned)v & 0xFFFF;
    return 1;
}

void display_fit(unsigned w, unsigned h, unsigned *x, unsigned *y, unsigned *fw, unsigned *fh) {
    float a = display_aspect();
    if ((float)w > (float)h * a) { *fh = h; *fw = (unsigned)((float)h * a + 0.5f); }   /* wider: bars left and right */
    else { *fw = w; *fh = (unsigned)((float)w / a + 0.5f); }
    if (!*fw) *fw = 1;
    if (!*fh) *fh = 1;
    *x = (w - *fw) / 2;
    *y = (h - *fh) / 2;
}

#ifdef _WIN32
int display_message(HWND h, UINT msg, WPARAM w, LPARAM l, LRESULT *result) {
    if (la_wndproc(h, msg, w)) { *result = 0; return 1; }   /* (the loading animation's paint and timer) */
    switch (msg) {
    case WM_KEYDOWN:
        if (w != VK_F11 || (l & (1 << 30))) return 0;
        set_mode(h, current_mode == MODE_WINDOWED ? (cfg.mode == MODE_FULLSCREEN ? MODE_FULLSCREEN : MODE_BORDERLESS) : MODE_WINDOWED);
        *result = 0;
        return 1;
    case WM_SYSKEYDOWN:   /* Alt+Enter */
        if (w != VK_RETURN || !(l & (1 << 29))) return 0;
        if (!(l & (1 << 30)))
            set_mode(h, current_mode == MODE_WINDOWED ? (cfg.mode == MODE_FULLSCREEN ? MODE_FULLSCREEN : MODE_BORDERLESS) : MODE_WINDOWED);
        *result = 0;
        return 1;
    case WM_DISPLAY_MODE:
        set_mode(h, (int)w);
        *result = 0;
        return 1;
    case WM_ENTERSIZEMOVE:  /* (a drag of the window or its edge: the render scale's auto waits for its end) */
    case WM_EXITSIZEMOVE:
        InterlockedExchange(&window_sizing, msg == WM_ENTERSIZEMOVE);
        if (msg == WM_EXITSIZEMOVE && display_shape_free() && current_mode == MODE_WINDOWED && !win_headless() && !IsZoomed(h)) {
            RECT in;   /* (the size dragged to: the next start's too) */
            UINT dpi = GetDpiForWindow(h);
            if (GetClientRect(h, &in) && in.right > 0 && in.bottom > 0) {
                int cw = MulDiv(in.right, 96, (int)(dpi ? dpi : 96)), ch = MulDiv(in.bottom, 96, (int)(dpi ? dpi : 96));
                if (cw != cfg.width || ch != cfg.height) {
                    char v[16];
                    cfg.width = cw;
                    cfg.height = ch;
                    snprintf(v, sizeof v, "%d", cw);
                    settings_ini_set(display_ini_path(), NULL, "width", v);
                    snprintf(v, sizeof v, "%d", ch);
                    settings_ini_set(display_ini_path(), NULL, "height", v);
                }
            }
        }
        return 0;
    case WM_DISPLAY_SIZE:   /* (window_follow_shape) */
        have_place = 0;     /* (back to windowed later: the new size, not the old placement) */
        if (current_mode == MODE_WINDOWED && !win_headless()) {
            RECT now, r = windowed_rect(h);
            if (GetWindowRect(h, &now)) {   /* (around the window's centre, kept on its monitor's work area) */
                MONITORINFO mi = {sizeof mi};
                GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi);
                int ww = r.right - r.left, wh = r.bottom - r.top;
                int x = (now.left + now.right - ww) / 2, y = (now.top + now.bottom - wh) / 2;
                if (x + ww > mi.rcWork.right) x = mi.rcWork.right - ww;
                if (y + wh > mi.rcWork.bottom) y = mi.rcWork.bottom - wh;
                if (x < mi.rcWork.left) x = mi.rcWork.left;
                if (y < mi.rcWork.top) y = mi.rcWork.top;
                r = (RECT){x, y, x + ww, y + wh};
            }
            SetWindowPos(h, NULL, r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        *result = 0;
        return 1;
    case WM_DISPLAY_SHOW: {
        /* Once: ensure taskbar style and a single raise. Do not keep forcing foreground. */
        LONG_PTR ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
        SetWindowLongPtrW(h, GWL_EXSTYLE, (ex | WS_EX_APPWINDOW) & ~(LONG_PTR)WS_EX_TOOLWINDOW);
        if (!IsWindowVisible(h)) ShowWindow(h, SW_SHOWNORMAL);
        else SetWindowPos(h, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        SetForegroundWindow(h);
        *result = 0;
        return 1;
    }
    case WM_MENUCHAR:     /* (no "ding" for Alt+key) */
        *result = MAKELRESULT(0, MNC_CLOSE);
        return 1;
    case WM_SYSCOMMAND:   /* (borderless / full screen have WS_SYSMENU, for minimising: a lone Alt press there must not
                           * open the window's menu mode and swallow the next key, Alt being a key players bind) */
        if (current_mode != MODE_WINDOWED && (w & 0xFFF0) == SC_KEYMENU && l == 0) { *result = 0; return 1; }
        return 0;
    case WM_SIZING: {     /* a windowed frame keeps the picture's shape */
        if (current_mode != MODE_WINDOWED || display_shape_free()) return 0;   /* (aspect = window: any shape) */
        RECT *r = (RECT *)l, f = frame_of((DWORD)GetWindowLongPtrW(h, GWL_STYLE), GetDpiForWindow(h));
        int fw = f.right - f.left, fh = f.bottom - f.top;
        int cw = r->right - r->left - fw, ch = r->bottom - r->top - fh;
        if (w == WMSZ_TOP || w == WMSZ_BOTTOM) cw = (int)((float)ch * display_aspect() + 0.5f);
        else ch = (int)((float)cw / display_aspect() + 0.5f);
        if (w == WMSZ_TOP || w == WMSZ_TOPLEFT || w == WMSZ_TOPRIGHT) r->top = r->bottom - ch - fh;
        else r->bottom = r->top + ch + fh;
        if (w == WMSZ_LEFT || w == WMSZ_TOPLEFT || w == WMSZ_BOTTOMLEFT) r->left = r->right - cw - fw;
        else r->right = r->left + cw + fw;
        *result = TRUE;
        return 1;
    }
    case WM_GETMINMAXINFO: {
        MINMAXINFO *mm = (MINMAXINFO *)l;
        UINT dpi = GetDpiForWindow(h);
        RECT f = frame_of(WINDOWED_STYLE, dpi ? dpi : 96);
        mm->ptMinTrackSize.x = MulDiv(640, (int)(dpi ? dpi : 96), 96) + f.right - f.left;
        mm->ptMinTrackSize.y = MulDiv(360, (int)(dpi ? dpi : 96), 96) + f.bottom - f.top;
        if (display_shape_free()) mm->ptMaxTrackSize = (POINT){16384, 16384};   /* (past the screens' edges too) */
        *result = 0;
        return 1;
    }
    case WM_DPICHANGED: {
        const RECT *r = (const RECT *)l;
        if (current_mode == MODE_WINDOWED && !win_headless())
            SetWindowPos(h, NULL, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER | SWP_NOACTIVATE);
        *result = 0;
        return 1;
    }
    case WM_SIZE:
        if (w != SIZE_MINIMIZED && LOWORD(l) && HIWORD(l)) {
            InterlockedExchange(&pending_size, (LONG)((u32)LOWORD(l) << 16 | HIWORD(l)));
            note_inside(LOWORD(l), HIWORD(l));
        }
        return 0;
    case WM_MOVE:
    case WM_DISPLAYCHANGE:
        InterlockedExchange(&monitor_changed, 1);
        monitor_rate_ask(&rate);
        if (msg == WM_DISPLAYCHANGE && current_mode != MODE_WINDOWED) {   /* the monitor's resolution changed */
            RECT m = monitor_rect(h);
            SetWindowPos(h, NULL, m.left, m.top, m.right - m.left, m.bottom - m.top, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        return 0;
    case WM_MOUSEMOVE: {
        POINT p = {(short)LOWORD(l), (short)HIWORD(l)};
        if (p.x != last_mouse.x || p.y != last_mouse.y) {
            last_mouse = p;
            last_mouse_at = GetTickCount64();
            if (hidden_cursor) { hidden_cursor = 0; SetCursor(LoadCursor(NULL, IDC_ARROW)); }
        }
        return 0;
    }
    case WM_SETCURSOR:
        if (LOWORD(l) == HTCLIENT && hidden_cursor) { SetCursor(NULL); *result = TRUE; return 1; }
        return 0;
    case WM_TIMER:
        if (w != 1) return 0;
        if (size_pending && !(net_match_now() && game_fight_on()) && InterlockedExchange(&size_pending, 0)) window_follow_shape();
        if (win_headless()) {   /* (put back off screen if anything moved it) */
            RECT r;
            if (GetWindowRect(h, &r) && (r.left != -32000 || r.top != -32000))
                SetWindowPos(h, NULL, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            *result = 0;
            return 1;
        }
        if (cfg.hide_cursor && !hidden_cursor && GetTickCount64() - last_mouse_at > 2000) {
            POINT p;
            GetCursorPos(&p);
            if (WindowFromPoint(p) == h && GetForegroundWindow() == h) {
                RECT c;
                GetClientRect(h, &c);
                ScreenToClient(h, &p);
                if (PtInRect(&c, p)) { hidden_cursor = 1; SetCursor(NULL); }
            }
        }
        *result = 0;
        return 1;
    }
    return 0;
}
#else
/* Linux and macOS: linux/window.c or macos/window.m makes the window with SDL, on the main
 * thread, and asks here. */
static volatile LONG refresh_hz;

int display_window_mode(void) { load(); return cfg.mode; }
void display_set_mode(int mode) {   /* (the window's loop takes it: display_take_mode) */
    load();
    if (mode != MODE_WINDOWED) cfg.mode = mode;
    display_note_mode(mode);
    InterlockedExchange(&asked_mode, mode);
}
void display_window_size(int *width, int *height) { load(); *width = cfg.width; *height = cfg.height; }
int display_hide_cursor(void) { load(); return cfg.hide_cursor; }
void display_note_size(unsigned w, unsigned h) {
    if (w && h && w < 0x8000 && h < 0x10000) { InterlockedExchange(&pending_size, (LONG)(w << 16 | h)); note_inside(w, h); }
}
void display_note_refresh(int hz) { InterlockedExchange(&refresh_hz, hz); }
/* The windowed size (display.ini height; the width follows the picture's shape): SDL's window takes it on the
 * main thread (linux/window.c, display_take_window_size), never inside an online fight. */
static volatile LONG follow_pending;
static void window_follow_shape(void) { InterlockedExchange(&follow_pending, 1); }
void display_set_window_height(int height) {
    load();
    cfg.height = height;
    cfg.width = (int)((float)height * display_aspect() + 0.5f);
    window_follow_shape();
}
int display_take_window_size(int *w, int *h) {
    if (!follow_pending || (net_match_now() && game_fight_on()) || !InterlockedExchange(&follow_pending, 0)) return 0;
    load();
    *h = cfg.height;
    *w = (int)((float)cfg.height * display_aspect() + 0.5f);
    return 1;
}
int display_window_height_fits(int height) { return height <= 1080; }   /* ponytail: the monitor's own size if Linux players ask */
#endif
/* (display.ini mouse_cursor, mouse_lock; the Display page's Mouse rows) The mouse moves player 1's hand on the character
 * select (hle_cursor_mouse.c); full screen, the pointer is kept in the window while the game has the focus (gpu_window.c) */
int display_mouse_cursor(void) { load(); return cfg_mouse_cursor; }
void display_set_mouse_cursor(int on) { load(); cfg_mouse_cursor = on != 0; }
int display_mouse_lock(void) { load(); return cfg_mouse_lock; }
void display_set_mouse_lock(int on) { load(); cfg_mouse_lock = on != 0; }
/* (gpu_window.c, the mouse lock) the window is full screen now (borderless or exclusive) */
int display_fullscreen_now(void) {
#ifdef _WIN32
    return current_mode != MODE_WINDOWED;
#else
    load();
    return cfg.mode != MODE_WINDOWED;
#endif
}

static volatile LONG vblank_extra, vblank_hz;   /* (display_tick_stretch: monitor refreshes to add to the next ticks; the monitor's rate, 0: not paced by it) */

/* ---- pacing ----------------------------------------------------------------------------- */
static int tearing;

void display_set_tearing(int supported) { tearing = supported; }

unsigned display_present_flags(void) {
    load();
    /* (SSBU_SPEED too: a frame is shown at once, not held to the monitor's refresh rate) */
    return (cfg.pacing == PACING_VRR || cfg.speed != 1) && tearing ? 0x200u /* DXGI_PRESENT_ALLOW_TEARING */ : 0;
}

/* (vblank_tick: the monitor's refreshes cannot be waited for here, or its rate is no multiple of 60) */
static volatile LONG vblank_failed_flag, vblank_odd_rate;
int display_present_sync(void) {   /* (only while `display` pacing is chosen and the game runs at its speed: a pacing changed
                                     * in the menu, or SSBU_SPEED's test runs, present as they did before - and only when the
                                     * wait for the monitor's refreshes FAILED, so nothing else paces the frames. A monitor
                                     * whose rate 60 does not divide (165 Hz) keeps mailbox/immediate on purpose: a blocking
                                     * present adds a whole refresh to every frame that arrives a little late, and this PC's
                                     * frames occasionally do (page faults, asset I/O), so a slight unevenness became 33 and
                                     * 124 ms stutters where mailbox shows the newest frame at the next refresh instead -
                                     * owner's log, 2026-11-17: avg 17.45 ms, worst 107 ms off a 60 Hz frame) */
    load();
    /* (frame_rate 120/240: never a present that waits for the monitor - the game's refreshes would follow its rate, and
     * its logic with them; the clock paces the frames, mailbox / sync interval 0 shows the newest) */
    if (display_refresh_mult() > 1) return 0;
    return cfg.pacing == PACING_DISPLAY && cfg.speed == 1 && vblank_failed_flag != 0;
}

int display_pacing_vrr(void) { load(); return cfg.pacing == PACING_VRR && cfg.speed == 1; }
/* (`display` pacing on a monitor whose rate 60 does not divide: the renderer presents without blocking, but only where that
 * is tear-free - mailbox. A card without mailbox gets FIFO there, as before, rather than immediate's tearing) */
int display_present_odd_rate(void) { load(); return cfg.pacing == PACING_DISPLAY && cfg.speed == 1 && vblank_odd_rate != 0 && display_refresh_mult() == 1; }

/* (#691) A Vulkan driver without mailbox - AMD's and Intel's on Windows: every such play.log of 0.5.x lists only immediate
 * and FIFO - got immediate for clock and display pacing, which tears on a borderless or full-screen window: the window is
 * then the screen's own, not composed by the desktop (a windowed one is composed and does not tear). Most of those
 * players play borderless or full screen. FIFO is tear-free, and paces as mailbox does while the monitor refreshes clearly
 * faster than the game hands frames over (144/165/240 Hz at frame_rate 60): a frame waits at most for the next refresh,
 * and a late one cannot hold back the ones after it, the queue is empty again at the next refresh. At a monitor no
 * faster than the game's frame rate (60 Hz at frame_rate 60) a frame late once would stay a refresh late from then on in
 * FIFO's queue, more input delay for good: immediate stays there, as before. The configured frame_rate is compared, not
 * the rate now, so an online match (60) does not make the swap chain again. SSBU_VK_TEARFREE=0: immediate as before;
 * SSBU_VK_TEARFREE=2: FIFO at any monitor rate (a player who prefers no tearing to that refresh of delay). */
static volatile LONG tf_hz;   /* (the window's monitor's rate in Hz, display_wait_tick's look; 0 unknown) */
static int tearfree_fifo_wanted(int on, double speed, int vrr, int windowed, int hz, int frame_rate) {
    if (!on || speed != 1 || vrr || windowed) return 0;
    if (on == 2) return 1;   /* (SSBU_VK_TEARFREE=2: FIFO at any monitor rate, 60 Hz too - #691 on a 4K 60 Hz screen; a late frame then keeps a refresh of delay) */
    if (hz <= 0 || frame_rate <= 0) return 0;
    return hz * 100 >= frame_rate * 115;   /* (69 Hz and up for 60 frames a second) */
}
int display_fifo_tearfree(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_VK_TEARFREE"); on = e && *e == '0' ? 0 : e && *e == '2' ? 2 : 1; }
    load();
#ifdef _WIN32
    return tearfree_fifo_wanted(on, cfg.speed, cfg.pacing == PACING_VRR, current_mode == MODE_WINDOWED, (int)tf_hz, display_frame_rate());
#else
    (void)tearfree_fifo_wanted;
    return 0;   /* (Linux and macOS: their own window code; not measured there) */
#endif
}
int display_fifo_tearfree_hz(void) { return (int)tf_hz; }

void *gfx_display_output(void);   /* gpu_d3d11.c: the swap chain's output (IDXGIOutput, referenced), or NULL */

/* The refresh rate of the window's monitor, in Hz (0 unknown). */
#ifdef _WIN32
static int monitor_hz(void) {
    HWND h = (HWND)gfx_window_handle();
    MONITORINFOEXW mi = {.cbSize = sizeof mi};
    DEVMODEW dm = {.dmSize = sizeof dm};
    if (!h || !GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), (MONITORINFO *)&mi) ||
        !EnumDisplaySettingsW(mi.szDevice, ENUM_CURRENT_SETTINGS, &dm))
        return 0;
    return (int)dm.dmDisplayFrequency;
}
static int monitor_hz_asked(void) {   /* (SSBU_TEST_MONITOR_RATE_MS=<ms>: as slow as Windows once was, tests) */
    static int test_ms = -1;
    if (test_ms < 0) { const char *e = getenv("SSBU_TEST_MONITOR_RATE_MS"); test_ms = e && atoi(e) > 0 ? atoi(e) : 0; }
    if (test_ms) Sleep((DWORD)test_ms);
    return monitor_hz();
}
/* 1: the rate is asked on its own thread (monitor_rate.h) and rate.hz is the answer, -1 before the first. 0
 * (SSBU_MONITOR_RATE_THREAD=0, no window yet, no thread): asked where it is needed, as before. The frames' thread only. */
static int rate_on(void) {
    static int on = -1;
    if (on < 0) {
        const char *e = getenv("SSBU_MONITOR_RATE_THREAD");
        if (e && *e == '0') on = 0;
        else if (!gfx_window_handle()) return 0;
        else on = monitor_rate_start(&rate, monitor_hz_asked);
    }
    return on;
}
static int rate_hz(void) { return rate_on() ? (int)rate.hz : monitor_hz_asked(); }

/* The monitor's refreshes for one of the game's at `want` a second; 0: not a whole number of them. (59.94, 143.85, 164.9:
 * a monitor's rate reads a little under or over its name.) */
static int vblanks_each(int monitor, int want) {
    int k = want > 0 ? (monitor + want / 2) / want : 0, off = monitor - k * want;
    if (k < 1) return 0;
    return want % 60 ? (off >= -1 && off <= 1 ? k : 0) : (off >= -2 && off <= 1 ? k : 0);
}
/* `display` pacing: the next vblank the game should see, or 0 to use the clock this time. want: the game's refreshes a
 * second (display_refresh_hz): a tick every one, two... of the monitor's, when that is whole. */
static int vblank_tick(int want) {
    static IDXGIOutput *output;
    static int per60, failed, hz_now, want_was = 60, told;
    static LONGLONG last;   /* (the refresh the last tick returned at, performance counter; 0 none) */
    if (failed) { InterlockedExchange(&vblank_hz, 0); return 0; }
    if (want != want_was) { want_was = want; last = 0; told = 0; }
    static LONG answer;   /* (the rate's thread: a new answer says the monitor changed, not the message, which comes before it) */
    int changed = (int)InterlockedExchange(&monitor_changed, 0);
    if (rate_on()) {
        if (rate.hz < 0) return 0;   /* (no answer yet: the clock) */
        LONG now = rate.answers;
        changed = now != answer;
        answer = now;
    }
    if (changed || !output) {
        if (output) IDXGIOutput_Release(output);
        output = (IDXGIOutput *)gfx_display_output();
        int hz = rate_hz();
        hz_now = hz;
        last = 0;
        told = 0;
        per60 = hz >= 58 && hz <= 61 ? 1 : hz >= 118 && hz <= 121 ? 2 : hz >= 238 && hz <= 241 ? 4 : hz >= 358 && hz <= 361 ? 6 : 0;
        int divisor = per60;
        static int logged_hz = -1;
        if (hz != logged_hz && output) {
            logged_hz = hz;
            fprintf(stderr, "[display] %d Hz monitor: %s\n", hz, divisor ? "display pacing" : "clock pacing (display pacing needs 60, 120 or 240 Hz)");
            /* (a rate the game's 60 frames do not divide: 165 Hz is 2.75 refreshes a frame, so a frame is shown for two
             * refreshes and then three. The presents stay non-blocking, so a late frame costs no extra refresh) */
            if (!divisor && hz > 61)
                fprintf(stderr, "[display] %d Hz is not a multiple of 60 (%g refreshes a frame): paced 60 times a second and presented at the next "
                                "refresh; a 60/120/240 Hz mode or VRR is evenly paced\n", hz, hz / 60.0);
        }
    }
    /* (frame_rate 120/240: the monitor's refreshes per tick of the game's; none whole - 240 frames on a 120 Hz monitor -
     * and the clock paces them, the newest shown at each refresh) */
    int divisor = output ? vblanks_each(hz_now, want) : 0;
    if (want > 60 && !told && output) {
        told = 1;
        fprintf(stderr, divisor ? "[display] %d frames a second on a %d Hz monitor: display pacing, a frame every %d refresh%s\n"
                                : "[display] %d frames a second on a %d Hz monitor: clock pacing (display pacing needs a monitor of that rate or a multiple)\n",
                want, hz_now, divisor, divisor == 1 ? "" : "es");
    }
    /* (again at each monitor change: a window moved to a 60 Hz one. Kept for the log: it no longer changes the present mode.) */
    InterlockedExchange(&vblank_odd_rate, !per60 && !divisor && hz_now > 61 ? 1 : 0);
    InterlockedExchange(&vblank_hz, output && divisor ? hz_now : 0);
    if (!output || !divisor) { last = 0; return 0; }
    int extra = vblank_extra > 0 && InterlockedDecrement(&vblank_extra) >= 0;   /* (one refresh more this tick, at most: a 120 Hz monitor's 8 ms) */
    LARGE_INTEGER t0, t1, freq;
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&t0);
    /* The divisor-th refresh after the one the last tick returned at, not after now: the vsync thread comes
     * back here late when its frame's work - or low_latency's held signal, up to most of a 60 Hz frame - ran
     * past the monitor's next refresh, and "two refreshes from now" at 120 Hz was then three after the last
     * tick, 25 ms (a fight on a 120 Hz monitor: up to ~1 frame in 100 shown 1.5 frames late). Refreshes are counted
     * by their times, so a wait that returns at once or misses one is counted as what it was. */
    LONGLONG period = freq.QuadPart / hz_now;
    /* (A wait that runs past what the refreshes say cannot resolve - the monitor changed rate under us, or the driver's
     * vblank is not arriving - ends at a time bound and takes the clock path, instead of falling through the old
     * "never more than a few refreshes" cap: at 120 Hz every tick then waited ~44.6 ms (five refreshes) and 295 frames
     * in 80 s were 46 ms hitches, all of them inside this loop - owner's log, 2026-11-17.) */
    LONGLONG budget = period * (divisor + extra + 2);
    static int over_budget;
    int over = 0;
    for (;;) {
        if (FAILED(IDXGIOutput_WaitForVBlank(output))) { failed = 1; InterlockedExchange(&vblank_failed_flag, 1); break; }
        QueryPerformanceCounter(&t1);
        if (!last) break;   /* (the first tick: one refresh is the answer) */
        if ((t1.QuadPart - last + period / 2) / period >= divisor + extra) break;
        if (t1.QuadPart - t0.QuadPart > budget) { over = 1; break; }   /* (the vblanks are not what the rate says) */
    }
    /* (one wait past its bound is a stall - this tick returns late, as the old cap did; several in a row are a monitor
     * whose vblanks do not match its rate: clock pacing from then on, below) */
    over_budget = over ? over_budget + 1 : 0;
    if (over_budget >= 3) failed = 1;
    QueryPerformanceCounter(&t1);
    last = t1.QuadPart;
    /* (a wait that took too long - a stall, not a monitor that cannot be waited for - goes to clock pacing as before, without
     * the renderer's sync: FIFO against a clock a little faster than the monitor would queue frames up) */
    if (!failed && (t1.QuadPart - t0.QuadPart) * 1000 / freq.QuadPart > 50 * divisor) failed = 1;
    if (failed) InterlockedExchange(&vblank_hz, 0);
    if (failed) fprintf(stderr, vblank_failed_flag ? "[display] waiting for the monitor's refresh failed (its panel is another card's?): "
                                                     "the renderer's own sync paces the frames from now on\n"
                                                   : "[display] waiting for the monitor's refresh took too long: clock pacing from now on\n");
    return !failed;
}
#elif defined __APPLE__
int rt_window_wait_vblank(int n, int timeout_ms);   /* (macos/window.m) */

static int monitor_hz(void) { return (int)refresh_hz; }
static int rate_hz(void) { return monitor_hz(); }

/* `display` pacing: the next refresh the game should see - every 1st/2nd/4th of a 60/120/240 Hz
 * display's (a display link's) - or 0 to use the clock this time: at other rates, and for a
 * second after the display stopped refreshing (asleep). */
static int vblank_tick(int want) {
    static int logged_hz = -1, quiet;
    static ULONGLONG retry_at;
    int hz = monitor_hz(), divisor = hz >= 58 && hz <= 61 ? 1 : hz >= 118 && hz <= 121 ? 2 : hz >= 238 && hz <= 241 ? 4 : hz >= 358 && hz <= 361 ? 6 : 0;
    divisor = divisor && 60 * divisor % want == 0 ? 60 * divisor / want : 0;   /* (frame_rate 120/240: per tick of the game's) */
    if (hz != logged_hz) {
        logged_hz = hz;
        fprintf(stderr, "[display] %d Hz display: %s\n", hz, divisor ? "display pacing" : "clock pacing (display pacing needs 60, 120 or 240 Hz)");
    }
    if (!divisor || GetTickCount64() < retry_at) return 0;
    if (rt_window_wait_vblank(divisor, 3000 * divisor / hz + 5)) return 1;   /* (3 refreshes' time) */
    if (!quiet++) fprintf(stderr, "[display] the display did not refresh: clock pacing until it does\n");
    retry_at = GetTickCount64() + 1000;
    return 0;
}
#else
static int monitor_hz(void) { return (int)refresh_hz; }
static int rate_hz(void) { return monitor_hz(); }

static int vblank_tick(int want) {
    static int logged;
    (void)want;
    if (!logged++) fprintf(stderr, "[display] display pacing: no wait for the monitor's refresh on Linux, clock pacing instead\n");
    return 0;
}
#endif

static volatile LONG64 tick_stretch_us;   /* (display_tick_stretch: owed to the clock's schedule, us) */
static double tick_owed;   /* (display pacing: what is owed short of one of the monitor's refreshes, ms; the main thread's) */
/* Returns 1 when a whole 60 Hz refresh is owed on a 60 Hz monitor held to it: the caller leaves one out (ipc_vi.c's
 * rb_vsync_skip, which this file does not link against). */
int display_tick_stretch(double ms) {
    load();
    if (ms <= 0) return 0;
    int hz = (int)vblank_hz;   /* (0: the clock paces the ticks - clock or vrr, or display pacing fallen back to it) */
    if (cfg.pacing == PACING_DISPLAY && hz) {   /* (held to the monitor: whole refreshes, the monitor's own where it is faster than 60 Hz) */
        double step = hz >= 118 ? 1000.0 / hz : 1000.0 / 60;
        tick_owed += ms;
        if (tick_owed >= step) {
            tick_owed -= step;
            if (hz < 118) return 1;
            InterlockedIncrement(&vblank_extra);
        }
        return 0;
    }
    InterlockedExchangeAdd64(&tick_stretch_us, (LONG64)(ms * 1000));
    return 0;
}
void display_tick_stretch_reset(void) {   /* (a fight starts: nothing owed from the last one) */
    tick_owed = 0;
    InterlockedExchange64(&tick_stretch_us, 0);
    InterlockedExchange(&vblank_extra, 0);
}

static volatile LONG tick_hz = 60;   /* (the refreshes a second the last wait was for: display_tick_hz) */
int display_tick_hz(void) { return (int)tick_hz; }

void display_wait_tick(void) {
    static LARGE_INTEGER freq, base;
    static long long ticks;
    static HANDLE timer;
    static int logged, hz_was = 60;
    load();
    /* frame_rate's refreshes a second; a change starts the clock again from now */
    int now_hz = display_refresh_hz();
    long long rate = now_hz;
    if (now_hz != hz_was) {
        fprintf(stderr, "[display] the game now runs %lld frames a second%s\n", rate,
                now_hz > 60 ? " (its logic at 60)" : display_frame_rate() > 60 ? " (frame_rate is for offline play: online, SSBU_SPEED and run-ahead run at 60)" : "");
        hz_was = now_hz;
        if (freq.QuadPart) { QueryPerformanceCounter(&base); ticks = 0; }
    }
    InterlockedExchange(&tick_hz, now_hz);
    {   static int look;   /* (the monitor's rate for display_fifo_tearfree: about once a second. On Windows the last answer of its thread) */
        if (--look <= 0 && gfx_window_handle()) {
            int hz = rate_hz();
            look = hz < 0 ? 1 : now_hz;   /* (-1: no answer yet) */
            InterlockedExchange(&tf_hz, hz > 0 ? hz : 0);
        } }
    if (!freq.QuadPart) {
        QueryPerformanceFrequency(&freq);
        QueryPerformanceCounter(&base);
        timer = CreateWaitableTimerExW(NULL, NULL, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (!timer) { timeBeginPeriod(1); timer = CreateWaitableTimerExW(NULL, NULL, 0, TIMER_ALL_ACCESS); }
    }
    if (!logged && gfx_window_handle() && rate_hz() >= 0) {
        logged = 1;
        int hz = rate_hz();
        fprintf(stderr, "[display] %d Hz monitor, %s pacing%s\n", hz,
                cfg.pacing == PACING_VRR ? "vrr" : cfg.pacing == PACING_DISPLAY ? "display" : "clock",
                cfg.pacing == PACING_VRR && !tearing ? " (no tearing support: as clock)" : "");
    }
    /* (`display` at a rate 60 does not divide - 165 Hz: vblank_tick notes it and returns 0 until the monitor changes, and
     * this is the clock's own path, as clock pacing is, with the renderer presenting in sync instead of this wait) */
    if (cfg.pacing == PACING_DISPLAY && vblank_tick(now_hz)) {   /* the clock restarts from here if it is needed later */
        QueryPerformanceCounter(&base);
        ticks = 0;
        return;
    }
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    long long period = freq.QuadPart / rate;
    /* (late by two refreshes: skip, don't burst. With the renderer presenting in sync (display_present_sync) a present that
     * waited for the monitor is what made it late: the clock starts again from here at once, so it neither sends refreshes
     * back to back nor stays behind - rollback's time sync below, which moves the clock later, then still slows the game) */
    if (now.QuadPart - (base.QuadPart + ticks * freq.QuadPart / rate) > (display_present_sync() ? period / 8 : 2 * period)) {
        base = now;
        ticks = 0;
    }
    ticks++;
    {   LONG64 st = InterlockedExchange64(&tick_stretch_us, 0);   /* (rollback's time sync: this refresh and the next ones later) */
        if (st > 0) base.QuadPart += st * freq.QuadPart / 1000000; }
    long long due = base.QuadPart + ticks * freq.QuadPart / rate;
    for (;;) {
        QueryPerformanceCounter(&now);
        long long left = due - now.QuadPart;
        if (left <= 0) break;
        long long us = left * 1000000 / freq.QuadPart;
        if (us > 700 && timer) {
            LARGE_INTEGER wait = {.QuadPart = -(us - 500) * 10};   /* to half a millisecond before */
            if (SetWaitableTimer(timer, &wait, 0, NULL, NULL, FALSE)) { WaitForSingleObject(timer, 100); continue; }
        }
        YieldProcessor();
    }
}

/* ---- SSBU_SPEED (test runs: docs/TESTING-RUNS.md) ---------------------------------------- */
double display_speed(void) { load(); return cfg.speed; }

void display_speed_tick(void) {
    static LARGE_INTEGER freq;
    static long long due;
    load();
    if (cfg.speed <= 0) return;   /* uncapped */
    if (!freq.QuadPart) QueryPerformanceFrequency(&freq);
    long long step = (long long)((double)freq.QuadPart / (60.0 * cfg.speed));
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    due = speed_due(due, now.QuadPart, step);
    for (;;) {
        QueryPerformanceCounter(&now);
        long long left = due - now.QuadPart;
        if (left <= 0) break;
        if (left * 1000 > 2 * freq.QuadPart) Sleep(1);
        else YieldProcessor();
    }
}

void display_loading_note(const char *note) {
#ifdef _WIN32
    la_note(note);
#else
    (void)note;
#endif
}

/* (rollback, the wait before a match) The game's thread holds still while the other game finishes loading, and nothing is
 * drawn: the stage's last picture just stands there for seconds. This puts the loading animation's picture (the figure
 * and the note in the bottom-right corner) on a black popup over the game window for that wait. The renderer owns the
 * game window after the first present, so the popup is a window of its own (topmost, never takes the focus), on its own
 * thread so it keeps moving while the game's thread waits. It needs the animation's pictures; without them nothing
 * is shown. display_wait_popup("text") shows it, NULL hides it. */
#ifdef _WIN32
static HWND wp_hwnd;
static HANDLE wp_ready;
static int wp_vch;                  /* the game window's client height the popup is sized from */
static int wp_x, wp_y, wp_w;        /* the popup's place on the screen and its size (a square) */
#define WP_SHOW (WM_APP + 1)
/* One picture of the popup: Kong and his arm drawn into a 32-bit bitmap, then every pixel given its alpha - a translucent dark
 * circle with a thin light ring, an anti-aliased edge, Kong and the arm at full strength - and put on the screen with
 * UpdateLayeredWindow (a window region would have a jagged edge). */
static void wp_render(HWND h) {
    if (wp_w <= 0) return;
    HDC sdc = GetDC(NULL), mdc = CreateCompatibleDC(sdc);
    BITMAPINFO bi; memset(&bi, 0, sizeof bi);
    bi.bmiHeader.biSize = sizeof bi.bmiHeader; bi.bmiHeader.biWidth = wp_w; bi.bmiHeader.biHeight = -wp_w;
    bi.bmiHeader.biPlanes = 1; bi.bmiHeader.biBitCount = 32; bi.bmiHeader.biCompression = BI_RGB;
    void *bits = NULL;
    HBITMAP bm = CreateDIBSection(sdc, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
    if (bm && bits) {
        HBITMAP old = (HBITMAP)SelectObject(mdc, bm);
        memset(bits, 0, (size_t)wp_w * wp_w * 4);
        la_paint_popup(mdc, wp_w, wp_vch);
        const char *e = getenv("SSBU_WAIT_POPUP_ALPHA"); int base = e && *e ? atoi(e) : 165;
        base = base < 0 ? 0 : base > 255 ? 255 : base;
        float R = (float)wp_w / 2, ring = wp_vch / 360 < 2 ? 2.0f : (float)(wp_vch / 360);
        unsigned char *px = (unsigned char *)bits;
        for (int y = 0; y < wp_w; y++) for (int x = 0; x < wp_w; x++, px += 4) {
            float dx = (float)x + 0.5f - R, dy = (float)y + 0.5f - R, d = sqrtf(dx * dx + dy * dy);
            float outer = R - d + 0.5f; outer = outer < 0 ? 0 : outer > 1 ? 1 : outer;      /* (the circle's edge) */
            float rc = d - (R - ring) + 0.5f; rc = rc < 0 ? 0 : rc > 1 ? 1 : rc;           /* (the ring: the outer `ring` pixels) */
            int m = px[0] > px[1] ? px[0] : px[1]; if (px[2] > m) m = px[2];
            float a = (float)(base + (255 - base) * m / 255);   /* (what is drawn brighter than black gets opaque: Kong stays clear) */
            float c0 = px[0], c1 = px[1], c2 = px[2];
            a = a * (1 - rc) + 255.0f * rc; c0 = c0 * (1 - rc) + 200.0f * rc; c1 = c1 * (1 - rc) + 200.0f * rc; c2 = c2 * (1 - rc) + 200.0f * rc;
            px[0] = (unsigned char)(c0 * outer); px[1] = (unsigned char)(c1 * outer); px[2] = (unsigned char)(c2 * outer);
            px[3] = (unsigned char)(a * outer);
        }
        POINT pd = {wp_x, wp_y}, ps = {0, 0}; SIZE sz = {wp_w, wp_w};
        BLENDFUNCTION bf = {AC_SRC_OVER, 0, 255, AC_SRC_ALPHA};
        UpdateLayeredWindow(h, sdc, &pd, &sz, mdc, &ps, 0, &bf, ULW_ALPHA);
        SelectObject(mdc, old);
    }
    if (bm) DeleteObject(bm);
    DeleteDC(mdc); ReleaseDC(NULL, sdc);
}
static LRESULT CALLBACK wp_proc(HWND h, UINT m, WPARAM w, LPARAM l) {
    switch (m) {
    case WM_ERASEBKGND: return 1;
    case WM_PAINT: { PAINTSTRUCT ps; BeginPaint(h, &ps); EndPaint(h, &ps); return 0; }   /* (drawn by wp_render only) */
    case WM_TIMER: wp_render(h); return 0;
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
    case WP_SHOW:
        if (w) {
            RECT r; POINT tl = {0, 0};
            if (!game_window || GetForegroundWindow() != game_window) return 0;   /* (a topmost popup would float over whatever the player switched to) */
            if (!GetClientRect(game_window, &r) || !ClientToScreen(game_window, &tl)) return 0;   /* (the client area, not the borders) */
            wp_vch = r.bottom;
            wp_w = la_popup_dia(wp_vch);
            int margin = (int)((float)wp_vch * LA_MARGIN);      /* (the animation's own distance from the corner) */
            wp_x = tl.x + r.right - margin - wp_w; wp_y = tl.y + r.bottom - margin - wp_w;
            QueryPerformanceCounter(&LA.t0);
            SetWindowPos(h, HWND_TOPMOST, wp_x, wp_y, wp_w, wp_w, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            wp_render(h);
            SetTimer(h, 1, 33, NULL);
        } else { KillTimer(h, 1); ShowWindow(h, SW_HIDE); }
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}
static DWORD WINAPI wp_thread(LPVOID unused) {
    (void)unused;
    WNDCLASSW wc = {0};
    wc.lpfnWndProc = wp_proc; wc.hInstance = GetModuleHandleW(NULL); wc.lpszClassName = L"SsbuWaitPopup";
    wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
    RegisterClassW(&wc);
    wp_hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED, wc.lpszClassName, L"", WS_POPUP,
                              0, 0, 64, 64, NULL, NULL, wc.hInstance, NULL);
    SetEvent(wp_ready);
    MSG msg;
    while (GetMessageW(&msg, NULL, 0, 0) > 0) { TranslateMessage(&msg); DispatchMessageW(&msg); }
    return 0;
}
#endif
void display_wait_popup(const char *note) {
#ifdef _WIN32
    if (!(LA.kong && LA.arm && LA.back && LA.from_hdc) || getenv("SSBU_WAIT_POPUP_OFF")) return;
    static int failed;   /* (a popup that could not be made is not tried again) */
    if (failed) return;
    if (!wp_hwnd) {
        if (!note) return;
        wp_ready = CreateEventW(NULL, TRUE, FALSE, NULL);
        HANDLE t = wp_ready ? CreateThread(NULL, 0, wp_thread, NULL, 0, NULL) : NULL;
        if (!t) { failed = 1; return; }
        CloseHandle(t);
        WaitForSingleObject(wp_ready, 2000);
        if (!wp_hwnd) { failed = 1; return; }
    }
    PostMessageW(wp_hwnd, WP_SHOW, note != NULL, 0);
#else
    (void)note;
#endif
}

int display_clipboard_copy(const char *text) {
#ifdef _WIN32
    size_t n = strlen(text) + 1;   /* (ASCII: a room code) */
    if (!game_window) return 0;    /* (EmptyClipboard with no window leaves no owner to set data) */
    int open = 0;
    for (int i = 0; i < 5 && !(open = OpenClipboard(game_window)); i++) Sleep(10);   /* (another program may hold it) */
    if (!open) return 0;
    HGLOBAL mem = EmptyClipboard() ? GlobalAlloc(GMEM_MOVEABLE, n) : NULL;
    void *at = mem ? GlobalLock(mem) : NULL;
    int done = 0;
    if (at) {
        memcpy(at, text, n);
        GlobalUnlock(mem);
        done = SetClipboardData(CF_TEXT, mem) != NULL;
    }
    if (mem && !done) GlobalFree(mem);
    CloseClipboard();
    return done;
#else
    (void)text;
    return 0;
#endif
}

/* (both renderers, just before each present: the loading animation stops at the first) */
void display_before_present(void) {
#ifdef _WIN32
    if (!g_la_first) la_stop();
#endif
}
/* (a renderer with a frame of the game's but no window to show it in: the display off, a window with no size yet)
 * SSBU_LOADING_ANIM_STOP=1: the animation stops there too - the game is drawing; else it ran all game with the monitor
 * in standby. */
void display_frame_unshown(void) {
#ifdef _WIN32
    if (!g_la_first && la_stop_unshown()) la_stop();
#endif
}
