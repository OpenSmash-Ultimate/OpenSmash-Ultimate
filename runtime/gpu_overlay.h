/* The debug overlay: frame rate, a frame time graph and statistics, drawn over each
 * presented frame (gpu_overlay.c); and the settings menu's drawing (gpu_menu.c). */
#pragma once
#ifndef __APPLE__   /* (macOS: the Metal renderer's overlay, macos/gpu_metal_overlay.m, has the ovl_ calls below) */
#include <d3d11.h>

/* Called once per presented frame, after the picture is in rtv (at x, y, w x h): notes the
 * frame's time and, if show, draws the overlay over the picture; detail (lines separated by
 * '\n', or NULL) goes under the graph. The settings menu, while open, is drawn instead of the
 * overlay (menu_draw). Leaves the pipeline state changed. */
void overlay_present(ID3D11Device *dev, ID3D11DeviceContext *ctx, ID3D11RenderTargetView *rtv, unsigned x, unsigned y, unsigned w,
                     unsigned h, int show, const char *detail);

/* A message in the middle of the picture, over the game and the overlay: text (NULL or "" clears
 * it) and, when progress is 0..1, a bar under it. The renderer sets it each frame while the
 * start-up shader preparation runs, and for a few seconds after it finishes. */
void overlay_message(const char *text, float progress);

/* The same overlay and menu for another renderer (runtime/gpu_vk.c): overlay_quads notes the frame's time
 * and returns the vertices overlay_present would draw for a picture w x h (a triangle list; 0: none);
 * overlay_coverage the glyph atlas they sample (one byte a texel: coverage, the colour's alpha). */
typedef struct OverlayVertex { float x, y, u, v; unsigned color; } OverlayVertex;
unsigned overlay_quads(unsigned w, unsigned h, int show, const char *detail, const OverlayVertex **verts);
const unsigned char *overlay_coverage(unsigned *w, unsigned *h);
/* The picture ovl_image asked for this frame (after overlay_quads): its parts' vertices (6 each: u, v 0..1, colour
 * the tint), pixels and version; returns the number of vertices, 0 when none. The first *under of them go under the
 * quads, the rest over them. */
#define OVL_IMAGE_PARTS 24
unsigned overlay_image(OverlayVertex v[OVL_IMAGE_PARTS * 6], unsigned *under, const unsigned char **rgba, unsigned *w, unsigned *h,
                       unsigned *version);
#endif

/* The frame rate display's looks, place and sizes (display.ini overlay_*), and what its page in the settings menu needs. */
typedef struct {
    int minimal, name, net, ms, range, graph, help, back;   /* minimal: only the frame rate; net: online, the connection; name: its "you are ..." */
    float x, y;            /* its place: 0..1 of the room beside it */
    float scale, gw, gh;   /* its size (1: letters 24 pixels high), its graph's in its own units */
} HudCfg;
typedef struct { float x, y, w, h; } HudBox;
#define HUD_SCALE_MIN 0.25f
#define HUD_SCALE_MAX 6.0f
#define HUD_GW_MIN 60.0f
#define HUD_GW_MAX 2400.0f
#define HUD_GH_MIN 16.0f
#define HUD_GH_MAX 1000.0f
extern HudCfg hud_cfg;
void hud_load(void);
void hud_save(void);
void hud_reset(void);
int hud_boxes(HudBox *whole, HudBox *graph);   /* where it was last drawn, in the picture's pixels (graph's w 0: none); 0: nowhere yet */
void hud_put(float x, float y);                /* its top left corner there, held in the picture */
void hud_size(float *w, float *h);             /* as big as it is with the settings now */

/* For menu_draw, in the picture's pixels (0, 0 its top left): a rectangle, and a line of text
 * whose letters are `size` pixels high (UTF-8; ASCII advances size / 2, CJK size; '\n' starts a line).
 * Colours are 0xAABBGGRR (OVL_RGBA). ovl_text returns the y below the text. */
#define OVL_RGBA(r, g, b, a) ((unsigned)(r) | (unsigned)(g) << 8 | (unsigned)(b) << 16 | (unsigned)(a) << 24)
void ovl_rect(float x, float y, float w, float h, unsigned color);
/* A four-cornered shape: its corners in order around it (x, y pairs: top left, top right, bottom right, bottom left). */
void ovl_quad(const float p[8], unsigned color);
void ovl_quad_soft(const float p[8], unsigned color); /* ovl_quad with a 1-pixel feather on slanted edges */
float ovl_text(float x, float y, float size, unsigned color, const char *s);
/* The game's own letters for ovl_text (the settings menu; dump/menu_skin.bin, else the firmware's, else the monospaced ones):
 * 1 the heavy face of names and titles, 2 the values', 3 the help line's, 0 off; whether light letters get their soft
 * shadow; and a text's width as ovl_text would draw it. */
void ovl_game_font(int on);
void ovl_letter_shadow(int on);
/* One of the game's icons in the middle of a place, as large as fits; 0: not there. */
enum { OVL_ICON_DISPLAY, OVL_ICON_CONTROLLERS, OVL_ICON_ONLINE, OVL_ICON_GAME, OVL_ICON_LOBBY, OVL_ICON_MODS, OVL_ICON_EXPERIMENTAL, OVL_ICON_THEME, OVL_ICON_AUDIO,
       OVL_ICON_MUSIC, OVL_ICON_EFFECTS, OVL_ICON_VOICES, OVL_ICON_EQ, OVL_ICON_QUIET, OVL_ICON_LOUD, OVL_ICON_GEAR, OVL_ICON_PAD_PRO, OVL_ICON_PAD_GC, OVL_ICON_PAD_JOY, OVL_ICONS };
int ovl_icon(int icon, float x, float y, float w, float h, unsigned color);
/* The game's fighters' shapes, one colour each: how many there are, and the size of shape i in its own pixels; one drawn in
 * a place, its colour from top to bottom (h < 0: upside down, from y + h to y);
 * solid under 1: that part of its dots only, 0 none of it. */
int ovl_shapes(int i, int *w, int *h);
void ovl_shape(int i, float x, float y, float w, float h, unsigned top, unsigned bottom, float solid);
float ovl_text_w(float size, const char *s);
/* ovl_quad with its colour going from c0 at the left corners to c1 at the right; a rectangle with round corners of radius r,
 * the same; a disc. */
void ovl_quad_grad(const float p[8], unsigned c0, unsigned c1);
void ovl_round(float x, float y, float w, float h, float r, unsigned c0, unsigned c1);
void ovl_fade(float x, float y, float w, float h, unsigned top, unsigned bottom); /* a rectangle, its colour from top to bottom */
void ovl_dot(float cx, float cy, float r, unsigned color);
/* A part of a picture (the news post's card, gpu_menu.c): its pixels (sx, sy, sw x sh) in (x, y, dw x dh), under everything
 * else drawn this frame; one picture a frame, up to OVL_IMAGE_PARTS parts of it, drawn in order. rgba is w x h RGBA bytes
 * (straight alpha) the caller keeps while it shows; version changes whenever the pixels do (the texture is made again). */
void ovl_image(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh, float x, float y,
               float dw, float dh);
/* The same, its pixels multiplied by color (0xAABBGGRR); over: drawn over the quads (in order) instead of under them. */
void ovl_image_tint(const unsigned char *rgba, unsigned w, unsigned h, unsigned version, float sx, float sy, float sw, float sh, float x,
                    float y, float dw, float dh, unsigned color, int over);
