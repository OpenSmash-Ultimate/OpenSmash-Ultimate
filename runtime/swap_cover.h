/* hle_swap.c: the picture the game before showed last stays over this one's window while it goes back to the room by itself, so
 * the player sees their screen stand still for a moment, not a title, a menu and a list of rooms. A window of its own over the
 * game's, which it follows; the buttons and the sound rest as long (swap_covered). Gone once the game is in the room, or is not
 * on its way there any more, or after COVER_MOST_MS. */
#pragma once
enum { COVER_MOST_MS = 45000, COVER_TICK_MS = 15 };
static struct { HBITMAP picture; int w, h; HWND over; char what[160]; u64 since; int (*done)(u64 ms); } cover;
static volatile LONG covered;

/* What a window shows, whatever lies over it. 1: taken. */
static int cover_take(HWND from) {
    RECT r;
    if (!from || IsIconic(from) || !IsWindowVisible(from) || !GetClientRect(from, &r) || r.right < 64 || r.bottom < 64) return 0;
    HDC screen = GetDC(NULL), dc = CreateCompatibleDC(screen);
    HBITMAP b = CreateCompatibleBitmap(screen, r.right, r.bottom);
    HGDIOBJ was = SelectObject(dc, b);
    int any = 0;
    for (int i = 0; b && i < 4 && !any; i++) {   /* (a picture that could not be read is black; the first one sometimes is) */
        if (i) Sleep(40);
        if (!PrintWindow(from, dc, 3)) continue;   /* (PW_CLIENTONLY | PW_RENDERFULLCONTENT: what the graphics card draws there too) */
        for (int y = 1; y < 16 && !any; y++) for (int x = 1; x < 16 && !any; x++) any = (GetPixel(dc, r.right * x / 16, r.bottom * y / 16) & 0xFFFFFF) != 0;
    }
    SelectObject(dc, was);
    DeleteDC(dc);
    ReleaseDC(NULL, screen);
    if (!any) { if (b) DeleteObject(b); return 0; }
    cover.picture = b; cover.w = r.right; cover.h = r.bottom;
    return 1;
}
static void cover_paint(HWND h) {
    PAINTSTRUCT ps;
    RECT r;
    HDC to = BeginPaint(h, &ps);
    GetClientRect(h, &r);
    HDC dc = CreateCompatibleDC(to), from = CreateCompatibleDC(to);
    HBITMAP page = CreateCompatibleBitmap(to, r.right, r.bottom);
    HGDIOBJ old_page = SelectObject(dc, page), old_from = SelectObject(from, cover.picture);
    SetStretchBltMode(dc, HALFTONE);
    StretchBlt(dc, 0, 0, r.right, r.bottom, from, 0, 0, cover.w, cover.h, SRCCOPY);
    int s = r.bottom / 18 < 24 ? 24 : r.bottom / 18;
    RECT bar = {r.right / 2 - s * 9, r.bottom / 2 - s, r.right / 2 + s * 9, r.bottom / 2 + s}, in = bar;
    FillRect(dc, &bar, GetStockObject(BLACK_BRUSH));
    InflateRect(&in, -s / 12 - 1, -s / 12 - 1);
    FillRect(dc, &in, GetStockObject(WHITE_BRUSH));
    HBRUSH orange = CreateSolidBrush(RGB(245, 130, 30));
    int wide = in.right - in.left, piece = wide / 5;   /* (a mark that runs along the bottom: it is not stuck) */
    int at = (int)((GetTickCount64() - cover.since) / 2 % (u64)(wide + piece)) - piece;
    RECT run = {in.left + (at < 0 ? 0 : at), in.bottom - s / 7, in.left + (at + piece > wide ? wide : at + piece), in.bottom};
    FillRect(dc, &run, orange);
    DeleteObject(orange);
    HFONT font = CreateFontW(-s * 11 / 20, 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
    HGDIOBJ old_font = SelectObject(dc, font);
    wchar_t text[200] = L"";
    MultiByteToWideChar(CP_UTF8, 0, cover.what, -1, text, 200);
    SetBkMode(dc, TRANSPARENT);
    in.bottom -= s / 7;
    DrawTextW(dc, text, -1, &in, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
    BitBlt(to, 0, 0, r.right, r.bottom, dc, 0, 0, SRCCOPY);
    SelectObject(dc, old_font); SelectObject(dc, old_page); SelectObject(from, old_from);
    DeleteObject(font); DeleteObject(page);
    DeleteDC(dc); DeleteDC(from);
    EndPaint(h, &ps);
}
static void cover_follow(HWND h) {
    RECT r, is;
    POINT at = {0, 0};
    if (!IsWindow(cover.over) || !GetClientRect(cover.over, &r) || !ClientToScreen(cover.over, &at)) return;
    GetWindowRect(h, &is);
    if (is.left != at.x || is.top != at.y || is.right - is.left != r.right || is.bottom - is.top != r.bottom)
        SetWindowPos(h, NULL, at.x, at.y, r.right, r.bottom, SWP_NOACTIVATE | SWP_NOZORDER);
}
static LRESULT CALLBACK cover_proc(HWND h, UINT msg, WPARAM w, LPARAM l) {
    u64 ms = GetTickCount64() - cover.since;
    switch (msg) {
    case WM_TIMER:
        if (ms > COVER_MOST_MS || !IsWindow(cover.over) || cover.done(ms)) { DestroyWindow(h); return 0; }
        cover_follow(h);
        InvalidateRect(h, NULL, FALSE);
        return 0;
    case WM_PAINT: cover_paint(h); return 0;
    case WM_ERASEBKGND: return 1;
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
    case WM_DESTROY: PostQuitMessage(0); return 0;
    }
    return DefWindowProcW(h, msg, w, l);
}
static DWORD WINAPI cover_thread(void *ready) {
    WNDCLASSW c = {.lpfnWndProc = cover_proc, .hInstance = GetModuleHandleW(NULL), .hCursor = LoadCursorW(NULL, (LPCWSTR)IDC_ARROW), .lpszClassName = L"opensmash-cover"};
    RegisterClassW(&c);
    HWND h = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | (GetWindowLongPtrW(cover.over, GWL_EXSTYLE) & WS_EX_TOPMOST), c.lpszClassName, L"", WS_POPUP,
                             0, 0, cover.w, cover.h, cover.over, NULL, c.hInstance, NULL);
    if (h) {
        cover_follow(h);
        InterlockedExchange(&covered, 1);
        ShowWindow(h, SW_SHOWNOACTIVATE);
        UpdateWindow(h);
        SetTimer(h, 1, COVER_TICK_MS, NULL);
    }
    SetEvent(ready);
    MSG m;
    while (h && GetMessageW(&m, NULL, 0, 0) > 0) { TranslateMessage(&m); DispatchMessageW(&m); }
    InterlockedExchange(&covered, 0);
    DeleteObject(cover.picture);
    cover.picture = NULL;
    return 0;
}
/* Over `over`, until done says so. */
static void cover_show(HWND over, const char *what, int (*done)(u64 ms)) {
    if (!cover.picture || !over) return;
    cover.over = over; cover.done = done; cover.since = GetTickCount64();
    snprintf(cover.what, sizeof cover.what, "%s", what);
    HANDLE ready = CreateEventA(NULL, TRUE, FALSE, NULL), t = ready ? CreateThread(NULL, 0, cover_thread, ready, 0, NULL) : NULL;
    if (t) { WaitForSingleObject(ready, 2000); CloseHandle(t); }   /* (the event stays: the thread may still be on its way to it) */
}
