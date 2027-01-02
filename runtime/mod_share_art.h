/* Included only in hle_mod_share.c. The select card's picture, chara_1, whole: what another player's game puts in the card's own
 * slot for a fighter it has not (hle_mod_card.c). On the wire it is one fixed thing, a 512x512 BC7 texture's 262144 bytes as
 * the game keeps them, and how its colours are written (ART_SRGB; the game's own are not such): no path, no size, no compression, nothing that could be run, and any bytes at all are a picture. Every
 * chara_1 of the game's own has that form; a mod's of another size or format is made into it here, by its owner. */
#include <math.h>
enum { ART_SIZE = 512, ART_BYTES = ART_SIZE * ART_SIZE, ART_BLOCKS = ART_BYTES / BLOCK, ART_MASKS = ART_BLOCKS / 64, ART_ROW = ART_SIZE * 4, ART_ROWS = ART_SIZE / 4, ART_GOBS = 4,
       ART_SRGB = ART_BYTES, ART_ALL };   /* (the byte after the texture: 1: sRGB) */

typedef struct Bits { u8 *to; int at; } Bits;
static void bits_put(Bits *b, unsigned v, int n) {
    for (int i = 0; i < n; i++, b->at++) b->to[b->at >> 3] |= (u8)((v >> i & 1) << (b->at & 7));
}
/* 4x4 texels as one BC7 block of mode 6: one line through RGBA, 16 steps on it. */
static void bc7_block(const u8 px[16][4], u8 out[16]) {
    static const int WEIGHT[16] = {0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64};
    float c[16][4], mean[4] = {0}, rgb[3] = {0}, seen = 0, cov[4][4] = {{0}}, axis[4] = {1, 1, 1, 1};
    for (int i = 0; i < 16; i++) if (px[i][3]) { seen++; for (int k = 0; k < 3; k++) rgb[k] += px[i][k]; }
    for (int i = 0; i < 16; i++) for (int k = 0; k < 4; k++) {   /* (a clear texel's colour is nobody's: its neighbours') */
        c[i][k] = k < 3 && !px[i][3] ? (seen ? rgb[k] / seen : 0) : px[i][k];
        mean[k] += c[i][k] / 16;
    }
    for (int i = 0; i < 16; i++) for (int a = 0; a < 4; a++) for (int b = 0; b < 4; b++) cov[a][b] += (c[i][a] - mean[a]) * (c[i][b] - mean[b]);
    for (int n = 0; n < 8; n++) {
        float to[4] = {0}, len = 0;
        for (int a = 0; a < 4; a++) { for (int b = 0; b < 4; b++) to[a] += cov[a][b] * axis[b]; len += to[a] * to[a]; }
        if (len < 1e-6f) break;
        len = sqrtf(len);
        for (int a = 0; a < 4; a++) axis[a] = to[a] / len;
    }
    float low = 1e9f, high = -1e9f, norm = 0;
    for (int a = 0; a < 4; a++) norm += axis[a] * axis[a];
    for (int i = 0; i < 16; i++) {
        float d = 0;
        for (int a = 0; a < 4; a++) d += (c[i][a] - mean[a]) * axis[a] / norm;
        if (d < low) low = d;
        if (d > high) high = d;
    }
    int end[2][4], low_bit[2], steps[16];
    for (int e = 0; e < 2; e++) {
        float best = 1e9f;
        for (int p = 0; p < 2; p++) {
            int q[4];
            float off = 0;
            for (int a = 0; a < 4; a++) {
                float v = mean[a] + axis[a] * (e ? high : low);
                q[a] = (int)floorf((v - (float)p) / 2 + 0.5f);
                q[a] = q[a] < 0 ? 0 : q[a] > 127 ? 127 : q[a];
                off += (v - (float)(q[a] * 2 + p)) * (v - (float)(q[a] * 2 + p));
            }
            if (off < best) { best = off; low_bit[e] = p; memcpy(end[e], q, sizeof q); }
        }
    }
    for (int i = 0; i < 16; i++) {
        float best = 1e18f;
        for (int s = 0; s < 16; s++) {
            float off = 0;
            for (int a = 0; a < 4; a++) {
                int v = ((64 - WEIGHT[s]) * (end[0][a] * 2 + low_bit[0]) + WEIGHT[s] * (end[1][a] * 2 + low_bit[1]) + 32) >> 6;
                off += (c[i][a] - (float)v) * (c[i][a] - (float)v);
            }
            if (off < best) { best = off; steps[i] = s; }
        }
    }
    if (steps[0] > 7) {   /* (the first step's top bit is not written) */
        for (int a = 0; a < 4; a++) { int t = end[0][a]; end[0][a] = end[1][a]; end[1][a] = t; }
        int t = low_bit[0]; low_bit[0] = low_bit[1]; low_bit[1] = t;
        for (int i = 0; i < 16; i++) steps[i] = 15 - steps[i];
    }
    Bits b = {out, 0};
    memset(out, 0, 16);
    bits_put(&b, 0x40, 7);
    for (int a = 0; a < 4; a++) { bits_put(&b, (unsigned)end[0][a], 7); bits_put(&b, (unsigned)end[1][a], 7); }
    bits_put(&b, (unsigned)low_bit[0], 1); bits_put(&b, (unsigned)low_bit[1], 1);
    for (int i = 0; i < 16; i++) bits_put(&b, (unsigned)steps[i], i ? 4 : 3);
}

/* A mod's chara_1 file as that texture. */
static int art_from(const u8 *src, u32 n, u8 *out) {
    Bntx t;
    if (!bntx_open(src, n, &t) || t.w != t.h) return 0;
    u8 *linear = malloc(ART_BYTES), *rgba = NULL;
    int ok = linear != NULL;
    if (ok && t.format == 0x20 && t.w == ART_SIZE) tex_bl_to_linear(linear, src + t.data, ART_ROW, ART_ROWS, 1, (int)t.gobs, 0);
    else if (ok && (ok = (rgba = bntx_rgba(src, &t)) != NULL)) {
        for (int by = 0; by < ART_SIZE / 4; by++) for (int bx = 0; bx < ART_SIZE / 4; bx++) {
            u8 px[16][4];
            for (int i = 0; i < 16; i++) {
                unsigned sum[4] = {0};
                for (int j = 0; j < 16; j++) {   /* (16 samples a texel: enough for a picture four times as wide) */
                    u32 x = (u32)((bx * 4 + i % 4 + (j % 4 + 0.5f) / 4) * (float)t.w / ART_SIZE), y = (u32)((by * 4 + i / 4 + (j / 4 + 0.5f) / 4) * (float)t.h / ART_SIZE);
                    const u8 *p = rgba + (y * t.w + x) * 4;
                    for (int k = 0; k < 3; k++) sum[k] += p[k] * p[3];
                    sum[3] += p[3];
                }
                for (int k = 0; k < 3; k++) px[i][k] = (u8)(sum[3] ? sum[k] / sum[3] : 0);
                px[i][3] = (u8)(sum[3] / 16);
            }
            bc7_block(px, linear + (by * (ART_SIZE / 4) + bx) * 16);
        }
    }
    if (ok) {
        tex_linear_to_bl(out, linear, ART_ROW, ART_ROWS, 1, ART_GOBS, 0);
        out[ART_SRGB] = (u8)t.srgb;
    }
    free(rgba); free(linear);
    return ok;
}
static u8 *local_art(const Mod *m) {
    u32 n;
    u8 *data = strstr(m->portrait, "/chara_1/") ? local_file(m, m->portrait, &n) : NULL, *art = data ? malloc(ART_ALL) : NULL;
    if (art && !art_from(data, n, art)) { free(art); art = NULL; }
    free(data);
    return art;
}
/* A piece of it that is one and the same 16 bytes throughout (most of a picture is clear) goes as those. */
static u32 art_piece(const u8 *art, unsigned block, u8 *out) {
    const u8 *p = art + BLOCK * block;
    u32 n = memcmp(p, p + 16, BLOCK - 16) ? BLOCK : 16;
    memcpy(out, p, n);
    return n;
}
static void art_piece_in(u8 *art, unsigned block, const u8 *data, u32 n) {
    for (u32 at = 0; at < BLOCK; at += n) memcpy(art + BLOCK * block + at, data, n);
}
