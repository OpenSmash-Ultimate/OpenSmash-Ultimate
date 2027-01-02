/* Included only in hle_mod_share.c. Decode LOCAL chara_7 icons and a chara_1 texture (the select card's; chara_3 for a mod without one), never one
 * supplied by the network. The previews on the wire are a fixed 240x128 RGBA4444 thumbnail here and the
 * whole chara_1 of mod_share_art.h, with no paths, compression or executable data. */
#include "../ssbu-recomp/runtime/tex_decode.h"
enum { FACE_W = SHARE_FACE_W, FACE_H = SHARE_FACE_H, FACE_BYTES = FACE_W * FACE_H * 2, FACE_BLOCKS = FACE_BYTES / BLOCK };
#define FACE_ALL ((1ull << FACE_BLOCKS) - 1)

/* How the game frames a chara_7 on its tile (main 13.0.5 0x71019ee65c, 0x7103779770): the texture at half its size, by the
 * scale of the fighter's own ui_layout_db row, its middle moved by that row's offset (up +), cut at the tile. The picture
 * sent is that cut, so it looks the same where the row is not there. FACE_TILE: the tile of the usual screen, as
 * select_screen_marks sizes oss_face on it. */
typedef struct Framing { float x, y, scale; } Framing;
enum { FACE_TILE_W = 142, FACE_TILE_H = 80 };

typedef struct Bntx { u32 format, w, h, gobs; u64 data; int raw, srgb, stride, rows; } Bntx;
/* The first texture of a file, whose header says nothing that is not in it. */
static int bntx_open(const u8 *src, u32 n, Bntx *t) {
    if (n < 128 || memcmp(src, "BNTX", 4)) return 0;
    u32 at = 0;
    while (at <= n - 128 && memcmp(src + at, "BRTI", 4)) at++;
    if (at > n - 128) return 0;
    const u8 *b = src + at;
    u32 fmt = r32(b + 0x1c) >> 8, w = r32(b + 0x24), h = r32(b + 0x28), bh = r32(b + 0x34);
    u64 ptr = r64(b + 0x70);
    if (ptr > n - 8 || !w || !h || w > 4096 || h > 4096 || bh > 5) return 0;
    u64 off = r64(src + ptr);
    int raw = fmt == 0x0b;
    if (!raw && fmt != 0x20 && fmt != 0x1c && fmt != 0x1a) return 0;
    int stride = raw ? (int)w * 4 : (int)((w + 3) / 4) * (fmt == 0x1a ? 8 : 16);
    int rows = raw ? (int)h : (int)((h + 3) / 4);
    if (off > n || tex_bl_size(stride, rows, 1, bh, 0) > n - off) return 0;
    *t = (Bntx){fmt, w, h, bh, off, raw, b[0x1c] == 6, stride, rows};
    return 1;
}
static u8 *bntx_rgba(const u8 *src, const Bntx *t) {
    u8 *linear = malloc((size_t)t->stride * t->rows);
    u8 *rgba = t->raw ? linear : malloc((size_t)t->w * t->h * 4);
    int ok = 0;
    if (linear && rgba) {
        tex_bl_to_linear(linear, src + t->data, t->stride, t->rows, 1, (int)t->gobs, 0);
        ok = t->raw || tex_decode_rgba8(t->format == 0x20 ? 0x4d : t->format == 0x1c ? 0x44 : 0x42, linear, t->w, t->h, rgba) == 0;
    }
    if (!t->raw) free(linear);
    if (!ok) { free(rgba); rgba = NULL; }
    return rgba;
}
static int thumbnail(const u8 *src, u32 n, u8 *out, const Framing *icon) {
    Bntx t = {0};
    u8 *rgba = bntx_open(src, n, &t) ? bntx_rgba(src, &t) : NULL;
    u32 w = t.w, h = t.h;
    int ok = rgba != NULL;
    if (ok && t.srgb) {   /* (the console reads such a texture's colours darker than they are written: the game's own are not such) */
        u8 as[256];
        for (int i = 0; i < 256; i++) as[i] = (u8)(255 * (i <= 10 ? i / 255.0f / 12.92f : powf((i / 255.0f + 0.055f) / 1.055f, 2.4f)) + 0.5f);
        for (u32 i = 0; i < w * h * 4; i++) if (i % 4 < 3) rgba[i] = as[rgba[i]];
    }
    if (ok) {
        if (icon) {
            float k = 2 / icon->scale;
            for (int y = 0; y < FACE_H; y++) for (int x = 0; x < FACE_W; x++) {
                unsigned sum[4] = {0};
                for (int j = 0; j < 4; j++) {
                    float tx = (x + 0.25f + 0.5f * (j & 1)) * FACE_TILE_W / FACE_W - FACE_TILE_W / 2.0f - icon->x;
                    float ty = (y + 0.25f + 0.5f * (j >> 1)) * FACE_TILE_H / FACE_H - FACE_TILE_H / 2.0f + icon->y;
                    float fx = tx * k + w / 2.0f, fy = ty * k + h / 2.0f;
                    if (!(fx >= 0 && fy >= 0 && fx < w && fy < h)) continue;
                    const u8 *p = rgba + ((u32)fy*w + (u32)fx)*4;
                    for (int c = 0; c < 3; c++) sum[c] += p[c] * p[3];
                    sum[3] += p[3];
                }
                for (int c = 0; c < 3; c++) sum[c] = sum[3] ? sum[c] / sum[3] : 0;
                sum[3] /= 4;
                w16(out + (y*FACE_W+x)*2, (sum[0] >> 4) | (sum[1] & 240) | ((sum[2] & 240) << 4) | ((sum[3] & 240) << 8));
            }
            goto done;
        }
        if (w == h) {   /* chara_1, as the game puts it on the card: 1:1 at 1080p, the card's 449x245 from (21, 73) of its 512x512 */
            float k = (float)w / 512;
            for (int y = 0; y < FACE_H; y++) for (int x = 0; x < FACE_W; x++) {
                unsigned sum[4] = {0};
                for (int j = 0; j < 4; j++) {
                    int sx = (int)((21 + (x + 0.25f + 0.5f * (j & 1)) * 449 / FACE_W) * k), sy = (int)((73 + (y + 0.25f + 0.5f * (j >> 1)) * 245 / FACE_H) * k);
                    const u8 *p = rgba + (sy*w+sx)*4;
                    for (int c = 0; c < 3; c++) sum[c] += p[c] * p[3];
                    sum[3] += p[3];
                }
                for (int c = 0; c < 3; c++) sum[c] = sum[3] ? sum[c] / sum[3] : 0;
                sum[3] /= 4;
                w16(out + (y * FACE_W + x) * 2, (sum[0] >> 4) | (sum[1] & 240) | ((sum[2] & 240) << 4) | ((sum[3] & 240) << 8));
            }
            goto done;
        }
        /* Preserve aspect ratio, using the visible bounds of the render. */
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < (int)h; y += 2) for (int x = 0; x < (int)w; x += 2) {
            if (rgba[(y*w + x)*4 + 3] < 32) continue;
            if (x < x0) x0 = x;
            if (y < y0) y0 = y;
            if (x > x1) x1 = x;
            if (y > y1) y1 = y;
        }
        if (x1 < x0) ok = 0;
        if (ok) {
            int dx = x1 - x0 + 1, dy = y1 - y0 + 1;
            float scale = (float)dx / FACE_W;
            if (scale < (float)dy / FACE_H) scale = (float)dy / FACE_H;
            memset(out, 0, FACE_BYTES);
            for (int y = 0; y < FACE_H; y++) for (int x = 0; x < FACE_W; x++) {
                int sx = (int)((x - FACE_W / 2) * scale) + x0 + dx / 2;
                int sy = (int)((y - FACE_H / 2) * scale) + y0 + dy / 2;
                if (sx < x0 || sy < y0 || sx > x1 || sy > y1) continue;
                const u8 *p = rgba + (sy*w+sx)*4;
                w16(out + (y * FACE_W + x) * 2, (p[0] >> 4) | (p[1] & 240) | ((p[2] & 240) << 4) | ((p[3] & 240) << 8));
            }
        }
    }
done:
    free(rgba);
    return ok;
}

static u8 *local_file(const Mod *m, const char *source, u32 *size) {
    char path[1800];
    if (!source[0]) return NULL;
    if (m->borrowed) session_borrow_file(path, sizeof path, fs_run_folder(), m->item.name, source);
    else snprintf(path, sizeof path, "%s/mods/%s/%s", root, m->item.name, source);
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    long n = !fseek(f, 0, SEEK_END) ? ftell(f) : 0;
    u8 *data = n > 0 && n <= (64 << 20) ? malloc((size_t)n) : NULL;
    int ok = data && !fseek(f, 0, SEEK_SET) && fread(data, 1, n, f) == (size_t)n &&
             (!m->borrowed || session_crypt_xor(data, (u64)n, 0));
    fclose(f);
    if (!ok) { free(data); return NULL; }
    *size = (u32)n;
    return data;
}
static int local_face(const Mod *m, u8 *out, const Framing *icon) {
    u32 n;
    u8 *data = local_file(m, icon ? m->icon : m->portrait, &n);
    int ok = data && thumbnail(data, n, out, icon);
    free(data);
    return ok;
}
