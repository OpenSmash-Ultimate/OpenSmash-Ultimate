/* The debug overlay: frame rate, a graph of recent frame times and the renderer's statistics,
 * drawn in the corner of each presented frame; and, while it is open, the settings menu
 * (gpu_menu.c), with the same quads.
 *
 * Text comes from a glyph atlas GDI draws once (a monospaced font, printable ASCII, plus a
 * solid cell for rectangles), at twice the overlay's own text size so the menu's larger text
 * stays sharp; everything is quads from one dynamic vertex buffer. */
#define COBJMACROS
#define _CRT_SECURE_NO_WARNINGS
#include <math.h>
#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>

#include "gpu_overlay.h"
#include "gpu_menu.h"
#include <stddef.h>
#include "display.h"
#include "settings.h"
#include "net.h"
#include "net_ping.h"

#include "ui_font.h"

#define CELL_W 24                 /* the atlas's cells */
#define CELL_H 48
#define TEXT_W 12                 /* the overlay's own letters: half size */
#define TEXT_H 24
#define COLS UI_FONT_COLS
#define ATLAS_W (CELL_W * COLS)
#define ATLAS_H (CELL_H * UI_FONT_ROWS)      /* ' '..'~', then the solid cell (127) */
#define GAME_ROWS 7600             /* under the cells: the game's letters, icons and fighters' shapes, and the round shapes (make_game_font) */
#define TEX_H (ATLAS_H + GAME_ROWS)
#define MAX_QUADS 8192
#define HISTORY 240

typedef struct Vertex { float x, y, u, v; unsigned color; } Vertex;

static ID3D11VertexShader *vs;
static ID3D11PixelShader *ps, *ips;   /* (ips: ovl_image's picture) */
static ID3D11InputLayout *layout;
static ID3D11Buffer *vbuf, *cbuf;
static ID3D11ShaderResourceView *atlas, *img_srv;
static unsigned img_made;   /* the version img_srv holds */
static ID3D11SamplerState *sampler;
static ID3D11BlendState *blend;
static ID3D11RasterizerState *raster;
static int state;   /* 0 not yet, 1 ready, -1 failed */

static Vertex verts[MAX_QUADS * 6];
static unsigned nverts;
static const void *verts_out(void) { return verts; }

/* (a shape that breaks up into dots, ovl_shape: twice its level, 1 to 64, is added to u, which is under 1 without it) */
static const char HLSL[] =
    "cbuffer C : register(b0) { float2 inv_size; };\n"
    "struct I { float2 p : POSITION; float2 uv : TEXCOORD; float4 c : COLOR; };\n"
    "struct O { float4 p : SV_Position; float2 uv : TEXCOORD; float4 c : COLOR; };\n"
    "O vs(I i) { O o; o.p = float4(i.p * inv_size * float2(2, -2) + float2(-1, 1), 0, 1); o.uv = i.uv; o.c = i.c; return o; }\n"
    "Texture2D t : register(t0); SamplerState s : register(s0);\n"
    "float dots2(float2 a) { a = floor(a); return frac(a.x * 0.5f + a.y * a.y * 0.75f); }\n"
    "float dots(float2 p, float level) { float2 a = floor(p * 0.5f);\n"   /* (dots of 2 x 2 pixels; ordered, 8 x 8) */
    "  float o = (dots2(a * 0.25f) * 0.25f + dots2(a * 0.5f)) * 0.25f + dots2(a);\n"
    "  return level < 0.5f ? 1.0f : step(o + 0.0078125f, level / 64.0f); }\n"
    "float4 ps(O i) : SV_Target { float level = floor(i.uv.x * 0.5f);\n"
    "  return float4(i.c.rgb, i.c.a * t.Sample(s, float2(i.uv.x - 2.0f * level, i.uv.y)).r * dots(i.p.xy, level)); }\n"
    "float4 ips(O i) : SV_Target { return t.Sample(s, i.uv) * i.c; }\n";

static ID3DBlob *compile(const char *entry, const char *target) {
    ID3DBlob *code = NULL, *errors = NULL;
    if (FAILED(D3DCompile(HLSL, sizeof HLSL - 1, "overlay", NULL, NULL, entry, target, 0, 0, &code, &errors))) {
        if (errors) { fprintf(stderr, "[overlay] %s\n", (const char *)ID3D10Blob_GetBufferPointer(errors)); ID3D10Blob_Release(errors); }
        return NULL;
    }
    return code;
}

/* The glyphs: drawn white on black by GDI, kept as coverage in a one-channel texture. (Linux:
 * the same drawing, done at build time on Windows - tools/linux/make_overlay_font.c.) */
#ifndef _WIN32
#include "overlay_font.h"
#endif
static unsigned char coverage[ATLAS_W * TEX_H];
static void make_game_font(void);
static int make_coverage(void) {
    static int made;   /* 0 not yet, 1 made, -1 failed */
    if (made) return made > 0;
    made = -1;
#ifdef _WIN32
    HDC dc = CreateCompatibleDC(NULL);
    BITMAPINFO bi;
    memset(&bi, 0, sizeof bi);
    bi.bmiHeader = (BITMAPINFOHEADER){sizeof(BITMAPINFOHEADER), ATLAS_W, -ATLAS_H, 1, 32, BI_RGB};
    void *bits = NULL;
    HBITMAP bmp = CreateDIBSection(dc, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
    if (!bmp) { DeleteDC(dc); return 0; }
    HGDIOBJ old_bmp = SelectObject(dc, bmp);
    HFONT font = CreateFontW(-40, 0, 0, 0, FW_BOLD, 0, 0, 0, ANSI_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY,
                             FIXED_PITCH | FF_MODERN, L"Consolas");
    HGDIOBJ old_font = SelectObject(dc, font);
    SetTextColor(dc, RGB(255, 255, 255));
    SetBkColor(dc, RGB(0, 0, 0));
    SetBkMode(dc, OPAQUE);
    for (int c = 32; c < 127; c++) {
        char ch = (char)c;
        TextOutA(dc, (c - 32) % COLS * CELL_W, (c - 32) / COLS * CELL_H + 2, &ch, 1);
    }
    HFONT unicode_font = CreateFontW(-38, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET,
        OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH, L"Microsoft YaHei UI");
    HFONT japanese_font = CreateFontW(-38, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET,
        OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH, L"Yu Gothic UI");
    HFONT korean_font = CreateFontW(-38, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET,
        OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, ANTIALIASED_QUALITY, DEFAULT_PITCH, L"Malgun Gothic");
    for (unsigned i = 0; i < UI_GLYPH_COUNT; i++) {
        unsigned cp = ui_glyphs[i], cell = 96 + i * 2;
        SelectObject(dc, cp >= 0xac00 && cp <= 0xd7af ? korean_font :
            cp >= 0x3040 && cp <= 0x30ff ? japanese_font : ui_columns(cp) > 1 ? unicode_font : font);
        WCHAR chars[2]; int count = 1;
        if (cp > 0xffff) { cp -= 0x10000; chars[0] = (WCHAR)(0xd800 + (cp >> 10)); chars[1] = (WCHAR)(0xdc00 + (cp & 1023)); count = 2; }
        else chars[0] = (WCHAR)cp;
        TextOutW(dc, cell % COLS * CELL_W, cell / COLS * CELL_H + 2, chars, count);
    }
    GdiFlush();
    const unsigned *px = bits;
    for (int i = 0; i < ATLAS_W * ATLAS_H; i++) coverage[i] = (unsigned char)(px[i] >> 16);   /* red */
#else
    memcpy(coverage, overlay_font, sizeof overlay_font < ATLAS_W * ATLAS_H ? sizeof overlay_font : ATLAS_W * ATLAS_H);
#endif
    int solid = 127 - 32;   /* (filled away from its edges: scaled-down text samples next to its cell, and 'o' is above) */
    for (int y = 4; y < CELL_H - 4; y++) memset(coverage + (solid / COLS * CELL_H + y) * ATLAS_W + solid % COLS * CELL_W + 4, 255, CELL_W - 8);
#ifdef _WIN32
    SelectObject(dc, old_font);
    SelectObject(dc, old_bmp);
    DeleteObject(japanese_font);
    DeleteObject(korean_font);
    DeleteObject(unicode_font);
    DeleteObject(font);
    DeleteObject(bmp);
    DeleteDC(dc);
#endif
    make_game_font();
    made = 1;
    return 1;
}
static int make_atlas(ID3D11Device *dev) {
    if (!make_coverage()) return 0;
    D3D11_TEXTURE2D_DESC td = {ATLAS_W, TEX_H, 1, 1, DXGI_FORMAT_R8_UNORM, {1, 0}, D3D11_USAGE_IMMUTABLE, D3D11_BIND_SHADER_RESOURCE, 0, 0};
    D3D11_SUBRESOURCE_DATA sd = {coverage, ATLAS_W, 0};
    ID3D11Texture2D *tex;
    if (FAILED(ID3D11Device_CreateTexture2D(dev, &td, &sd, &tex))) return 0;
    HRESULT hr = ID3D11Device_CreateShaderResourceView(dev, (ID3D11Resource *)tex, NULL, &atlas);
    ID3D11Texture2D_Release(tex);
    return SUCCEEDED(hr);
}

static int init(ID3D11Device *dev) {
    ID3DBlob *v = compile("vs", "vs_5_0"), *p = compile("ps", "ps_5_0"), *ip = compile("ips", "ps_5_0");
    if (!v || !p) return 0;
    if (ip) {
        ID3D11Device_CreatePixelShader(dev, ID3D10Blob_GetBufferPointer(ip), ID3D10Blob_GetBufferSize(ip), NULL, &ips);
        ID3D10Blob_Release(ip);
    }
    ID3D11Device_CreateVertexShader(dev, ID3D10Blob_GetBufferPointer(v), ID3D10Blob_GetBufferSize(v), NULL, &vs);
    ID3D11Device_CreatePixelShader(dev, ID3D10Blob_GetBufferPointer(p), ID3D10Blob_GetBufferSize(p), NULL, &ps);
    D3D11_INPUT_ELEMENT_DESC el[3] = {
        {"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 8, D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"COLOR", 0, DXGI_FORMAT_R8G8B8A8_UNORM, 0, 16, D3D11_INPUT_PER_VERTEX_DATA, 0},
    };
    ID3D11Device_CreateInputLayout(dev, el, 3, ID3D10Blob_GetBufferPointer(v), ID3D10Blob_GetBufferSize(v), &layout);
    ID3D10Blob_Release(v);
    ID3D10Blob_Release(p);
    D3D11_BUFFER_DESC vb = {sizeof verts, D3D11_USAGE_DYNAMIC, D3D11_BIND_VERTEX_BUFFER, D3D11_CPU_ACCESS_WRITE, 0, 0};
    D3D11_BUFFER_DESC cb = {16, D3D11_USAGE_DYNAMIC, D3D11_BIND_CONSTANT_BUFFER, D3D11_CPU_ACCESS_WRITE, 0, 0};
    ID3D11Device_CreateBuffer(dev, &vb, NULL, &vbuf);
    ID3D11Device_CreateBuffer(dev, &cb, NULL, &cbuf);
    D3D11_SAMPLER_DESC sd = {D3D11_FILTER_MIN_MAG_MIP_LINEAR, D3D11_TEXTURE_ADDRESS_CLAMP, D3D11_TEXTURE_ADDRESS_CLAMP,
                             D3D11_TEXTURE_ADDRESS_CLAMP, 0, 1, D3D11_COMPARISON_NEVER, {0}, 0, 0};
    ID3D11Device_CreateSamplerState(dev, &sd, &sampler);
    D3D11_BLEND_DESC bd;
    memset(&bd, 0, sizeof bd);
    bd.RenderTarget[0] = (D3D11_RENDER_TARGET_BLEND_DESC){TRUE, D3D11_BLEND_SRC_ALPHA, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD,
                                                          D3D11_BLEND_ONE, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD, 15};
    ID3D11Device_CreateBlendState(dev, &bd, &blend);
    D3D11_RASTERIZER_DESC rd = {D3D11_FILL_SOLID, D3D11_CULL_NONE, FALSE, 0, 0, 0, TRUE, FALSE, FALSE, FALSE};
    ID3D11Device_CreateRasterizerState(dev, &rd, &raster);
    return vs && ps && layout && vbuf && cbuf && sampler && blend && raster && make_atlas(dev);
}

/* ---- the game's look, for the settings menu (2026-12-22) ------------------------------------------------------------
 * The letters and the icons are the game's own, out of the player's own files (dump/menu_skin.bin, which tools/menu_skin.py
 * makes at the end of the game's setup; nothing of them is in this project): Rodin NTLG Pro UB for names and titles, EB for
 * values, and the firmware's rounded face for the help line, as the game's menus have them. Drawn into the atlas under the
 * monospaced cells, each letter with its own width. Without that file: the firmware's NewRodin (dump/fonts), then the
 * monospaced letters, and no icons. The shapes: discs of three sizes, whose quarters round a corner at any size. One
 * channel, so both renderers draw them as they draw everything here. */
#ifdef __clang__
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Weverything"
#endif
#define STB_TRUETYPE_IMPLEMENTATION
#define STBTT_STATIC
#define STBTT_assert(x) ((void)(x))   /* (a font it does not follow: a letter missing, not the game stopped) */
#include <assert.h>
#include "../third_party/stb/stb_truetype.h"
#ifdef __clang__
#pragma clang diagnostic pop
#endif
#define GAME_EM 44            /* the letters' size in the atlas */
#define GAME_FIRST 32
#define GAME_CHARS (0x180 - GAME_FIRST)   /* (Latin with its accents; anything else: the cell's glyph, two columns for CJK) */
typedef struct { short x, y, w, h, ox, oy; float adv; } GameGlyph;
static GameGlyph game_glyph[3][GAME_CHARS];   /* (UB, EB, the help line's) */
static int game_face_ready[3], game_font_on, game_shadow = 1;
static struct { int x, y, r; } discs[3] = {{0, 0, 8}, {0, 0, 18}, {0, 0, 40}};
static const char *const ICON_NAMES[OVL_ICONS] = {"display", "controllers", "online", "game", "lobby", "mods", "experimental", "theme", "loud",
                                                    "music", "effects", "voices", "eq", "quiet", "loud", "gear", "pad_pro", "pad_gc", "pad_joy"};
static struct { int x, y, w, h; } icons[OVL_ICONS], shapes[128];
static int nshapes;

static unsigned char *read_whole(const char *path, long *size) {
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    unsigned char *b = n > 64 && n < 128 << 20 ? malloc((size_t)n) : NULL;
    if (b && fread(b, 1, (size_t)n, f) != (size_t)n) { free(b); b = NULL; }
    fclose(f);
    *size = n;
    return b;
}
static unsigned char *firmware_font(const char *path) {
    long n = 0;
    unsigned char *b = read_whole(path, &n);
    if (!b) return NULL;
    static const unsigned char head[4] = {0x7F, 0x9A, 0x02, 0x18};   /* (what the first word decodes to: the key from it) */
    unsigned char key[4];
    for (int i = 0; i < 4; i++) key[i] = b[i] ^ head[i];
    for (long i = 8; i < n; i++) b[i - 8] = b[i] ^ key[i & 3];
    if (b[0] || b[1] != 1 || b[2] || b[3]) { free(b); return NULL; }
    return b;
}
static int pack_x, pack_y, pack_row;   /* (the atlas's free place, filled a row at a time) */
static int pack(int w, int h, int *x, int *y) {
    if (w + 4 > ATLAS_W) return 0;
    if (pack_x + w + 2 > ATLAS_W) { pack_x = 2; pack_y += pack_row + 2; pack_row = 0; }
    if (pack_y + h + 2 > TEX_H) return 0;
    *x = pack_x; *y = pack_y;
    pack_x += w + 2;
    if (h > pack_row) pack_row = h;
    return 1;
}
/* A fighter's shape into the atlas, its edge made soft over a few pixels: one close by is drawn many times its size, and a
 * hard edge would show its steps. */
#define SOFT 3
static void soft_shape(const unsigned char *src, int w, int h, unsigned char *dst) {
    static const int K[2 * SOFT + 1] = {0, 4, 16, 24, 16, 4, 0};   /* (of 64) */
    int ow = w + 2 * SOFT, oh = h + 2 * SOFT;
    unsigned char *row = malloc((size_t)ow * (size_t)h);
    if (!row) return;
    for (int y = 0; y < h; y++)
        for (int x = 0; x < ow; x++) {
            int sum = 32;
            for (int k = 0; k <= 2 * SOFT; k++) { int at = x - k; if (at >= 0 && at < w) sum += K[k] * src[y * w + at]; }
            row[y * ow + x] = (unsigned char)(sum >> 6);
        }
    for (int y = 0; y < oh; y++)
        for (int x = 0; x < ow; x++) {
            int sum = 32;
            for (int k = 0; k <= 2 * SOFT; k++) { int at = y - k; if (at >= 0 && at < h) sum += K[k] * row[at * ow + x]; }
            dst[y * ATLAS_W + x] = (unsigned char)(sum >> 6);
        }
    free(row);
}
static void make_face(int face, const unsigned char *data) {
    stbtt_fontinfo font;
    int at = data ? stbtt_GetFontOffsetForIndex(data, 0) : -1;
    if (at < 0 || !stbtt_InitFont(&font, data, at)) return;
    float scale = stbtt_ScaleForMappingEmToPixels(&font, GAME_EM);
    int found = 0;
    for (int k = 0; k < GAME_CHARS; k++) {
        GameGlyph *g = &game_glyph[face][k];
        int id = stbtt_FindGlyphIndex(&font, GAME_FIRST + k), adv, lsb, x0, y0, x1, y1, x, y;
        if (!id) continue;   /* (adv 0: the cell's glyph instead) */
        stbtt_GetGlyphHMetrics(&font, id, &adv, &lsb);
        stbtt_GetGlyphBitmapBox(&font, id, scale, scale, &x0, &y0, &x1, &y1);
        int w = x1 - x0, h = y1 - y0;
        if (w > 0 && h > 0) {
            if (w > 4 * GAME_EM || h > 4 * GAME_EM || !pack(w, h, &x, &y)) continue;
            stbtt_MakeGlyphBitmap(&font, coverage + y * ATLAS_W + x, w, h, ATLAS_W, scale, scale, id);
            g->x = (short)x; g->y = (short)y; g->w = (short)w; g->h = (short)h; g->ox = (short)x0; g->oy = (short)y0;
            found++;
        }
        g->adv = (float)adv * scale;
    }
    game_face_ready[face] = found > 50;
}

static void make_game_font(void) {
    int x = 2, y = ATLAS_H + 2, row = 0;
    for (int k = 0; k < 3; k++) {
        int r = discs[k].r, d = 2 * r;
        if (x + d + 2 > ATLAS_W) { x = 2; y += row + 2; row = 0; }
        discs[k].x = x; discs[k].y = y;
        for (int j = 0; j < d; j++)
            for (int i = 0; i < d; i++) {
                float dx = (float)i + 0.5f - (float)r, dy = (float)j + 0.5f - (float)r, a = (float)r - sqrtf(dx * dx + dy * dy) + 0.5f;
                coverage[(y + j) * ATLAS_W + x + i] = (unsigned char)(a <= 0 ? 0 : a >= 1 ? 255 : a * 255);
            }
        x += d + 2;
        if (d > row) row = d;
    }
    pack_x = 2; pack_y = y + row + 2; pack_row = 0;
    long size = 0;
    int nicons = 0;
    unsigned char *skin = read_whole("dump/menu_skin.bin", &size);
    if (skin && !memcmp(skin, "OSSKIN1", 8)) {
        unsigned n;
        memcpy(&n, skin + 8, 4);
        for (unsigned i = 0; i < n && i < 256 && 12 + 44 * (long)(i + 1) <= size; i++) {
            const unsigned char *e = skin + 12 + 44 * i;
            unsigned v[5];   /* (kind, width, height, at, size) */
            memcpy(v, e + 24, sizeof v);
            if (e[23] || (unsigned long long)v[3] + v[4] > (unsigned long long)size) continue;
            const char *name = (const char *)e;
            if (v[0] == 0 && v[4] > 1024) make_face(!strcmp(name, "ub") ? 0 : 1, skin + v[3]);
            int px, py;
            if (v[0] == 1)
                for (int k = 0; k < OVL_ICONS; k++)
                    if (!strcmp(name, ICON_NAMES[k]) && v[1] && v[1] < 512 && v[2] && v[2] < 512 && v[1] * v[2] == v[4] && pack((int)v[1], (int)v[2], &px, &py)) {
                        for (unsigned r = 0; r < v[2]; r++) memcpy(coverage + (py + (int)r) * ATLAS_W + px, skin + v[3] + r * v[1], v[1]);
                        icons[k].x = px; icons[k].y = py; icons[k].w = (int)v[1]; icons[k].h = (int)v[2];
                        nicons++;
                    }
            if (v[0] == 2 && nshapes < (int)(sizeof shapes / sizeof *shapes) && v[1] && v[1] < 1024 && v[2] && v[2] < 1024 && v[1] * v[2] == v[4]
                && pack((int)v[1] + 2 * SOFT, (int)v[2] + 2 * SOFT, &px, &py)) {
                soft_shape(skin + v[3], (int)v[1], (int)v[2], coverage + py * ATLAS_W + px);
                shapes[nshapes].x = px; shapes[nshapes].y = py; shapes[nshapes].w = (int)v[1] + 2 * SOFT; shapes[nshapes++].h = (int)v[2] + 2 * SOFT;
            }
        }
    }
    free(skin);
    const char *from = game_face_ready[0] && game_face_ready[1] ? "the game's own (dump/menu_skin.bin)" : "the firmware's";
    if (!game_face_ready[0] || !game_face_ready[1]) {
        unsigned char *f = firmware_font("dump/fonts/nintendoP_NewRodin-EB_003.bfttf");
        for (int k = 0; k < 2; k++)
            if (!game_face_ready[k]) make_face(k, f);
        free(f);
    }
    unsigned char *f = firmware_font("dump/fonts/nintendo_udsg-r_std_003.bfttf");
    make_face(2, f);
    free(f);
    fprintf(stderr, "[overlay] the menu's letters: %s, %d icons, %d fighters' shapes (atlas used to row %d of %d)\n",
            game_face_ready[0] ? from : "the monospaced ones (no dump/menu_skin.bin, no firmware fonts)", nicons, nshapes, pack_y + pack_row, TEX_H);
}

/* ---- drawing ------------------------------------------------------------------------- */
static void quad(float x, float y, float w, float h, int cell, unsigned color) {
    if (nverts + 6 > MAX_QUADS * 6) return;
    float u0 = (float)(cell % COLS * CELL_W) / ATLAS_W, v0 = (float)(cell / COLS * CELL_H) / TEX_H;
    float u1 = u0 + (float)(CELL_W * ui_font_span(cell)) / ATLAS_W, v1 = v0 + (float)CELL_H / TEX_H;
    if (cell == 127 - 32) { u0 = u1 = u0 + 0.5f * CELL_W / ATLAS_W; v0 = v1 = v0 + 0.5f * CELL_H / TEX_H; }   /* solid: its middle */
    else { u0 += 0.5f / ATLAS_W; u1 -= 0.5f / ATLAS_W; v0 += 0.5f / TEX_H; v1 -= 0.5f / TEX_H; }   /* a letter: half a texel in, so the linear filter never reads the next cell (a 'g' above a 'w', ...) */
    Vertex a = {x, y, u0, v0, color}, b = {x + w, y, u1, v0, color}, c = {x, y + h, u0, v1, color}, d = {x + w, y + h, u1, v1, color};
    Vertex *o = &verts[nverts];
    o[0] = a; o[1] = b; o[2] = c; o[3] = c; o[4] = b; o[5] = d;
    nverts += 6;
}
static void rect(float x, float y, float w, float h, unsigned color) { quad(x, y, w, h, 127 - 32, color); }

/* ovl_image's picture and its parts asked for this frame (reset with the quads): one picture a frame; its parts under the
 * quads (v[0 .. under)) and over them (v[OVL_IMAGE_PARTS * 6 - over * 6 ..), kept apart until overlay_image */
static struct { int n, under; const unsigned char *rgba; unsigned w, h, version; Vertex v[OVL_IMAGE_PARTS * 6], o[OVL_IMAGE_PARTS * 6]; } img;
void ovl_image_tint(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh, float x,
                    float y, float dw, float dh, unsigned color, int over) {
    if (!rgba || !w || !h || dw <= 0 || dh <= 0 || sw <= 0 || sh <= 0 || img.n == OVL_IMAGE_PARTS || !(color >> 24)) return;
    if (img.n && (rgba != img.rgba || version != img.version)) return;   /* (another picture: not this frame) */
    img.rgba = rgba; img.w = w; img.h = h; img.version = version;
    float u0 = sx / (float)w, v0 = sy / (float)h, u1 = (sx + sw) / (float)w, v1 = (sy + sh) / (float)h;
    Vertex a = {x, y, u0, v0, color}, b = {x + dw, y, u1, v0, color}, c = {x, y + dh, u0, v1, color}, d = {x + dw, y + dh, u1, v1, color};
    Vertex *o = over ? &img.o[(img.n - img.under) * 6] : &img.v[img.under++ * 6];
    img.n++;
    o[0] = a; o[1] = b; o[2] = c; o[3] = c; o[4] = b; o[5] = d;
}
void ovl_image(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh, float x, float y,
               float dw, float dh) {
    ovl_image_tint(rgba, w, h, version, sx, sy, sw, sh, x, y, dw, dh, 0xFFFFFFFFu, 0);
}
/* (the parts in drawing order: under, then over) */
static unsigned image_parts(Vertex *v) {
    memcpy(v, img.v, (size_t)img.under * 6 * sizeof *img.v);
    memcpy(v + img.under * 6, img.o, (size_t)(img.n - img.under) * 6 * sizeof *img.o);
    return (unsigned)img.n * 6;
}
unsigned overlay_image(OverlayVertex v[OVL_IMAGE_PARTS * 6], unsigned *under, const unsigned char **rgba, unsigned *w, unsigned *h,
                       unsigned *version) {
    if (!img.n) return 0;
    *rgba = img.rgba; *w = img.w; *h = img.h; *version = img.version;
    *under = (unsigned)img.under * 6;
    return image_parts((Vertex *)v);
}

#define RGBA OVL_RGBA

/* Text at (x, y), letters size high, one line per '\n'; returns the y below it. */
static float text_sized(float x, float y, float size, unsigned color, const char *s) {
    float cx = x, w = size / 2, shadow = size >= 32 ? 2.0f : 1.0f;
    while (*s) {
        unsigned c = ui_utf8_next(&s);
        if (c == '\n') { cx = x; y += size; continue; }
        int columns = ui_columns(c), cell = ui_font_cell(c);
        if (c > 32 && columns) {
            quad(cx + shadow, y + shadow, w * columns, size, cell, RGBA(0, 0, 0, 200));
            quad(cx, y, w * columns, size, cell, color);
        }
        cx += w * columns;
    }
    return y + size;
}

/* the part (x, y, w x h) of the atlas, in texels, over (dx, dy, dw x dh): its colour from c0 at the left to c1 at the right */
static void part(float dx, float dy, float dw, float dh, float x, float y, float w, float h, unsigned c0, unsigned c1) {
    if (nverts + 6 > MAX_QUADS * 6 || dw <= 0 || dh <= 0) return;
    float u0 = x / ATLAS_W, v0 = y / TEX_H, u1 = (x + w) / ATLAS_W, v1 = (y + h) / TEX_H;
    Vertex a = {dx, dy, u0, v0, c0}, b = {dx + dw, dy, u1, v0, c1}, c = {dx, dy + dh, u0, v1, c0}, d = {dx + dw, dy + dh, u1, v1, c1};
    Vertex *o = &verts[nverts];
    o[0] = a; o[1] = b; o[2] = c; o[3] = c; o[4] = b; o[5] = d;
    nverts += 6;
}
static unsigned mix(unsigned a, unsigned b, float t) {
    unsigned r = 0;
    for (int k = 0; k < 32; k += 8) {
        float p = (float)(a >> k & 255), q = (float)(b >> k & 255);
        r |= (unsigned)(p + (q - p) * t + 0.5f) << k;
    }
    return r;
}

/* A line in the game's letters: size is the line's height, as text_sized's; the letters 0.8 of it. draw 0: its width only. */
#define GAME_SCALE(size) ((size) * 0.80f / GAME_EM)
/* the face asked for (ovl_game_font: 1 UB, 2 EB, 3 the help line's), another when that one is not there; -1: none is */
static int game_font_ready_(void) {
    int f = game_font_on - 1;
    if (f < 0) return -1;
    if (f < 3 && game_face_ready[f]) return f;
    return game_face_ready[1] ? 1 : game_face_ready[0] ? 0 : -1;
}
static float game_line(float x, float y, float size, unsigned color, const char *s, float *bottom, int draw) {
    float cx = x, k = GAME_SCALE(size), widest = 0, off = size >= 32 ? 2.0f : 1.0f;
    unsigned luma = (color & 255) * 3 + (color >> 8 & 255) * 6 + (color >> 16 & 255);
    const GameGlyph *face = game_glyph[game_font_ready_()];
    int shadow = game_shadow && luma > 1500;   /* (light letters only: dark ones stand on light panels) */
    unsigned black = RGBA(0, 0, 0, (color >> 24) * 150 / 255);
    while (*s) {
        unsigned c = ui_utf8_next(&s);
        if (c == '\n') { if (cx - x > widest) widest = cx - x; cx = x; y += size; continue; }
        const GameGlyph *g = c >= GAME_FIRST && c < GAME_FIRST + GAME_CHARS ? &face[c - GAME_FIRST] : NULL;
        if (g && g->adv > 0) {
            if (draw && g->w) {
                float gx = cx + (float)g->ox * k, gy = y + size * 0.80f + (float)g->oy * k, gw = (float)g->w * k, gh = (float)g->h * k;
                if (shadow) part(gx + off, gy + off, gw, gh, g->x, g->y, g->w, g->h, black, black);
                part(gx, gy, gw, gh, g->x, g->y, g->w, g->h, color, color);
            }
            cx += g->adv * k;
            continue;
        }
        int columns = ui_columns(c);
        if (draw && c > 32 && columns) quad(cx, y, size / 2 * (float)columns, size, ui_font_cell(c), color);
        cx += size / 2 * (float)columns;
    }
    if (bottom) *bottom = y + size;
    return cx - x > widest ? cx - x : widest;
}
void ovl_game_font(int on) { game_font_on = on; }
void ovl_letter_shadow(int on) { game_shadow = on; }
int ovl_icon(int icon, float x, float y, float w, float h, unsigned color) {
    if (icon < 0 || icon >= OVL_ICONS || !icons[icon].w) return 0;
    float iw = (float)icons[icon].w, ih = (float)icons[icon].h, k = w / iw < h / ih ? w / iw : h / ih;
    part(x + (w - iw * k) / 2, y + (h - ih * k) / 2, iw * k, ih * k, (float)icons[icon].x, (float)icons[icon].y, iw, ih, color, color);
    return 1;
}
int ovl_shapes(int i, int *w, int *h) {
    if (i >= 0 && i < nshapes) { *w = shapes[i].w; *h = shapes[i].h; }
    return nshapes;
}
void ovl_shape(int i, float x, float y, float w, float h, unsigned top, unsigned bottom, float solid) {
    int level = (int)(solid * 64 + 0.5f);
    if (i < 0 || i >= nshapes || level < 1) return;
    float sy = (float)shapes[i].y, sh = (float)shapes[i].h;
    unsigned first = nverts;
    part(x, h < 0 ? y + h : y, w, h < 0 ? -h : h, (float)shapes[i].x, h < 0 ? sy + sh : sy, (float)shapes[i].w, h < 0 ? -sh : sh, top, top);
    if (nverts == first) return;
    verts[first + 2].color = verts[first + 3].color = verts[first + 5].color = bottom;
    for (unsigned k = first; level < 64 && k < nverts; k++) verts[k].u += 2 * (float)level;
}
float ovl_text_w(float size, const char *s) {
    if (game_font_ready_() >= 0) return game_line(0, 0, size, 0, s, NULL, 0);
    return (float)ui_text_columns(s) * size / 2;
}
void ovl_quad_grad(const float p[8], unsigned c0, unsigned c1) {
    unsigned first = nverts;
    ovl_quad(p, c0);
    if (nverts == first) return;
    verts[first + 1].color = verts[first + 4].color = verts[first + 5].color = c1;   /* (its right corners) */
}
void ovl_fade(float x, float y, float w, float h, unsigned top, unsigned bottom) {
    const float p[8] = {x, y, x + w, y, x + w, y + h, x, y + h};
    unsigned first = nverts;
    ovl_quad(p, top);
    if (nverts != first) verts[first + 2].color = verts[first + 3].color = verts[first + 5].color = bottom;   /* (its lower corners) */
}
static int disc_for(float r) { return r <= 9 ? 0 : r <= 22 ? 1 : 2; }
void ovl_dot(float cx, float cy, float r, unsigned color) {
    int k = disc_for(r);
    float d = 2 * (float)discs[k].r;
    part(cx - r, cy - r, 2 * r, 2 * r, (float)discs[k].x, (float)discs[k].y, d, d, color, color);
}
void ovl_round(float x, float y, float w, float h, float r, unsigned c0, unsigned c1) {
    if (w <= 0 || h <= 0) return;
    if (r > h / 2) r = h / 2;
    if (r > w / 2) r = w / 2;
    int k = disc_for(r);
    float dr = (float)discs[k].r, dx = (float)discs[k].x, dy = (float)discs[k].y;
    unsigned a = mix(c0, c1, r / w), b = mix(c0, c1, 1 - r / w);
    part(x, y, r, r, dx, dy, dr, dr, c0, a);
    part(x, y + h - r, r, r, dx, dy + dr, dr, dr, c0, a);
    part(x + w - r, y, r, r, dx + dr, dy, dr, dr, b, c1);
    part(x + w - r, y + h - r, r, r, dx + dr, dy + dr, dr, dr, b, c1);
    const float l[8] = {x, y + r, x + r, y + r, x + r, y + h - r, x, y + h - r}, m[8] = {x + r, y, x + w - r, y, x + w - r, y + h, x + r, y + h},
                q[8] = {x + w - r, y + r, x + w, y + r, x + w, y + h - r, x + w - r, y + h - r};
    if (h > 2 * r) { ovl_quad_grad(l, c0, a); ovl_quad_grad(q, b, c1); }
    if (w > 2 * r) ovl_quad_grad(m, a, b);
}

static float text(float x, float y, unsigned color, const char *s) { return text_sized(x, y, TEXT_H, color, s); }

void ovl_rect(float x, float y, float w, float h, unsigned color) { rect(x, y, w, h, color); }
void ovl_quad(const float p[8], unsigned color) {
    if (nverts + 6 > MAX_QUADS * 6) return;
    float u = (float)((127 - 32) % COLS * CELL_W + CELL_W / 2) / ATLAS_W, v = (float)((127 - 32) / COLS * CELL_H + CELL_H / 2) / TEX_H;
    Vertex a = {p[0], p[1], u, v, color}, b = {p[2], p[3], u, v, color}, c = {p[4], p[5], u, v, color}, d = {p[6], p[7], u, v, color};
    Vertex *o = &verts[nverts];
    o[0] = a; o[1] = b; o[2] = d; o[3] = d; o[4] = b; o[5] = c;
    nverts += 6;
}
/* ovl_quad plus a one-pixel feather outside every slanted edge (colour fading to alpha 0): smooth slants. p: TL, TR, BR, BL. */
void ovl_quad_soft(const float p[8], unsigned color) {
    ovl_quad(p, color);
    float u = (float)((127 - 32) % COLS * CELL_W + CELL_W / 2) / ATLAS_W, v = (float)((127 - 32) / COLS * CELL_H + CELL_H / 2) / TEX_H;
    unsigned clear = color & 0x00FFFFFFu;
    for (int i = 0; i < 4; i++) {
        float x0 = p[i * 2], y0 = p[i * 2 + 1], x1 = p[(i + 1) % 4 * 2], y1 = p[(i + 1) % 4 * 2 + 1];
        float dx = x1 - x0, dy = y1 - y0, len = sqrtf(dx * dx + dy * dy);
        if (len < 1e-3f || fabsf(dx) < 1e-3f || fabsf(dy) < 1e-3f) continue;
        float nx = dy / len, ny = -dx / len; /* (outward for the clockwise order on screen) */
        if (nverts + 6 > MAX_QUADS * 6) return;
        Vertex a = {x0, y0, u, v, color}, b = {x1, y1, u, v, color}, c = {x1 + nx, y1 + ny, u, v, clear}, d = {x0 + nx, y0 + ny, u, v, clear};
        Vertex *o = &verts[nverts];
        o[0] = a; o[1] = b; o[2] = d; o[3] = d; o[4] = b; o[5] = c;
        nverts += 6;
    }
}
float ovl_text(float x, float y, float size, unsigned color, const char *s) {
    if (game_font_ready_() >= 0) {
        float bottom = y + size;
        game_line(x, y, size, color, s, &bottom, 1);
        return bottom;
    }
    return text_sized(x, y, size, color, s);
}

static int lines_of(const char *s, int *widest) {
    int n = 1, w = 0, cur = 0;
    for (; *s; s++) { if (*s == '\n') { n++; cur = 0; } else if (++cur > w) w = cur; }
    *widest = w;
    return n;
}

/* A message in the middle of the picture (the start-up shader preparation): text and a bar. */
static char message[160];
static float message_progress = -1;
void overlay_message(const char *text, float progress) {
    if (!text || !*text) { message[0] = 0; message_progress = -1; return; }
    snprintf(message, sizeof message, "%s", text);
    message_progress = progress;
}

static void message_draw(float w, float h) {
    if (!message[0]) return;
    int widest = 0, lines = lines_of(message, &widest);
    float size = 30, tw = widest * size / 2;
    float bw = tw + 64;
    if (bw < 520) bw = 520;
    if (bw > w - 40) bw = w - 40;
    float bh = 20 + lines * size + (message_progress >= 0 ? 34 : 0);
    float x = (w - bw) / 2, y = (h - bh) / 2;
    rect(x, y, bw, bh, RGBA(0, 0, 0, 210));
    rect(x, y, bw, 2, RGBA(120, 200, 255, 255));
    float ty = text_sized(x + 24, y + 20, size, RGBA(240, 240, 240, 255), message);
    if (message_progress >= 0) {
        float p = message_progress < 0 ? 0 : message_progress > 1 ? 1 : message_progress;
        float bx = x + 24, by = ty + 8, bw2 = bw - 48, bh2 = 16;
        rect(bx, by, bw2, bh2, RGBA(40, 40, 40, 255));
        rect(bx, by, bw2 * p, bh2, RGBA(90, 200, 120, 255));
    }
}

/* ---- the frame ---------------------------------------------------------------------- */
static void hud(const char *detail, float w, float h);
int game_fight_on(void);   /* (hle_fight_test.c) */

/* The other players' ping in a room, top right, outside fights (on the character select, the stage vote, the
 * results): a dot coloured by the connection's quality and the round trip. After saad-script's
 * ssbu-online-deluxe (its idea; nothing taken from its code). Returns 1 when something is to be drawn. */
static NetPeerQ badge_peers[4];
static int badge_n;
static int badge_wanted(void) {
    static u64 next;
    if (!display_net_ping()) return 0;   /* (SSBU_NET_PING=0, display.ini net_ping = 0: no ping on screen) */
    u64 t = GetTickCount64();
    if (t >= next) {   /* (twice a second) */
        int was = badge_n;
        next = t + 500;
        badge_n = net_peer_quality(badge_peers, 4);
        if (badge_n && !was)
            fprintf(stderr, "[net] ping badge: %d player%s (%s: %d ms%s, quality %d)\n", badge_n, badge_n == 1 ? "" : "s", badge_peers[0].name,
                    badge_peers[0].rtt_ms, badge_peers[0].relayed ? ", relayed" : "", badge_peers[0].quality);
    }
    return badge_n > 0 && !game_fight_on();
}
static float text_sized(float x, float y, float size, unsigned color, const char *s);
static void badge(float w) {
    static const unsigned dot[3] = {OVL_RGBA(90, 220, 110, 255), OVL_RGBA(250, 210, 70, 255), OVL_RGBA(240, 80, 70, 255)};
    float size = 18, row = size + 6, bw = 300, x = w - bw - 12, y = 12;
    rect(x - 8, y - 6, bw + 8, row * badge_n + 6, OVL_RGBA(0, 0, 0, 150));
    for (int i = 0; i < badge_n; i++) {
        const NetPeerQ *p = &badge_peers[i];
        char line[96];
        if (p->rtt_ms >= 0) snprintf(line, sizeof line, "%.24s  %d ms", p->name, p->rtt_ms);
        else snprintf(line, sizeof line, "%.24s  relayed", p->name);
        int q = p->quality < 0 ? 0 : p->quality > 2 ? 2 : p->quality;
        rect(x, y + row * i + 4, size - 6, size - 6, dot[q]);
        text_sized(x + size + 2, y + row * i, size, OVL_RGBA(235, 235, 235, 255), line);
    }
}
/* The ping in an online rollback fight (net_ping.h has the rules; SSBU Arena's look): each other player's round trip and
 * the input delay in use, by a 2-player fight's stock icons or in a list at the top left. The numbers and their text are
 * taken twice a second (rb_net_ping_view); a frame only makes the quads from that text: nothing is formatted or
 * allocated per frame. Off (SSBU_NET_PING=0, display.ini net_ping = 0): nothing is asked or drawn. */
int rb_net_ping_view(NetPingView *v);   /* (hle_rb_core.c) */
static struct {
    int n, local, ms[NET_PING_PLAYERS], tlen[NET_PING_PLAYERS], dlen;
    char t[NET_PING_PLAYERS][8], delay[16];
} fp;
static int fight_ping_wanted(void) {
    static u64 next;
    if (!display_net_ping()) return 0;
    u64 t = GetTickCount64();
    if (t >= next) {   /* (twice a second) */
        static char said[16] = "-";
        NetPingView v;
        int was = fp.n;
        next = t + 500;
        fp.n = rb_net_ping_view(&v);
        if (fp.n) {
            fp.local = v.local;
            for (int i = 0; i < fp.n; i++) { fp.ms[i] = v.ms[i]; net_ping_text(fp.t[i], sizeof fp.t[i], v.ms[i]); fp.tlen[i] = (int)strlen(fp.t[i]); }
            net_ping_delay_text(fp.delay, sizeof fp.delay, v.delay, v.delay_how);
            fp.dlen = (int)strlen(fp.delay);
            if (!was || strcmp(said, fp.delay)) {   /* (a line as the fight's overlay starts, and when the delay changes) */
                char pings[96] = "";
                size_t k = 0;
                for (int i = 0; i < fp.n && k + 16 < sizeof pings; i++)
                    if (v.ms[i] != -2) k += (size_t)snprintf(pings + k, sizeof pings - k, "%sP%d %s", k ? ", " : "", i + 1, fp.t[i]);
                fprintf(stderr, "[net] ping overlay: in the fight: %d players, this game P%d; pings %s; input delay %s\n", fp.n, fp.local + 1,
                        pings[0] ? pings : "none", fp.delay[0] ? fp.delay : "not chosen yet");
                snprintf(said, sizeof said, "%s", fp.delay);
            }
        }
    }
    return fp.n > 0;
}
#define PING_DARK OVL_RGBA(15, 15, 15, 255)
#define PING_LIGHT OVL_RGBA(235, 235, 235, 255)
static const unsigned ping_colour[3] = {OVL_RGBA(77, 219, 89, 255), OVL_RGBA(250, 204, 46, 255), OVL_RGBA(242, 66, 56, 255)};
#define PING_UNLIT OVL_RGBA(107, 107, 115, 255)
#define PING_CAP 0.32f   /* (the atlas's capitals start this far down a letter's height, 0.54 of it high: measured on its glyphs) */
static void ping_glyphs(float x, float y, float size, unsigned color, const char *s) {   /* (text_sized without its shadow) */
    for (float w = size / 2; *s; s++, x += w)
        if (*s > 32 && *s < 127) quad(x, y, w, size, *s - 32, color);
}
/* bold, with a dark outline: two passes half a dot apart over dark copies around (SSBU Arena's ldn_ping_text) */
static void ping_text(float x, float y, float size, float o, unsigned color, const char *s) {
    for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 2; dx++)
            if (dx || dy) ping_glyphs(x + dx * o, y + dy * o, size, PING_DARK, s);
    ping_glyphs(x, y, size, color, s);
    ping_glyphs(x + o, y, size, color, s);
}
/* one item at (x, y), the top of its icon (7 dots high, as the capitals): four bars, the number, the delay */
static void ping_item(float x, float y, float h, int ms, const char *t, int tlen, const char *df) {
    float dot = net_ping_dot(h), gap = dot / 2 > 1 ? dot / 2 : 1, o = gap, h7 = 7 * dot, size = net_ping_size(h);
    int level = net_ping_level(ms), lit = net_ping_bars(ms);
    for (int i = 0; i < 4; i++) {
        float bx = x + i * (dot + gap), bh = h7 * (i + 1) / 4;
        rect(bx - o, y + h7 - bh - o, dot + 2 * o, bh + 2 * o, PING_DARK);
    }
    for (int i = 0; i < 4; i++) {
        float bx = x + i * (dot + gap), bh = h7 * (i + 1) / 4;
        rect(bx, y + h7 - bh, dot, bh, i < lit ? ping_colour[level] : PING_UNLIT);
    }
    float tx = x + 4 * dot + 3 * gap + 2 * dot, ty = y - PING_CAP * size;
    ping_text(tx, ty, size, o, ping_colour[level], t);
    if (df[0]) ping_text(tx + tlen * size / 2 + 3 * dot, ty, size, o, PING_LIGHT, df);
}
static void fight_ping(float w, float h) {
    float dot = net_ping_dot(h), size = net_ping_size(h);
    if (fp.n == 2) {   /* left of the other player's stock icons */
        int i = 1 - fp.local;
        float right, bottom;
        net_ping_anchor(w, h, i, &right, &bottom);
        ping_item(right - net_ping_width(h, fp.tlen[i], fp.dlen), bottom - 7 * dot, h, fp.ms[i], fp.t[i], fp.tlen[i], fp.delay);
        return;
    }
    /* 3 or more players: one row at the top's middle ("P2 <bars> 48   P3 <bars> 60   2f auto"; the frame-rate overlay
     * has the top left, the timer the top right) */
    float o = dot / 2 > 1 ? dot / 2 : 1, cw = size / 2, label = 3 * cw, sep = 4 * cw, total = 0;
    for (int i = 0; i < fp.n; i++) if (fp.ms[i] != -2) total += (total > 0 ? sep : 0) + label + net_ping_width(h, fp.tlen[i], 0);
    if (fp.dlen) total += sep + fp.dlen * cw;
    float x = (w - total) / 2, y = h / 60 + PING_CAP * size;
    int first = 1;
    for (int i = 0; i < fp.n; i++) {
        if (fp.ms[i] == -2) continue;
        char p[4] = {'P', (char)('1' + i), 0, 0};
        if (!first) x += sep;
        first = 0;
        ping_text(x, y - PING_CAP * size, size, o, PING_LIGHT, p);
        ping_item(x + label, y, h, fp.ms[i], fp.t[i], fp.tlen[i], "");
        x += label + net_ping_width(h, fp.tlen[i], 0);
    }
    if (fp.dlen) ping_text(x + sep, y - PING_CAP * size, size, o, PING_LIGHT, fp.delay);
}
static void draw(ID3D11Device *dev, ID3D11DeviceContext *ctx, ID3D11RenderTargetView *rtv, unsigned x0, unsigned y0, unsigned w, unsigned h);
static double history[HISTORY];   /* milliseconds per frame, newest at [head - 1] */
static unsigned head, filled;

void overlay_present(ID3D11Device *dev, ID3D11DeviceContext *ctx, ID3D11RenderTargetView *rtv, unsigned x0, unsigned y0, unsigned w,
                     unsigned h, int show, const char *detail) {
    static LARGE_INTEGER freq, last;
    LARGE_INTEGER now;
    if (!freq.QuadPart) QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&now);
    if (last.QuadPart) {
        history[head] = (double)(now.QuadPart - last.QuadPart) * 1000.0 / (double)freq.QuadPart;
        head = (head + 1) % HISTORY;
        if (filled < HISTORY) filled++;
    }
    last = now;
    int menu = menu_visible(), ping = !menu && badge_wanted(), fping = !menu && fight_ping_wanted(), msg = message[0] != 0;
    int tab = !menu && menu_tab_visible();   /* (the NEWS tab on the main menu: the badges stay) */
    if (!show && !menu && !tab && !ping && !fping && !msg) return;
    if (!state) state = init(dev) ? 1 : -1;
    if (state < 0) return;
    nverts = 0;
    img.n = img.under = 0;
    if (menu_shows_hud() || (show && !menu_blocks_input())) hud(detail, (float)w, (float)h);   /* (an open menu instead of the overlay) */
    if (ping) badge((float)w);
    if (fping) fight_ping((float)w, (float)h);
    if (menu || tab) menu_draw((float)w, (float)h);
    if (msg) message_draw((float)w, (float)h);
    draw(dev, ctx, rtv, x0, y0, w, h);
}

/* For another renderer (the Vulkan one, runtime/gpu_vk.c): the same frame-time bookkeeping and the same
 * quads as overlay_present, handed over instead of drawn. Returns the number of vertices (triangle list,
 * in the picture's pixels: x, y, atlas u, v, colour 0xAABBGGRR), 0 when nothing is to be drawn. */
unsigned overlay_quads(unsigned w, unsigned h, int show, const char *detail, const OverlayVertex **verts) {
    static LARGE_INTEGER freq, last;
    LARGE_INTEGER now;
    if (!freq.QuadPart) QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&now);
    if (last.QuadPart) {
        history[head] = (double)(now.QuadPart - last.QuadPart) * 1000.0 / (double)freq.QuadPart;
        head = (head + 1) % HISTORY;
        if (filled < HISTORY) filled++;
    }
    last = now;
    int menu = menu_visible(), ping = !menu && badge_wanted(), fping = !menu && fight_ping_wanted(), msg = message[0] != 0;
    int tab = !menu && menu_tab_visible();   /* (the NEWS tab on the main menu: the badges stay) */
    *verts = (const OverlayVertex *)verts_out();
    img.n = img.under = 0;   /* (before the early return: the card is drawn without quads, so a closed one must not linger) */
    if (!show && !menu && !tab && !ping && !fping && !msg) return 0;
    nverts = 0;
    if (menu_shows_hud() || (show && !menu_blocks_input())) hud(detail, (float)w, (float)h);
    if (ping) badge((float)w);
    if (fping) fight_ping((float)w, (float)h);
    if (menu || tab) menu_draw((float)w, (float)h);
    if (msg) message_draw((float)w, (float)h);
    return nverts;
}

/* The glyph atlas's coverage (one byte a texel, w x h), or NULL if it cannot be made. */
const unsigned char *overlay_coverage(unsigned *w, unsigned *h) {
    *w = ATLAS_W;
    *h = TEX_H;
    return make_coverage() ? coverage : NULL;
}

#include "gpu_overlay_hud.h"   /* (its settings and layout) */

static void hud(const char *detail, float sw, float sh) {
    hud_load();
    const HudCfg *c = &hud_cfg;
    const float S = c->scale, size = TEXT_H * S;
    /* the last second: frames, slowest and fastest */
    double total = 0, worst = 0, best = 1e9;
    unsigned frames = 0;
    for (unsigned i = 0; i < filled && total < 1000.0; i++) {
        double ms = history[(head + HISTORY - 1 - i) % HISTORY];
        total += ms; frames++;
        if (ms > worst) worst = ms;
        if (ms < best) best = ms;
    }
    double fps = total > 0 ? frames * 1000.0 / total : 0, last_ms = filled ? history[(head + HISTORY - 1) % HISTORY] : 0;
    hud_lay(detail, sw, sh);
    const HudBox g = hud_graph_;
    const float x = hud_box_.x, y = hud_box_.y, pw = hud_box_.w, ph = hud_box_.h;
    if (c->back) rect(x, y, pw, ph, RGBA(0, 0, 0, 150));
    unsigned fps_color = fps >= 57 ? RGBA(120, 255, 120, 255) : fps >= 45 ? RGBA(255, 230, 90, 255) : RGBA(255, 100, 90, 255);
    char line[96];
    float tx = x + 8 * S, ty = y + 6 * S;
    if (c->minimal) snprintf(line, sizeof line, "%3.0f FPS", fps);
    else {
        int n = snprintf(line, sizeof line, "%5.1f FPS", fps);
        if (c->ms) snprintf(line + n, sizeof line - (size_t)n, "  %5.1f ms", last_ms);
    }
    text_sized(tx, ty, size, fps_color, line);
    ty += size;
    if (!c->minimal && c->range) {
        snprintf(line, sizeof line, "last second: %.1f-%.1f ms", frames ? best : 0, worst);
        text_sized(tx, ty, size, RGBA(230, 230, 230, 255), line);
        ty += size;
    }
    if (g.w > 0) {   /* the graph: a bar per frame, its height its time, 50 ms at most; lines at 60 and 30 frames a second */
        float gx = hud_graph_.x, gy = hud_graph_.y, bw = g.w / HISTORY, scale = g.h / 50.0f, thin = S > 1 ? S : 1;
        rect(gx, gy, g.w, g.h, RGBA(20, 20, 20, 160));
        for (unsigned i = 0; i < filled; i++) {
            double ms = history[(head + HISTORY - filled + i) % HISTORY];
            float bh = (float)(ms > 50 ? 50 : ms) * scale;
            unsigned col = ms <= 17.5 ? RGBA(90, 220, 90, 230) : ms <= 34 ? RGBA(240, 210, 60, 230) : RGBA(240, 70, 60, 240);
            rect(gx + g.w - bw * (float)(filled - i), gy + g.h - bh, bw, bh, col);
        }
        rect(gx, gy + g.h - 16.67f * scale, g.w, thin, RGBA(255, 255, 255, 140));
        rect(gx, gy + g.h - 33.33f * scale, g.w, thin, RGBA(255, 255, 255, 70));
        ty = gy + g.h + 6 * S;
    }
    if (hud_under[0]) text_sized(tx, ty, size, RGBA(210, 225, 255, 255), hud_under);
}

/* ovl_image's texture: made again when the picture's version changes; 0 when there is none. */
static int image_ready(ID3D11Device *dev) {
    if (!img.n || !ips) return 0;
    if (img_srv && img_made == img.version) return 1;
    if (img_srv) { ID3D11ShaderResourceView_Release(img_srv); img_srv = NULL; }
    D3D11_TEXTURE2D_DESC td = {img.w, img.h, 1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, {1, 0}, D3D11_USAGE_IMMUTABLE, D3D11_BIND_SHADER_RESOURCE, 0, 0};
    D3D11_SUBRESOURCE_DATA sd = {img.rgba, img.w * 4, 0};
    ID3D11Texture2D *tex;
    if (FAILED(ID3D11Device_CreateTexture2D(dev, &td, &sd, &tex))) return 0;
    HRESULT hr = ID3D11Device_CreateShaderResourceView(dev, (ID3D11Resource *)tex, NULL, &img_srv);
    ID3D11Texture2D_Release(tex);
    if (FAILED(hr)) { img_srv = NULL; return 0; }
    img_made = img.version;
    return 1;
}

/* ovl_image's parts under the quads, every queued quad, its parts over them: over the game's picture at (x0, y0), w x h. */
static void draw(ID3D11Device *dev, ID3D11DeviceContext *ctx, ID3D11RenderTargetView *rtv, unsigned x0, unsigned y0, unsigned w, unsigned h) {
    D3D11_MAPPED_SUBRESOURCE m;
    unsigned quads = nverts, pic = image_ready(dev) && nverts + img.n * 6 <= MAX_QUADS * 6 ? (unsigned)img.n * 6 : 0, under = pic ? (unsigned)img.under * 6 : 0;
    if (pic) nverts += image_parts(&verts[nverts]);
    if (FAILED(ID3D11DeviceContext_Map(ctx, (ID3D11Resource *)vbuf, 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) return;
    memcpy(m.pData, verts, nverts * sizeof *verts);
    ID3D11DeviceContext_Unmap(ctx, (ID3D11Resource *)vbuf, 0);
    if (SUCCEEDED(ID3D11DeviceContext_Map(ctx, (ID3D11Resource *)cbuf, 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) {
        float inv[4] = {1.0f / (float)w, 1.0f / (float)h, 0, 0};
        memcpy(m.pData, inv, sizeof inv);
        ID3D11DeviceContext_Unmap(ctx, (ID3D11Resource *)cbuf, 0);
    }
    UINT stride = sizeof(Vertex), offset = 0;
    D3D11_VIEWPORT vp = {(float)x0, (float)y0, (float)w, (float)h, 0, 1};
    ID3D11DeviceContext_OMSetRenderTargets(ctx, 1, &rtv, NULL);
    ID3D11DeviceContext_RSSetViewports(ctx, 1, &vp);
    ID3D11DeviceContext_RSSetState(ctx, raster);
    ID3D11DeviceContext_OMSetBlendState(ctx, blend, NULL, 0xFFFFFFFF);
    ID3D11DeviceContext_OMSetDepthStencilState(ctx, NULL, 0);
    ID3D11DeviceContext_IASetInputLayout(ctx, layout);
    ID3D11DeviceContext_IASetPrimitiveTopology(ctx, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ID3D11DeviceContext_IASetVertexBuffers(ctx, 0, 1, &vbuf, &stride, &offset);
    ID3D11DeviceContext_VSSetShader(ctx, vs, NULL, 0);
    ID3D11DeviceContext_VSSetConstantBuffers(ctx, 0, 1, &cbuf);
    ID3D11DeviceContext_PSSetSamplers(ctx, 0, 1, &sampler);
    if (under) {
        ID3D11DeviceContext_PSSetShader(ctx, ips, NULL, 0);
        ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &img_srv);
        ID3D11DeviceContext_Draw(ctx, under, quads);
    }
    ID3D11DeviceContext_PSSetShader(ctx, ps, NULL, 0);
    ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &atlas);
    ID3D11DeviceContext_Draw(ctx, quads, 0);
    if (pic > under) {
        ID3D11DeviceContext_PSSetShader(ctx, ips, NULL, 0);
        ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &img_srv);
        ID3D11DeviceContext_Draw(ctx, pic - under, quads + under);
    }
    ID3D11Buffer *none_buf = NULL;
    ID3D11ShaderResourceView *none_srv = NULL;
    ID3D11DeviceContext_IASetVertexBuffers(ctx, 0, 1, &none_buf, &stride, &offset);
    ID3D11DeviceContext_IASetInputLayout(ctx, NULL);
    ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &none_srv);
}
