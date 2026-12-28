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
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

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
    if (msg == WM_MOUSEMOVE || msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP || msg == WM_RBUTTONDOWN) {
        RECT c;
        GetClientRect(h, &c);
        menu_mouse_move((short)LOWORD(l), (short)HIWORD(l), c.right, c.bottom);
    }
    static int down;   /* (held: what is dragged goes on past the window's edge, and is let go if the letting go was not seen) */
    if (msg == WM_MOUSEMOVE && down && !(w & MK_LBUTTON)) { down = 0; menu_key(MENU_MOUSE_LEFT_UP); }
    if ((msg == WM_MOUSEMOVE || (msg == WM_SETCURSOR && LOWORD(l) == HTCLIENT)) && menu_pointer()) {   /* (over an icon's corner) */
        { int p = menu_pointer(); SetCursor(LoadCursor(NULL, p == 1 ? IDC_SIZENWSE : p == 2 ? IDC_SIZENESW : IDC_SIZEALL)); }
        if (msg == WM_SETCURSOR) return 1;
    }
    switch (msg) {
    case WM_LBUTTONDOWN: down = 1; SetCapture(h); menu_key(MENU_MOUSE_LEFT); return 1;
    case WM_LBUTTONUP: down = 0; menu_key(MENU_MOUSE_LEFT_UP); return 0;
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
 * have it, as ever), its place told in the layout's units each time it moves, and as the window comes back in front or is
 * clicked: the hand is always where the pointer is. Another window in front: the pointer passing over this one is not told.
 * With SSBU_MOUSE_SPEED (a hand of another speed) the mouse's moves are told instead: its own (raw input, registered for
 * this window the first time the pointer is over the select screen), or the pointer's from a mouse that sends none.
 * A press only while the select screen is up (elsewhere a click is the window's as before), the pointer held for the
 * window until the buttons are up; a release always counts. */
void cursor_mouse_move(double dx, double dy);
void cursor_mouse_at(double x, double y);
int cursor_mouse_by_moves(void);
void cursor_mouse_button(int which, int down);
int cursor_mouse_wants(void);
int cursor_mouse_wheels(void);
void cursor_mouse_wheel(int notches);
/* (the other menus, hle_cursor_mouse.c: the pointer shown, its place and clicks told; a click there is the game's) */
int menu_mouse_wants(void);
void menu_mouse_at(int x, int y, int w, int h);
void menu_mouse_away(void);
void menu_mouse_button(int which, int down);
void menu_mouse_wheel(int notches);
void menu_mouse_put(double x, double y);
int cursor_mouse_picking(void);   /* (a panel's menu open on the character select, its colours: the pointer drawn there too) */
int edit_mouse_live(void);   /* (the stage editor's own arrow is where the pointer is) */
int menu_mouse_over(void);   /* (hle_cursor_mouse.c: the pointer over one of the menu's buttons) */
/* The hand as the pointer in the other menus: the character select's own (tools/menu_hand.py makes dump/menu_hand.bin
 * from the player's game files: the open hand, the pointing one, 200 x 220, its fingertip), as big as that screen shows
 * it - 160 x 176 of its layout's units, 1080 of them the window's height - its fingertip the pointer's point; the
 * pointing one over a button. Without the file: the window's pointer as before (said once). */
static HCURSOR hand_cur[2];
static int hand_for_h = -1;
static unsigned char *hand_px;
static unsigned hand_w, hand_h, hand_tx, hand_ty;
static int hand_load(void) {
    static int tried;
    if (tried) return hand_px != NULL;
    tried = 1;
    FILE *f = fopen("dump/menu_hand.bin", "rb");
    unsigned char head[24];
    if (!f) { fprintf(stderr, "[mouse] dump/menu_hand.bin not there (tools/menu_hand.py makes it): the menus keep the window's pointer\n"); return 0; }
    if (fread(head, 1, 24, f) == 24 && !memcmp(head, "OSHAND1", 8)) {
        memcpy(&hand_w, head + 8, 4); memcpy(&hand_h, head + 12, 4); memcpy(&hand_tx, head + 16, 4); memcpy(&hand_ty, head + 20, 4);
        size_t n = (size_t)hand_w * hand_h * 4 * 2;
        if (hand_w && hand_h && hand_w <= 1024 && hand_h <= 1024 && (hand_px = malloc(n)) && fread(hand_px, 1, n, f) != n) { free(hand_px); hand_px = NULL; }
    }
    fclose(f);
    fprintf(stderr, "[mouse] the menus' hand: %s\n", hand_px ? "the character select's" : "dump/menu_hand.bin unreadable: the window's pointer");
    return hand_px != NULL;
}
static HCURSOR hand_make(const unsigned char *src, int ch) {
    double k = 0.8 * ch / 1080.0;   /* (160 of the texture's 200, in the layout's units, to the window's pixels) */
    int w = (int)(hand_w * k + 0.5), h = (int)(hand_h * k + 0.5);
    if (w > 256 || h > 256) { double s = 256.0 / (w > h ? w : h); w = (int)(w * s); h = (int)(h * s); k *= s; }   /* (a pointer's largest) */
    if (w < 8 || h < 8) return NULL;
    BITMAPV5HEADER bi = {0};
    bi.bV5Size = sizeof bi; bi.bV5Width = w; bi.bV5Height = -h; bi.bV5Planes = 1; bi.bV5BitCount = 32; bi.bV5Compression = BI_BITFIELDS;
    bi.bV5RedMask = 0x00FF0000; bi.bV5GreenMask = 0x0000FF00; bi.bV5BlueMask = 0x000000FF; bi.bV5AlphaMask = 0xFF000000;
    void *bits = NULL;
    HDC dc = GetDC(NULL);
    HBITMAP color = CreateDIBSection(dc, (BITMAPINFO *)&bi, DIB_RGB_COLORS, &bits, NULL, 0);
    ReleaseDC(NULL, dc);
    if (!color || !bits) return NULL;
    unsigned *out = bits;
    for (int y = 0; y < h; y++)   /* (each pixel the area it covers averaged, colour weighted by opacity) */
        for (int x = 0; x < w; x++) {
            double x0 = x / k, x1 = (x + 1) / k, y0 = y / k, y1 = (y + 1) / k, sa = 0, sr = 0, sg = 0, sb = 0, sw = 0;
            for (int sy = (int)y0; sy < (int)ceil(y1) && sy < (int)hand_h; sy++)
                for (int sx = (int)x0; sx < (int)ceil(x1) && sx < (int)hand_w; sx++) {
                    double wx = fmin(sx + 1, x1) - fmax(sx, x0), wy = fmin(sy + 1, y1) - fmax(sy, y0), wt = wx * wy;
                    if (wt <= 0) continue;
                    const unsigned char *p = src + 4 * ((size_t)sy * hand_w + sx);
                    double a = p[3] / 255.0;
                    sr += p[0] * a * wt; sg += p[1] * a * wt; sb += p[2] * a * wt; sa += a * wt; sw += wt;
                }
            unsigned A = sw > 0 ? (unsigned)(sa / sw * 255 + 0.5) : 0, R = 0, G = 0, B = 0;
            if (sa > 0) { R = (unsigned)(sr / sa + 0.5); G = (unsigned)(sg / sa + 0.5); B = (unsigned)(sb / sa + 0.5); }
            out[y * w + x] = A << 24 | R << 16 | G << 8 | B;
        }
    HBITMAP mask = CreateBitmap(w, h, 1, 1, NULL);
    ICONINFO ii = {FALSE, (DWORD)(hand_tx * k + 0.5), (DWORD)(hand_ty * k + 0.5), mask, color};
    HCURSOR c = (HCURSOR)CreateIconIndirect(&ii);
    DeleteObject(mask);
    DeleteObject(color);
    return c;
}
/* (WM_SETCURSOR) the hand for this window's height, made again when it changes */
static HCURSOR hand_cursor(HWND h, int pointing) {
    RECT c;
    if (!hand_load() || !GetClientRect(h, &c) || c.bottom - c.top <= 0) return NULL;
    int ch = c.bottom - c.top;
    if (ch != hand_for_h) {
        for (int i = 0; i < 2; i++) { if (hand_cur[i]) DestroyIcon((HICON)hand_cur[i]); hand_cur[i] = hand_make(hand_px + (size_t)i * hand_w * hand_h * 4, ch); }
        hand_for_h = ch;
    }
    return hand_cur[pointing ? 1 : 0];
}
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
/* p in the window's client area: its place in the layout's units */
static int layout_at(HWND h, POINT p, double *lx, double *ly) {
    RECT c;
    unsigned x, y, w, ht;
    if (!GetClientRect(h, &c) || c.right <= 0 || c.bottom <= 0) return 0;
    display_fit((unsigned)c.right, (unsigned)c.bottom, &x, &y, &w, &ht);   /* (where the picture is in it) */
    if (!w || !ht) return 0;
    double k = 1080.0 / ht;
    *lx = (p.x - (double)x - w / 2.0) * k;
    *ly = (y + ht / 2.0 - p.y) * k;
    return 1;
}
/* the hand to the pointer, at p in the window's client area */
static void hand_to(HWND h, POINT p) {
    double x, y;
    if (cursor_mouse_by_moves() || GetForegroundWindow() != h || !layout_at(h, p, &x, &y)) return;
    cursor_mouse_at(x, y);
}
/* (hle_cursor_mouse.c, the game's thread) a panel's menu opened or closed under a pointer standing still: drawn or hidden
 * now - by the window's own thread, as if the pointer had moved */
void pointer_changed(void) {
    HWND h = window;
    if (h && !menu_is_open()) PostMessageW(h, WM_SETCURSOR, (WPARAM)h, MAKELPARAM(HTCLIENT, 0));
}
static int cursor_mouse(HWND h, UINT msg, WPARAM w, LPARAM l, LRESULT *result) {
    static POINT last = {-100000, -100000};
    static int tracking, raw_on, raw_seen;
    (void)w;
    if (msg == WM_KILLFOCUS)   /* (a button held as another window came in front: its letting go is not seen here) */
        for (int i = 0; i < 2; i++) { cursor_mouse_button(i, 0); menu_mouse_button(i, 0); }
    if (menu_is_open() && msg != WM_LBUTTONUP && msg != WM_RBUTTONUP) { last.x = -100000; return 0; }
    switch (msg) {
    case WM_SETFOCUS:   /* (back in front: the pointer has been elsewhere) */
        if (cursor_mouse_wants() && pointer_inside(h)) {
            POINT p;
            if (GetCursorPos(&p) && ScreenToClient(h, &p)) hand_to(h, p);
        }
        return 0;
    case WM_SETCURSOR:
        if (LOWORD(l) != HTCLIENT) return 0;
        if (!HIWORD(l) && !pointer_inside(h)) { *result = TRUE; return 1; }   /* (pointer_changed's, the pointer over another window: theirs) */
        if (!cursor_mouse_wants()) {   /* (the other menus: the character select's hand, if made) */
            HCURSOR hc;
            if (edit_mouse_live()) { SetCursor(NULL); *result = TRUE; return 1; }
            if (!menu_mouse_wants() || !(hc = hand_cursor(h, menu_mouse_over()))) return 0;
            SetCursor(hc);
            *result = TRUE;
            return 1;
        }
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
        if (!cursor_mouse_wants()) {
            last.x = -100000;
            RECT c;
            if (menu_mouse_wants() && GetClientRect(h, &c)) {
                double lx, ly;
                if (cursor_mouse_picking() && layout_at(h, p, &lx, &ly)) menu_mouse_put(lx, ly);   /* (as the hand's place) */
                else menu_mouse_at(p.x, p.y, c.right - c.left, c.bottom - c.top);
                HCURSOR hc = edit_mouse_live() ? NULL : hand_cursor(h, menu_mouse_over());
                if (hc || edit_mouse_live()) SetCursor(hc);
                if (!tracking) { TRACKMOUSEEVENT t = {sizeof t, TME_LEAVE, h, 0}; tracking = TrackMouseEvent(&t); }
            }
            return 0;
        }
        if (!cursor_mouse_by_moves()) {
            if (p.x != last.x || p.y != last.y) hand_to(h, p);   /* (Windows repeats the last place: a stick may have the hand by then) */
        } else if (!raw_on) {   /* (once: the mouse's raw moves to this window while it is in front) */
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
        menu_mouse_away();
        return 0;
    case WM_LBUTTONDOWN:
    case WM_RBUTTONDOWN:
        if (!cursor_mouse_wants()) {
            if (!menu_mouse_wants()) return 0;
            menu_mouse_button(msg == WM_RBUTTONDOWN, 1);
            SetCapture(h);
            return 1;
        }
        { POINT p = {(short)LOWORD(l), (short)HIWORD(l)}; hand_to(h, p); }   /* (pressed where the pointer is) */
        cursor_mouse_button(msg == WM_RBUTTONDOWN, 1);
        SetCapture(h);
        return 1;
    case WM_MOUSEWHEEL: {
        static int turned;
        int hand = cursor_mouse_wants();   /* (the character select: over a fighter's icon, the next skin) */
        if (hand ? !cursor_mouse_wheels() : !menu_mouse_wants()) return 0;
        turned += GET_WHEEL_DELTA_WPARAM(w);
        if (hand) cursor_mouse_wheel(turned / WHEEL_DELTA); else menu_mouse_wheel(turned / WHEEL_DELTA);
        turned %= WHEEL_DELTA;
        return 1; }
    case WM_LBUTTONUP:
    case WM_RBUTTONUP:
        cursor_mouse_button(msg == WM_RBUTTONUP, 0);
        menu_mouse_button(msg == WM_RBUTTONUP, 0);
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
    if (msg == WM_CLOSE) { fprintf(stderr, "[gfx] window closed\n"); { void kernel_thread_line(const char *tag); kernel_thread_line("end"); } { void perf_session_write(int clean); perf_session_write(1); } gfx_closing(); rbl_upnp_close(); { void pad_power_off(void); pad_power_off(); } fflush(stderr); ExitProcess(0); }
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
