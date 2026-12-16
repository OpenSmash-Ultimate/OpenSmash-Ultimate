/* The game's window, whichever back end behind gpu_backend.h draws into it (gpu_window.h). Moved
 * here from gpu_d3d11.c unchanged. (macOS: macos/window.m; this file is left out of the Mac
 * program.)
 *
 * Windows: a Win32 window on a thread of its own (window_thread), which reads the debug keys and
 * the settings menu's keys; display.ini's size, mode and pointer are gpu_display.c's
 * (display_message). Linux: the window is SDL's, made and run by the main thread
 * (linux/window.c), which passes the debug keys on here; DXVK takes the SDL_Window as the swap
 * chain's HWND. */
#ifndef __APPLE__
#include <stdio.h>
#include <stdlib.h>

#include "display.h"
#include "gpu_backend.h"   /* (gfx_closing, gfx_window_handle) */
#include "gpu_menu.h"
#include "gpu_window.h"

static HWND window;
static INIT_ONCE once = INIT_ONCE_STATIC_INIT;

/* Debug keys, taken at the next present: F1 the overlay, F2 its details, F3 a screenshot,
 * F4 a log of the next frame's draws and its render targets, F5 depth sampling on/off, F6 a
 * 10-second sampling profile. */
static volatile LONG hotkeys;
long gfx_take_hotkeys(void) { return InterlockedExchange(&hotkeys, 0); }

#ifdef _WIN32
/* The settings menu's keys (gpu_menu.c): Esc always, the others while it is open. */
static int menu_keys(UINT msg, WPARAM w, LPARAM l) {
    if (msg == WM_CHAR) {
        if (!menu_is_open()) return 0;
        menu_char((unsigned)w);
        return 1;
    }
    if (msg != WM_KEYDOWN) return 0;
    int repeat = (l & (1 << 30)) != 0, key = 0;
    switch (w) {
    case VK_ESCAPE: if (!repeat) key = MENU_KEY_ESC; break;
    case VK_UP: key = MENU_KEY_UP; break;
    case VK_DOWN: key = MENU_KEY_DOWN; break;
    case VK_LEFT: key = MENU_KEY_LEFT; break;
    case VK_RIGHT: key = MENU_KEY_RIGHT; break;
    case VK_RETURN: if (!repeat) key = MENU_KEY_ENTER; break;
    case VK_BACK: key = MENU_KEY_BACKSPACE; break;
    case VK_DELETE: key = MENU_KEY_DELETE; break;
    case VK_TAB: if (!repeat) key = GetKeyState(VK_SHIFT) & 0x8000 ? MENU_KEY_SHIFT_TAB : MENU_KEY_TAB; break;
    case VK_PRIOR: if (!repeat) key = MENU_KEY_PAGE_UP; break;     /* (the menu's pages, as L and R) */
    case VK_NEXT: if (!repeat) key = MENU_KEY_PAGE_DOWN; break;
    }
    if (!key || (key != MENU_KEY_ESC && !menu_is_open())) return 0;
    menu_key(key);
    return 1;
}

/* The pointer, for the same menu. */
static int menu_mouse(HWND h, UINT msg, WPARAM w, LPARAM l) {
    if (!menu_is_open()) return 0;
    if (msg == WM_MOUSEMOVE) {   /* (Windows also sends one when the window changes under a still pointer: not a move) */
        static POINT last;
        POINT p;
        GetCursorPos(&p);
        if (p.x == last.x && p.y == last.y) return 0;
        last = p;
    }
    if (msg == WM_MOUSEMOVE || msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN) {
        RECT c;
        GetClientRect(h, &c);
        menu_mouse_move((short)LOWORD(l), (short)HIWORD(l), c.right, c.bottom);
    }
    switch (msg) {
    case WM_LBUTTONDOWN: menu_key(MENU_MOUSE_LEFT); return 1;
    case WM_RBUTTONDOWN: menu_key(MENU_MOUSE_RIGHT); return 1;
    case WM_MOUSEWHEEL: {   /* (a fine-grained wheel sends less than a notch at a time) */
        static int wheel;
        wheel += GET_WHEEL_DELTA_WPARAM(w);
        for (; wheel >= WHEEL_DELTA; wheel -= WHEEL_DELTA) menu_key(MENU_WHEEL_UP);
        for (; wheel <= -WHEEL_DELTA; wheel += WHEEL_DELTA) menu_key(MENU_WHEEL_DOWN);
        return 1; }
    }
    return 0;
}

/* Full screen (display.ini mouse_lock, the Display page's Mouse row): the pointer kept in the window while it has the
 * focus - the Windows key or Alt+Tab takes the focus and lets it out; back in front, it is kept in again. Windowed: never. */
static int mouse_clipped;
static void mouse_lock(HWND h, int active) {
    int want = active && display_mouse_lock() && display_fullscreen_now();
    /* (the window's monitor, not its inside: while the window changes shape - into a fight - its inside can be a few
     * pixels in the screen's middle, and the pointer was kept there, unable to move and so to undo it; owner, 2026-12-15) */
    MONITORINFO mi = {sizeof mi};
    if (want && GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi) &&
        mi.rcMonitor.right - mi.rcMonitor.left >= 200 && mi.rcMonitor.bottom - mi.rcMonitor.top >= 200) {
        ClipCursor(&mi.rcMonitor);
        mouse_clipped = 1;
    } else if (mouse_clipped) {
        ClipCursor(NULL);
        mouse_clipped = 0;
    }
}

/* The pointer on the character select (hle_cursor_mouse.c), while OpenSmash's menu is closed: the hand is the pointer
 * there - the pointer hidden over the window (only there: it leaves the window, and the Windows key and other windows
 * have it, as ever), its moves told in the layout's units (the window's pixels scaled to its 1080 high).
 * The moves are the mouse's own (raw input, registered for this window the first time the pointer is over the select
 * screen): the pointer stops at the screen's edge, the mouse does not - the hand goes on to the select screen's edges
 * whatever the pointer's place. While the pointer is outside the window they are not the hand's. A mouse sending no
 * raw moves (a remote desktop, a pen) moves it by the pointer's moves instead.
 * A press only while the select screen is up (elsewhere a click is the window's as before), the pointer held for the
 * window until the buttons are up; a release always counts. */
void cursor_mouse_move(double dx, double dy);
void cursor_mouse_button(int which, int down);
int cursor_mouse_wants(void);
static double layout_scale(HWND h) {
    RECT c;
    return GetClientRect(h, &c) && c.bottom - c.top > 0 ? 1080.0 / (double)(c.bottom - c.top) : 1.0;
}
static int pointer_inside(HWND h) {
    POINT p;
    RECT c;
    if (GetCapture() == h) return 1;
    if (!GetCursorPos(&p) || WindowFromPoint(p) != h || !ScreenToClient(h, &p) || !GetClientRect(h, &c)) return 0;
    return PtInRect(&c, p);
}
static int cursor_mouse(HWND h, UINT msg, WPARAM w, LPARAM l, LRESULT *result) {
    static POINT last = {-100000, -100000};
    static int tracking, raw_on, raw_seen;
    (void)w;
    if (menu_is_open() && msg != WM_LBUTTONUP && msg != WM_RBUTTONUP) { last.x = -100000; return 0; }
    switch (msg) {
    case WM_SETCURSOR:
        if (LOWORD(l) != HTCLIENT || !cursor_mouse_wants()) return 0;
        SetCursor(NULL);
        *result = TRUE;
        return 1;
    case WM_INPUT: {   /* (the mouse's own moves; DefWindowProc still gets the message) */
        RAWINPUT ri;
        UINT size = sizeof ri;
        if (GetRawInputData((HRAWINPUT)l, RID_INPUT, &ri, &size, sizeof(RAWINPUTHEADER)) == (UINT)-1 || ri.header.dwType != RIM_TYPEMOUSE) return 0;
        if (ri.data.mouse.usFlags & MOUSE_MOVE_ABSOLUTE) return 0;   /* (absolute: the pointer's moves are used) */
        raw_seen = 1;
        if ((ri.data.mouse.lLastX || ri.data.mouse.lLastY) && cursor_mouse_wants() && pointer_inside(h)) {
            double k = layout_scale(h);
            cursor_mouse_move(ri.data.mouse.lLastX * k, ri.data.mouse.lLastY * k);
        }
        return 0; }
    case WM_MOUSEMOVE: {
        POINT p = {(short)LOWORD(l), (short)HIWORD(l)};
        if (!cursor_mouse_wants()) { last.x = -100000; return 0; }
        if (!raw_on) {   /* (once: the mouse's raw moves to this window while it is in front) */
            RAWINPUTDEVICE d = {0x01, 0x02, 0, h};
            raw_on = RegisterRawInputDevices(&d, 1, sizeof d) ? 1 : -1;
            fprintf(stderr, "[mouse] the mouse's own moves: %s\n", raw_on > 0 ? "on" : "not given, the pointer's instead");
        }
        if (last.x != -100000 && !raw_seen) {
            double k = layout_scale(h);
            cursor_mouse_move((p.x - last.x) * k, (p.y - last.y) * k);
        }
        last = p;
        SetCursor(NULL);
        if (!tracking) {   /* (the pointer leaving the window: the next entry starts afresh) */
            TRACKMOUSEEVENT t = {sizeof t, TME_LEAVE, h, 0};
            tracking = TrackMouseEvent(&t);
        }
        return 0;
    }
    case WM_MOUSELEAVE:
        tracking = 0;
        last.x = -100000;
        return 0;
    case WM_LBUTTONDOWN:
    case WM_RBUTTONDOWN:
        if (!cursor_mouse_wants()) return 0;
        cursor_mouse_button(msg == WM_RBUTTONDOWN, 1);
        SetCapture(h);
        return 1;
    case WM_LBUTTONUP:
    case WM_RBUTTONUP:
        cursor_mouse_button(msg == WM_RBUTTONUP, 0);
        if (!(GetKeyState(VK_LBUTTON) & 0x8000) && !(GetKeyState(VK_RBUTTON) & 0x8000) && GetCapture() == h) ReleaseCapture();
        return 0;
    }
    return 0;
}

/* (rollback netplay, hle_rb_core.c: what a match's set-up waits for, after the window's own title;
 * "" puts the title back. With a timeout: the window's thread never blocks the caller) */
void gfx_set_status(const char *text) {
    static char base[128];
    if (!window) return;
    if (!base[0]) GetWindowTextA(window, base, sizeof base);
    char t[320];
    if (text && *text) snprintf(t, sizeof t, "%s  -  %s", base, text); else snprintf(t, sizeof t, "%s", base);
    SendMessageTimeoutA(window, WM_SETTEXT, 0, (LPARAM)t, SMTO_ABORTIFHUNG, 200, NULL);
}

void rbl_upnp_close(void);   /* (rollback netplay, hle_rb_link.c: the router's port mapping, if SSBU_RB_UPNP=1 made one; ExitProcess runs no atexit) */
static LRESULT CALLBACK window_proc(HWND h, UINT msg, WPARAM w, LPARAM l) {
    LRESULT result;
    if (msg == WM_ACTIVATE) mouse_lock(h, LOWORD(w) != WA_INACTIVE);   /* (the Windows key, Alt+Tab: let out; back: kept in) */
    if (msg == WM_KILLFOCUS) mouse_lock(h, 0);
    if (msg == WM_MOUSEMOVE || msg == WM_SIZE || msg == WM_MOVE) mouse_lock(h, GetForegroundWindow() == h);   /* (a setting or the mode changed) */
    if (display_message(h, msg, w, l, &result)) return result;   /* size, full screen, pointer (gpu_display.c) */
    if (msg == WM_CLOSE) { fprintf(stderr, "[gfx] window closed\n"); { void perf_session_write(int clean); perf_session_write(1); } gfx_closing(); rbl_upnp_close(); { void pad_power_off(void); pad_power_off(); } fflush(stderr); ExitProcess(0); }
    if (msg == WM_KEYDOWN && ((w >= VK_F1 && w <= VK_F6) || w == VK_F9) && !(l & (1 << 30))) InterlockedOr(&hotkeys, 1 << (w - VK_F1));
    if (menu_keys(msg, w, l)) return 0;
    if (msg == WM_MOUSEACTIVATE && LOWORD(l) == HTCLIENT && menu_is_open()) return MA_ACTIVATEANDEAT;   /* (the click that brings the window back isn't a press in the menu) */
    if (menu_mouse(h, msg, w, l)) return 0;
    if (cursor_mouse(h, msg, w, l, &result)) return msg == WM_SETCURSOR ? result : 0;
    return DefWindowProcW(h, msg, w, l);
}

static DWORD WINAPI window_thread(LPVOID done) {
    SetThreadDescription(GetCurrentThread(), L"window");
    /* The launcher's icon, embedded in this exe (tools/cc.py). A missing one leaves the class without an icon. */
    HICON icon = (HICON)LoadImageW(GetModuleHandleW(NULL), MAKEINTRESOURCEW(1), IMAGE_ICON, 0, 0, LR_DEFAULTSIZE);
    HICON small_icon = (HICON)LoadImageW(GetModuleHandleW(NULL), MAKEINTRESOURCEW(1), IMAGE_ICON, 16, 16, 0);
    WNDCLASSEXW wc;
    memset(&wc, 0, sizeof wc);
    wc.cbSize = sizeof wc;
    wc.style = CS_HREDRAW | CS_VREDRAW;
    wc.lpfnWndProc = window_proc;
    wc.hInstance = GetModuleHandleW(NULL);
    wc.hIcon = icon;
    wc.hCursor = LoadCursor(NULL, IDC_ARROW);
    wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
    wc.lpszClassName = L"ssbu";
    wc.hIconSm = small_icon ? small_icon : icon;
    RegisterClassExW(&wc);
    window = display_create_window(wc.hInstance, L"ssbu", L"Super Smash Bros. Ultimate (native)");
    /* Keep the screen saver and display sleep away while the game runs, as a game or a video player
     * does (#101). ES_CONTINUOUS holds for this thread's life, which is the window's: set once, no
     * per-frame cost. (Linux/macOS: SDL turns the screen saver off when it makes the window.) */
    if (window && !getenv("SSBU_SKYLINE_PROBE")) SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED);
    SetEvent((HANDLE)done);
    MSG m;
    while (GetMessageW(&m, NULL, 0, 0) > 0) { TranslateMessage(&m); DispatchMessageW(&m); }
    return 0;
}

static BOOL CALLBACK open_window(PINIT_ONCE o, PVOID p, PVOID *c) {
    (void)o; (void)p; (void)c;
    HANDLE done = CreateEventW(NULL, TRUE, FALSE, NULL);
    CreateThread(NULL, 0, window_thread, done, 0, NULL);
    WaitForSingleObject(done, INFINITE);
    return TRUE;
}
#else
void *rt_window(void);
void gfx_hotkey(int n) { InterlockedOr(&hotkeys, 1 << n); }

static BOOL CALLBACK open_window(PINIT_ONCE o, PVOID p, PVOID *c) {
    (void)o; (void)p; (void)c;
    window = (HWND)rt_window();
    return TRUE;
}
#endif

void *gfx_window_open(void) {
    InitOnceExecuteOnce(&once, open_window, NULL, NULL);
    return window;
}

int gfx_window_focused(void) { return window && GetForegroundWindow() == window; }
void *gfx_window_handle(void) { return window; }
#endif
