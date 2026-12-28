/* The character select's own textures, read and written over in the game's memory (hle_select_screens.c includes it;
 * 2026-12-23): a longer icon's lines drawn anew for its size, the colours of the effect
 * behind the icons, where in a full render the fighter is. Every picture made here is made from what the player's own
 * game has there; its own bytes are kept beside (Edit) and put back.
 *
 * As read (13.0.5): what a layout's material holds of a texture (+0 its class, +8 its place among the descriptors) has at
 * +0x10 the texture in its BNTX file ("BRTI": +0x1c format, +0x24 / +0x28 width and height, +0x34 the block height's log2,
 * +0x50 its bytes, +0x60 its name, +0x70 -> where its bytes are). One of the game's fighter pictures has it at -8 of that. */
#pragma once

typedef struct { u64 data; u32 fmt, w, h, bh, size; char name[48]; } Tex;
static int tex_brti(u64 b, Tex *t) {
    u64 nm, q;
    if (!guest(b) || (b & 7) || ld32(b) != 0x49545242u) return 0;
    t->fmt = ld32(b + 0x1c) >> 8; t->w = ld32(b + 0x24); t->h = ld32(b + 0x28); t->bh = ld32(b + 0x34) & 7; t->size = ld32(b + 0x50);
    if (!guest(nm = ld64(b + 0x60)) || !guest(q = ld64(b + 0x70)) || !guest(t->data = ld64(q))) return 0;
    if (!t->w || !t->h || t->w > 4096 || t->h > 4096 || t->bh > 5 || t->size > 64u << 20) return 0;
    u32 n = (u32)ld8(nm) | (u32)ld8(nm + 1) << 8;
    if (n >= sizeof t->name) n = sizeof t->name - 1;
    for (u32 i = 0; i < n; i++) t->name[i] = (char)ld8(nm + 2 + i);
    t->name[n] = 0;
    return 1;
}
/* (by its class: a fighter picture's +0x10 is its size - 640 x 640 was read as the address 0x..02800280, 2026-12-23) */
#define TEX_FIGHTER 0x7105182f40ull
static int tex_info(u64 info, Tex *t) { return guest(info) && tex_brti(ld64(ld64(info) == TEX_FIGHTER ? info - 8 : info + 0x10), t); }

/* where byte x of row y (of blocks) is in a block-linear picture `row` bytes wide */
static u32 tex_at(u32 x, u32 y, u32 row, u32 bh) {
    u32 gobs = (row + 63) / 64, g = y >> 3;
    return ((g >> bh) * gobs + x / 64 << bh) * 512 + (g & (1u << bh) - 1) * 512 + (x % 64 / 32) * 256 + (y % 8 / 2) * 64 + (x % 32 / 16) * 32 + (y % 2) * 16 + x % 16;
}
static int tex_fits(const Tex *t, u32 bytes) {   /* (its last block inside its bytes) */
    u32 bw = (t->w + 3) / 4, bh = (t->h + 3) / 4;
    u32 rows = (bh + (8u << t->bh) - 1) / (8u << t->bh);
    return (u64)rows * ((bw * bytes + 63) / 64) * (512u << t->bh) <= (u64)t->size + (512u << t->bh);
}

/* ---- BC4: one channel ---- */
static void bc4_read(const u8 *b, u8 out[16]) {
    int p[8] = {b[0], b[1]};
    for (int i = 1; i < 7; i++) p[i + 1] = p[0] > p[1] ? ((7 - i) * p[0] + i * p[1]) / 7 : i < 5 ? ((5 - i) * p[0] + i * p[1]) / 5 : i == 5 ? 0 : 255;
    u64 v = 0;
    for (int i = 0; i < 6; i++) v |= (u64)b[2 + i] << 8 * i;
    for (int i = 0; i < 16; i++) out[i] = (u8)p[v >> 3 * i & 7];
}
static void bc4_write(const u8 in[16], u8 *b) {
    int lo = 255, hi = 0;
    for (int i = 0; i < 16; i++) { if (in[i] < lo) lo = in[i]; if (in[i] > hi) hi = in[i]; }
    u64 v = 0;
    if (hi > lo)
        for (int i = 0; i < 16; i++) {
            int k = ((hi - in[i]) * 14 + (hi - lo)) / (2 * (hi - lo));   /* (0 the highest .. 7 the lowest) */
            v |= (u64)(k == 0 ? 0 : k >= 7 ? 1 : k + 1) << 3 * i;
        }
    b[0] = (u8)hi; b[1] = (u8)lo;
    for (int i = 0; i < 6; i++) b[2 + i] = (u8)(v >> 8 * i);
}

/* ---- BC7 ---- */
static u32 bits(const u8 *b, int at, int n) { u32 r = 0; for (int i = 0; i < n; i++) r |= (u32)(b[(at + i) >> 3] >> ((at + i) & 7) & 1) << i; return r; }
static int bc7_most_alpha(const u8 *b) {   /* (the block's end points: enough for where a picture is) */
    int m = 0;
    if (!b[0]) return 0;
    while (!(b[0] >> m & 1)) m++;
    u32 a = 255, c = 255, d;
    if (m < 4) return 255;
    if (m == 6) { a = bits(b, 49, 7) << 1; c = bits(b, 56, 7) << 1; }
    else if (m == 5) {
        u32 r = bits(b, 6, 2);
        if (r) { a = bits(b, 8 + 14 * (int)(r - 1), 7) << 1; c = bits(b, 15 + 14 * (int)(r - 1), 7) << 1; } else { a = bits(b, 50, 8); c = bits(b, 58, 8); }
    } else if (m == 4) {
        u32 r = bits(b, 5, 2);
        if (r) { a = bits(b, 8 + 10 * (int)(r - 1), 5) << 3; c = bits(b, 13 + 10 * (int)(r - 1), 5) << 3; } else { a = bits(b, 38, 6) << 2; c = bits(b, 44, 6) << 2; }
    } else for (a = c = 0, d = 0; d < 4; d++) { u32 x = bits(b, 74 + 5 * (int)d, 5) << 3; if (x > a) a = x; }
    return (int)(a > c ? a : c);
}
/* where in the picture there is anything, as parts of it: left, right, top, bottom; 0: not known */
static int tex_bounds(const Tex *t, float u[4]) {
    u32 bw = (t->w + 3) / 4, bh = (t->h + 3) / 4, x0 = bw, x1 = 0, y0 = bh, y1 = 0;
    int bc3 = t->fmt == 0x1c || t->fmt == 0x1b;
    if (!(t->fmt == 0x20 || bc3) || !tex_fits(t, 16)) return 0;
    const u8 *d = P(u8, t->data);
    for (u32 y = 0; y < bh; y++)
        for (u32 x = 0; x < bw; x++) {
            const u8 *b = d + tex_at(x * 16, y, bw * 16, t->bh);
            if ((bc3 ? (t->fmt == 0x1c ? (b[0] > b[1] ? b[0] : b[1]) : b[0] | b[1] | b[2] | b[3] | b[4] | b[5] | b[6] | b[7]) : bc7_most_alpha(b)) < 48) continue;
            if (x < x0) x0 = x;
            if (x > x1) x1 = x;
            if (y < y0) y0 = y;
            if (y > y1) y1 = y;
        }
    if (x0 > x1 || y0 > y1 || (x1 - x0 + 1) * 8 < bw || (y1 - y0 + 1) * 8 < bh) return 0;
    u[0] = (float)x0 / (float)bw; u[1] = (float)(x1 + 1) / (float)bw; u[2] = (float)y0 / (float)bh; u[3] = (float)(y1 + 1) / (float)bh;
    return 1;
}

/* ---- written over, the game's own kept ---- */
/* The memory is looked at only by way of a texture the screen has now (a Tex just read): once the screen is left the game
 * gives its pictures' memory back, and there is nothing to put back in it. An entry whose memory holds something else than
 * what was written is of a file since loaded again. */
typedef struct { u64 at; u32 size, visit; u8 *orig, *mine; } Edit;
static Edit edits[48];
static u32 edit_visit;            /* (the screen's coming up, counted) */
static void edit_drop(Edit *e) { free(e->orig); free(e->mine); memset(e, 0, sizeof *e); }
static Edit *edited(const Tex *t) {
    for (int i = 0; i < 48; i++) {
        Edit *e = &edits[i];
        if (e->at != t->data) continue;
        if (e->size == t->size && !memcmp(P(u8, t->data), e->mine, e->size)) { e->visit = edit_visit; return e; }
        edit_drop(e);
        break;
    }
    return NULL;
}
static const u8 *tex_orig(const Tex *t) { Edit *e = edited(t); return e ? e->orig : P(u8, t->data); }
static void tex_restore(const Tex *t) {
    Edit *e = edited(t);
    if (e) { memcpy(P(u8, t->data), e->orig, e->size); edit_drop(e); }
}
static Edit *tex_edit(const Tex *t) {   /* (its mine: a copy to write into; tex_write puts it there) */
    Edit *e = edited(t);
    if (e) return e;
    for (int i = 0; i < 48 && !e; i++) if (!edits[i].at) e = &edits[i];
    for (int i = 0; i < 48 && !e; i++) if (edits[i].visit != edit_visit) { e = &edits[i]; edit_drop(e); }
    if (!e || !t->size || !(e->orig = malloc(t->size))) return NULL;
    if (!(e->mine = malloc(t->size))) { free(e->orig); e->orig = NULL; return NULL; }
    e->at = t->data; e->size = t->size; e->visit = edit_visit;
    memcpy(e->orig, P(u8, t->data), t->size);
    memcpy(e->mine, e->orig, t->size);
    return e;
}
static void tex_write(const Edit *e) { memcpy(P(u8, e->at), e->mine, e->size); }

/* A colour strip of the effect (BC7, 512 x 128 in the game's): the first colour at its ends, the second in its middle, the
 * line between them in waves as the game's own strips have it. It goes round both ways without a seam. */
static int strip_make(const Tex *t, const float a[3], const float b[3]) {
    u32 bw = t->w / 4, bh = t->h / 4;
    if (t->fmt != 0x20 || (t->w | t->h) & 3 || bw * bh * 16 > t->size || !tex_fits(t, 16)) return 0;
    Edit *e = tex_edit(t);
    if (!e) return 0;
    u8 *out = e->mine;
    for (u32 y = 0; y < bh; y++)
        for (u32 x = 0; x < bw; x++) {
            float p[16], lo = 9, hi = -9;
            for (int i = 0; i < 16; i++) {
                float u = ((float)(x * 4 + (u32)i % 4) + 0.5f) / (float)t->w, v = ((float)(y * 4 + (u32)i / 4) + 0.5f) / (float)t->h;
                float w = 0.5f - 0.5f * cosf(6.2831853f * (u + 0.03f * sinf(12.5663706f * v)));
                p[i] = w * w * (3 - 2 * w);   /* (0 the first colour .. 1 the second) */
                if (p[i] < lo) lo = p[i];
                if (p[i] > hi) hi = p[i];
            }
            /* mode 6: two end points of 7 bits and one more, sixteen steps between; opaque */
            u8 blk[16] = {0};
            int at = 7;
#define PUT(v_, n_) do { u32 q_ = (u32)(v_); for (int j_ = 0; j_ < (n_); j_++, at++) blk[at >> 3] |= (u8)((q_ >> j_ & 1) << (at & 7)); } while (0)
            int flip = hi - lo > 1e-5f && (p[0] - lo) / (hi - lo) * 15 + 0.5f >= 8;   /* (the first pixel's step has its top bit left out: it must be 0) */
            float e0 = flip ? hi : lo, e1 = flip ? lo : hi;
            blk[0] = 0x40;
            for (int k = 0; k < 3; k++) {
                PUT((a[k] + (b[k] - a[k]) * e0) * 127 + 0.5f, 7);
                PUT((a[k] + (b[k] - a[k]) * e1) * 127 + 0.5f, 7);
            }
            PUT(127, 7); PUT(127, 7);
            PUT(1, 1); PUT(1, 1);
            for (int i = 0; i < 16; i++) {
                int q = hi - lo > 1e-5f ? (int)((p[i] - lo) / (hi - lo) * 15 + 0.5f) : 0;
                if (flip) q = 15 - q;
                PUT(q, i ? 4 : 3);
            }
#undef PUT
            memcpy(out + tex_at(x * 16, y, bw * 16, t->bh), blk, 16);
        }
    tex_write(e);
    return 1;
}

/* An icon's lines for an icon of another shape: the corners and the lines' width as the game's picture (from) has them on
 * an icon of w0 x h0, what is between them longer. `quarter`: the picture is the icon's top left quarter, mirrored. */
static int frame_make(const Tex *from, const Tex *to, float w0, float h0, float w, float h, int quarter) {
    u32 fw = (from->w + 3) / 4, fh = (from->h + 3) / 4, tw = (to->w + 3) / 4, th = (to->h + 3) / 4;
    if (from->fmt != 0x1d || to->fmt != 0x1d || !tex_fits(from, 8) || !tex_fits(to, 8) || from->data == to->data) return 0;
    u8 *img = malloc((size_t)(fw * fh * 16)), *out;
    Edit *e = img ? tex_edit(to) : NULL;
    if (!e) { free(img); return 0; }
    out = e->mine;
    const u8 *src = tex_orig(from);
    for (u32 y = 0; y < fh; y++)
        for (u32 x = 0; x < fw; x++) {
            u8 px[16];
            bc4_read(src + tex_at(x * 8, y, fw * 8, from->bh), px);
            for (u32 i = 0; i < 16; i++) img[(y * 4 + i / 4) * fw * 4 + x * 4 + i % 4] = px[i];
        }
    /* each pixel is nine samples; where across and down each falls is the same for a whole column and row, and in between the
     * corners one row is as the last: copied */
    typedef struct { u32 a, b; float f; } At;
    float div = quarter ? 2.f : 1.f;
    u32 W = tw * 4, H = th * 4, last = 0;
    At *ax = malloc(sizeof *ax * 3 * (W + H)), *ay = ax + 3 * W;
    u8 *big_ = malloc((size_t)W * H);
    if (!ax || !big_) { free(ax); free(big_); free(img); return 0; }
    for (int d = 0; d < 2; d++) {
        u32 n = d ? H : W, tn = d ? to->h : to->w, fn = d ? from->h : from->w;
        float l0 = d ? h0 : w0, l = d ? h : w, per = (float)fn * div / l0;
        for (u32 i = 0; i < 3 * n; i++) {
            float X = ((float)(i / 3) + (float)(i % 3 * 2 + 1) / 6) / (float)tn * l / div;
            X = quarter || X < l0 / 2 ? fminf(X, l0 / 2) : fmaxf(X - (l - l0), l0 / 2);
            X = fminf(fmaxf(X * per - 0.5f, 0), (float)(fn - 1));
            At *q = (d ? ay : ax) + i;
            q->a = (u32)X;
            q->b = q->a + 1 < fn ? q->a + 1 : q->a;
            q->f = X - (float)q->a;
        }
    }
    for (u32 y = 0; y < H; y++) {
        const At *v = ay + 3 * y;
        if (y && !memcmp(v, ay + 3 * last, 3 * sizeof *v) && !memcmp(v, v + 1, sizeof *v)) { memcpy(big_ + y * W, big_ + last * W, W); continue; }
        last = y;
        for (u32 x = 0; x < W; x++) {
            const At *q = ax + 3 * x;
            float sum = 0;
            for (int k = 0; k < 9; k++) {
                const At *c = q + k % 3, *r = v + k / 3;
                const u8 *up = img + r->a * fw * 4, *dn = img + r->b * fw * 4;
                sum += ((float)up[c->a] * (1 - c->f) + (float)up[c->b] * c->f) * (1 - r->f) + ((float)dn[c->a] * (1 - c->f) + (float)dn[c->b] * c->f) * r->f;
            }
            big_[y * W + x] = (u8)(sum / 9 + 0.5f);
        }
    }
    for (u32 y = 0; y < th; y++)
        for (u32 x = 0; x < tw; x++) {
            u8 px[16];
            for (u32 i = 0; i < 4; i++) memcpy(px + 4 * i, big_ + (y * 4 + i) * W + x * 4, 4);
            bc4_write(px, out + tex_at(x * 8, y, tw * 8, to->bh));
        }
    free(ax);
    free(big_);
    free(img);
    tex_write(e);
    return 1;
}
