/* Questions, messages and progress in the look of the game's own box ("A challenger named ... approaches!"): the pale box
 * with its rings, a black edge and a crooked shadow, over the game made pale; dark text, the choice in orange. For what the
 * game would ask itself: a mod another player has (hle_mod_share.c), new mods going on (hle_swap.c).
 *
 * Windows: the box is a picture, its text in the game's letters - Open Sans, the open font the game's text is in here
 * (third_party/fonts_open, hle_pl.c), and the buttons in the console's own bold font when the player has it (dump/fonts).
 * Elsewhere, or without the font: the same shapes with the menu's letters. In gpu_menu.c alone (its ovl_ calls and text_w). */
#pragma once

#define GB_PALE OVL_RGBA(241, 241, 236, 255)
#define GB_BLACK OVL_RGBA(0, 0, 0, 255)
#define GB_ORANGE OVL_RGBA(231, 114, 0, 255)
#define GB_GREY OVL_RGBA(180, 180, 168, 255)
enum { GB_W = 1346, GB_H = 804, GB_BAR_W = 860, GB_BAR_H = 136 };   /* (1080p pixels, as in the game) */

typedef struct GbRect { float x, y, w, h; } GbRect;
/* the two buttons in the box (yes: right), larger when it is the one chosen */
static void gb_choices(const char *names[3]) {
    names[0] = ui_text(ask_scope ? "No" : "Not Now");
    names[1] = ui_text(ask_scope ? "Yes" : "OK");
    names[2] = ask_scope ? "Yes (this session only)" : "";
}
static GbRect gb_button(int yes, int chosen)
{
    if (ask_scope) {
        float w = (yes == 2 ? 640 : 236) + (chosen ? 40 : 0);
        float h = chosen ? 123 : 94, cx = yes == 1 ? 198 : yes == 2 ? 673 : 1148;
        return (GbRect){cx-w/2,686-h/2,w,h};
    }
    float w = chosen ? 583 : 531, h = chosen ? 123 : 94, cx = yes ? 988 : 358, cy = 686;
    return (GbRect){cx - w / 2, cy - h / 2, w, h};
}

#ifdef _WIN32
#pragma comment(lib, "gdi32.lib")
typedef struct { unsigned char *px; unsigned w, h, version; size_t cap; char key[8192]; } GamePicture;
static GamePicture gb;
static HFONT gb_fonts[2];
static int gb_state;      /* 0 not tried, 1 the fonts are there, -1 not */
static const wchar_t *gb_bold = L"Open Sans";

static void gb_open(void)
{
    char path[1200];
    gb_state = -1;
    snprintf(path, sizeof path, "%s/../../third_party/fonts_open/nintendo_udsg-r_std_003.ttf", rt_data_dir ? rt_data_dir : "dump/modules");
    if (!AddFontResourceExA(path, FR_PRIVATE, NULL)) return;
    gb_state = 1;
    /* the console's bold font as hle_pl.c reads it: a .bfttf is a TrueType font behind 8 bytes, its words XORed with a key */
    snprintf(path, sizeof path, "%s/../fonts/nintendoP_NewRodin-EB_003.bfttf", rt_data_dir ? rt_data_dir : "dump/modules");
    FILE *f = fopen(path, "rb");
    if (!f) return;
    long n = fseek(f, 0, SEEK_END) ? 0 : ftell(f);
    u32 *b = n > 12 && n < 32 << 20 ? malloc((size_t)n + 4) : NULL;
    rewind(f);
    if (b && fread(b, 1, (size_t)n, f) == (size_t)n)
    {
        u32 key = _byteswap_ulong(_byteswap_ulong(b[0]) ^ 0x7F9A0218u);
        DWORD made = 0;
        for (long k = 2; k < n / 4; k++) b[k] ^= key;
        if (AddFontMemResourceEx(b + 2, (DWORD)n - 8, NULL, &made) && made) gb_bold = L"nintendoP_NewRodin-EB_003";
    }
    free(b);
    fclose(f);
}
static HFONT gb_font(int bold, float size, const wchar_t *text)
{
    const wchar_t *name = bold ? gb_bold : L"Open Sans";
    for (const wchar_t *t = text; *t; t++) if (*t >= 0x1100) name = *t >= 0xAC00 && *t <= 0xD7AF ? L"Malgun Gothic" : L"Yu Gothic UI";   /* (not in those fonts) */
    int heavy = bold && wcscmp(name, L"nintendoP_NewRodin-EB_003");
    return CreateFontW(-(int)(size + 0.5f), 0, 0, 0, heavy ? FW_BOLD : FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, OUT_TT_PRECIS, CLIP_DEFAULT_PRECIS,
                       ANTIALIASED_QUALITY, DEFAULT_PITCH, name);
}
static void gb_dot(int x, int y, unsigned color, unsigned a)
{
    if (x < 0 || y < 0 || x >= (int)gb.w || y >= (int)gb.h || !a) return;
    unsigned char *p = gb.px + ((size_t)y * gb.w + (size_t)x) * 4;
    for (int k = 0; k < 3; k++) p[k] = (unsigned char)((p[k] * (255 - a) + (color >> 8 * k & 255) * a + 127) / 255);
    p[3] = 255;
}
static void gb_fill(float x, float y, float w, float h, unsigned color)
{
    int x0 = (int)(x + 0.5f), y0 = (int)(y + 0.5f), x1 = (int)(x + w + 0.5f), y1 = (int)(y + h + 0.5f);
    for (int j = y0; j < y1; j++) for (int i = x0; i < x1; i++) gb_dot(i, j, color, 255);
}
/* One line: cx its middle, or its left when `left`; cy its middle. edge: a black edge that wide around the letters. */
static float gb_line(const wchar_t *t, int bold, float size, float cx, float cy, int left, unsigned color, int edge, int measure)
{
    HDC dc = CreateCompatibleDC(NULL);
    HFONT font = gb_font(bold, size, t);
    HGDIOBJ was = SelectObject(dc, font);
    SIZE z = {0};
    GetTextExtentPoint32W(dc, t, (int)wcslen(t), &z);
    if (!measure && z.cx > 0 && z.cy > 0)
    {
        int pad = edge + 2, w = z.cx + 2 * pad, h = z.cy + 2 * pad;
        BITMAPINFO bi = {.bmiHeader = {sizeof bi.bmiHeader, w, -h, 1, 32, BI_RGB}};
        unsigned char *bits = NULL;
        HBITMAP bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, (void **)&bits, NULL, 0);
        if (bmp && bits)
        {
            HGDIOBJ old = SelectObject(dc, bmp);
            SetBkMode(dc, TRANSPARENT);
            SetTextColor(dc, RGB(255, 255, 255));
            TextOutW(dc, pad, pad, t, (int)wcslen(t));
            GdiFlush();
            int x0 = (int)(left ? cx : cx - (float)z.cx / 2) - pad, y0 = (int)(cy - (float)z.cy / 2) - pad;
            if (edge)
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                {
                    unsigned most = 0;
                    for (int j = -edge; j <= edge; j++) for (int i = -edge; i <= edge; i++)
                        if (i * i + j * j <= edge * edge + 1 && x + i >= 0 && x + i < w && y + j >= 0 && y + j < h)
                        {
                            unsigned a = bits[((y + j) * w + x + i) * 4 + 1];
                            most = a > most ? a : most;
                        }
                    gb_dot(x0 + x, y0 + y, 0, most);
                }
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) gb_dot(x0 + x, y0 + y, color, bits[(y * w + x) * 4 + 1]);
            SelectObject(dc, old);
        }
        if (bmp) DeleteObject(bmp);
    }
    SelectObject(dc, was);
    DeleteObject(font);
    DeleteDC(dc);
    return (float)z.cx;
}
/* text's lines, wrapped to `most` pixels: drawn from cy (the first one's middle) down, or only counted */
static int gb_lines(const char *text, int bold, float size, float cx, float cy, float step, float most, unsigned color, int draw, float *widest)
{
    wchar_t all[700], line[700] = L"", next[700];
    int n = 0;
    if (!MultiByteToWideChar(CP_UTF8, 0, text, -1, all, 700)) return 0;
    for (wchar_t *at = all;;)
    {
        size_t k = wcscspn(at, L" \n");
        while (k > 1 && k < 600)   /* (one word longer than a line, or a language with no spaces: cut) */
        {
            wchar_t c = at[k];
            at[k] = 0;
            float w = gb_line(at, bold, size, 0, 0, 0, 0, 0, 1);
            at[k] = c;
            if (w <= most) break;
            k = (size_t)((float)k * most / w) < k ? (size_t)((float)k * most / w) : k - 1;
        }
        if (!k && at[0] && at[0] != ' ' && at[0] != '\n') k = 1;
        _snwprintf(next, 699, L"%ls%ls%.*ls", line, line[0] && at > all && (at[-1] == ' ') ? L" " : L"", (int)k, at);
        next[699] = 0;
        int over = line[0] && gb_line(next, bold, size, 0, 0, 0, 0, 0, 1) > most;
        if (over)
        {
            float w = gb_line(line, bold, size, cx, cy + step * (float)n, 0, color, 0, !draw);
            if (widest && w > *widest) *widest = w;
            n++;
            _snwprintf(next, 699, L"%.*ls", (int)k, at);
        }
        wcscpy(line, next);
        at += k;
        if (!*at || *at == '\n')
        {
            float w = line[0] ? gb_line(line, bold, size, cx, cy + step * (float)n, 0, color, 0, !draw) : 0;
            if (widest && w > *widest) *widest = w;
            n++;
            line[0] = 0;
            if (!*at) return n;
            at++;
        }
        else if (*at == ' ') at++;
    }
}
/* A new picture of w x h unless `key` says it is the one there: 1 when it has to be drawn, 0 not, -1 no picture. */
static int gb_begin(const char *key, float w, float h)
{
    if (!gb_state) gb_open();
    if (gb_state < 0) return -1;
    if (gb.px && !strcmp(gb.key, key)) return 0;
    unsigned pw = (unsigned)(w + 0.5f), ph = (unsigned)(h + 0.5f);
    size_t need = (size_t)pw * ph * 4;
    if (need > gb.cap)
    {
        unsigned char *p = realloc(gb.px, need);
        if (!p) return -1;
        gb.px = p;
        gb.cap = need;
    }
    gb.w = pw;
    gb.h = ph;
    gb.version = gb.version ? gb.version + 1 : 0x47420001u;   /* (not the news picture's numbers: the renderers go by them) */
    snprintf(gb.key, sizeof gb.key, "%s", key);
    return 1;
}
static void gb_ground(float s, float cx, float cy)
{
    static const unsigned TONE[4] = {OVL_RGBA(241, 241, 236, 255), OVL_RGBA(244, 244, 241, 255), OVL_RGBA(241, 241, 236, 255), OVL_RGBA(236, 236, 226, 255)};
    static const float R[3] = {402, 501, 614};
    for (unsigned y = 0; y < gb.h; y++) for (unsigned x = 0; x < gb.w; x++)
    {
        float dx = (float)x - cx, dy = (float)y - cy, r = sqrtf(dx * dx + dy * dy);
        gb_dot((int)x, (int)y, TONE[0], 255);
        for (int k = 0; k < 3; k++)
        {
            float a = r - R[k] * s + 0.5f;
            if (a > 0) gb_dot((int)x, (int)y, TONE[k + 1], a >= 1 ? 255 : (unsigned)(a * 255));
        }
    }
    float e = 3 * s < 1 ? 1 : 3 * s, w = (float)gb.w, h = (float)gb.h;
    gb_fill(0, 0, w, e, 0); gb_fill(0, h - e, w, e, 0); gb_fill(0, 0, e, h, 0); gb_fill(w - e, 0, e, h, 0);
}
static void gb_show(float x, float y)
{
    ovl_image_tint(gb.px, gb.w, gb.h, gb.version, 0, 0, (float)gb.w, (float)gb.h, x, y, (float)gb.w, (float)gb.h, 0xFFFFFFFFu, 1);
}
#endif

static void gb_shadow(float x, float y, float w, float h, float s)
{
    float q[8] = {x - 22 * s, y + 38 * s, x + w + 4 * s, y - 14 * s, x + w + 26 * s, y + h - 6 * s, x + 12 * s, y + h + 34 * s};
    ovl_quad_soft(q, OVL_RGBA(20, 16, 30, 110));
}
static void gb_plain(float x, float y, float w, float h, float s)   /* (no picture: the box alone) */
{
    ovl_rect(x, y, w, h, GB_BLACK);
    ovl_rect(x + 3 * s, y + 3 * s, w - 6 * s, h - 6 * s, GB_PALE);
}

#ifdef _WIN32
static int gb_question(const char *text, const char *names[3], int yes, float s)
{
    float bw = GB_W * s, bh = GB_H * s;
    char key[900];
    snprintf(key, sizeof key, "ask %d %.4f %s %s\n%s", yes, s, names[0], names[1], text);
    int made = gb_begin(key, bw, bh);
    if (made > 0)
    {
        gb_ground(s, bw / 2, bh / 2);
        float size = 46, step = 60;
        int n = gb_lines(text, 0, size * s, 0, 0, 0, 1180 * s, 0, 0, NULL);
        if (n > 9) { size *= 9.0f / (float)n; step *= 9.0f / (float)n; n = gb_lines(text, 0, size * s, 0, 0, 0, 1180 * s, 0, 0, NULL); }
        gb_lines(text, 0, size * s, bw / 2, (322 - step * (float)(n - 1) / 2) * s, step * s, 1180 * s, 0, 1, NULL);
        for (int k = 0; k < 2 + ask_scope; k++)
        {
            GbRect r = gb_button(k, k == yes);
            wchar_t t[80] = L"";
            MultiByteToWideChar(CP_UTF8, 0, names[k], -1, t, 80);
            if (k == yes)
            {
                gb_fill(r.x * s, r.y * s, r.w * s, r.h * s, OVL_RGBA(224, 124, 0, 255));
                gb_fill((r.x + 9) * s, (r.y + 9) * s, (r.w - 18) * s, (r.h - 18) * s, 0);
                gb_fill((r.x + 17) * s, (r.y + 17) * s, (r.w - 34) * s, (r.h - 34) * s, GB_ORANGE);
            }
            else gb_fill(r.x * s, r.y * s, r.w * s, r.h * s, GB_GREY);
            gb_line(t, 1, (k == 2 ? 38 : 50) * s, (r.x + r.w / 2) * s, (r.y + r.h / 2) * s, 0, k == yes ? OVL_RGBA(255, 255, 255, 255) : OVL_RGBA(226, 227, 228, 255),
                    k == yes ? (int)(5 * s + 0.5f) : 0, 0);
        }
    }
    return made;
}
#endif

/* The question, over everything: yes 1 when OK is the one chosen. at[0], at[1]: where the No and Yes buttons are. */
static void gb_ask(float w, float h, const char *q, const char *detail, int yes, GbRect at[3])
{
    float s = h / 1080;
    if (w / s < GB_W + 80) s = w / (GB_W + 80);
    float bw = GB_W * s, bh = GB_H * s, x = floorf((w - bw) / 2), y = floorf((h - bh) / 2);
    const char *names[3];
    gb_choices(names);
    ovl_rect(0, 0, w, h, OVL_RGBA(255, 255, 255, 110));
    gb_shadow(x, y, bw, bh, s);
    for (int k = 0; k < 2 + ask_scope; k++)
    {
        GbRect r = gb_button(k, k == yes);
        at[k] = (GbRect){x + r.x * s, y + r.y * s, r.w * s, r.h * s};
    }
    char text[620];
    snprintf(text, sizeof text, "%s\n\n%s", ui_text(q), ui_text(detail));
#ifdef _WIN32
    int made = gb_question(text, names, yes, s);
    if (made >= 0) { gb_show(x, y); return; }
#endif
    gb_plain(x, y, bw, bh, s);
    char lines[700];
    wrap(text, (int)(1180 / 20), lines, sizeof lines);
    ovl_text(x + 86 * s, y + 90 * s, 40 * s, GB_BLACK, lines);
    for (int k = 0; k < 2 + ask_scope; k++)
    {
        ovl_rect(at[k].x, at[k].y, at[k].w, at[k].h, k == yes ? GB_BLACK : GB_GREY);
        if (k == yes) ovl_rect(at[k].x + 9 * s, at[k].y + 9 * s, at[k].w - 18 * s, at[k].h - 18 * s, GB_ORANGE);
        ovl_text(at[k].x + (at[k].w - text_w(names[k], 46 * s)) / 2, at[k].y + (at[k].h - 46 * s) / 2, 46 * s, OVL_RGBA(255, 255, 255, 255), names[k]);
    }
}

/* What goes on, at the bottom: a title and its share done with a bar under them and a line of detail; part < 0: the title alone. */
static void gb_progress(float w, float h, const char *title, const char *detail, float part)
{
    float s = h / 1080;
    if (w / s < GB_BAR_W + 60) s = w / (GB_BAR_W + 60);
    int pct = part < 0 ? -1 : part >= 1 ? 100 : (int)(part * 100);
    float bw = GB_BAR_W * s, bh = GB_BAR_H * s;
    char share[16] = "";
    if (pct >= 0) snprintf(share, sizeof share, "%d%%", pct);
#ifdef _WIN32
    char key[900];
    int fill = pct < 0 ? 0 : (int)((GB_BAR_W - 60) * s * (part > 1 ? 1 : part));   /* (a pixel more: another picture) */
    snprintf(key, sizeof key, "bar %d %d %.4f %s\n%s", pct, fill, s, title, detail);
    if (!gb_state) gb_open();
    if (gb_state > 0 && pct < 0)
    {
        float widest = 0;
        int n = gb_lines(title, 0, 34 * s, 0, 0, 0, w - 120 * s, 0, 0, &widest);
        bw = widest + 72 * s;
        bh = (44 * (float)n + 36) * s;
    }
    float x = floorf((w - bw) / 2), y = floorf(h - bh - 40 * s);
    int made = gb_begin(key, bw, bh);
    if (made > 0)
    {
        wchar_t t[300] = L"";
        gb_ground(s, bw / 2, bh / 2);
        if (pct < 0) gb_lines(title, 0, 34 * s, bw / 2, 40 * s, 44 * s, w - 120 * s, 0, 1, NULL);
        else
        {
            MultiByteToWideChar(CP_UTF8, 0, share, -1, t, 300);
            float sw = gb_line(t, 1, 34 * s, 0, 0, 0, 0, 0, 1);
            gb_line(t, 1, 34 * s, bw - 30 * s - sw, 34 * s, 1, 0, 0, 0);
            t[0] = 0;
            MultiByteToWideChar(CP_UTF8, 0, title, -1, t, 299);
            float room = bw - 90 * s - sw;
            for (size_t n = wcslen(t); n > 4 && gb_line(t, 0, 34 * s, 0, 0, 0, 0, 0, 1) > room; n--) { t[n - 1] = 0; t[n - 2] = t[n - 3] = t[n - 4] = '.'; }
            gb_line(t, 0, 34 * s, 30 * s, 34 * s, 1, 0, 0, 0);
            gb_fill(27 * s, 59 * s, bw - 54 * s, 26 * s, 0);
            gb_fill(30 * s, 62 * s, bw - 60 * s, 20 * s, GB_GREY);
            gb_fill(30 * s, 62 * s, (float)fill, 20 * s, GB_ORANGE);
            t[0] = 0;
            MultiByteToWideChar(CP_UTF8, 0, detail, -1, t, 299);
            float dw = gb_line(t, 0, 26 * s, 0, 0, 0, 0, 0, 1), fit = dw > bw - 60 * s ? (bw - 60 * s) / dw : 1;
            gb_line(t, 0, 26 * s * fit, 30 * s, 108 * s, 1, OVL_RGBA(70, 70, 66, 255), 0, 0);
        }
    }
    if (made >= 0)
    {
        float q[8] = {x - 10 * s, y + 12 * s, x + bw + 2 * s, y - 6 * s, x + bw + 12 * s, y + bh, x + 6 * s, y + bh + 14 * s};
        ovl_quad_soft(q, OVL_RGBA(20, 16, 30, 110));
        gb_show(x, y);
        return;
    }
#else
    float x = (w - bw) / 2, y = h - bh - 40 * s;
#endif
    char lines[700];
    wrap(title, pct < 0 ? 50 : 40, lines, sizeof lines);
    gb_plain(x, y, bw, bh, s);
    ovl_text(x + 30 * s, y + 16 * s, 32 * s, GB_BLACK, lines);
    if (pct < 0) return;
    ovl_text(x + bw - 30 * s - text_w(share, 32 * s), y + 16 * s, 32 * s, GB_BLACK, share);
    ovl_rect(x + 27 * s, y + 59 * s, bw - 54 * s, 26 * s, GB_BLACK);
    ovl_rect(x + 30 * s, y + 62 * s, bw - 60 * s, 20 * s, GB_GREY);
    ovl_rect(x + 30 * s, y + 62 * s, (bw - 60 * s) * (part > 1 ? 1 : part), 20 * s, GB_ORANGE);
    ovl_text(x + 30 * s, y + 94 * s, 24 * s, GB_BLACK, detail);
}
