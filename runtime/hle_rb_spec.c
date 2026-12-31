/* Delayed spectating of a rollback match (see hle_rb_spec.h). */
#include <stdlib.h>
#include <string.h>
#include "hle_rb_spec.h"

static void put16(uint8_t *p, uint32_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); }
static void put32(uint8_t *p, uint32_t v) { for (int i = 0; i < 4; i++) p[i] = (uint8_t)(v >> 8 * i); }
static uint32_t get16(const uint8_t *p) { return p[0] | (uint32_t)p[1] << 8; }
static uint32_t get32(const uint8_t *p) { return get16(p) | get16(p + 2) << 16; }
static void put_pad(uint8_t *b, const RbnPad *p) {
    put32(b, (uint32_t)p->buttons); put32(b + 4, (uint32_t)(p->buttons >> 32));
    put16(b + 8, (uint16_t)p->lx); put16(b + 10, (uint16_t)p->ly); put16(b + 12, (uint16_t)p->rx); put16(b + 14, (uint16_t)p->ry);
    put16(b + 16, (uint16_t)p->lt); put16(b + 18, (uint16_t)p->rt);
}
static RbnPad get_pad(const uint8_t *b) {
    RbnPad p; memset(&p, 0, sizeof p);
    p.buttons = get32(b) | (uint64_t)get32(b + 4) << 32;
    p.lx = (int16_t)get16(b + 8); p.ly = (int16_t)get16(b + 10); p.rx = (int16_t)get16(b + 12); p.ry = (int16_t)get16(b + 14);
    p.lt = (int16_t)get16(b + 16); p.rt = (int16_t)get16(b + 18);
    return p;
}
static int alike(const RbnPad *a, const RbnPad *b, int n) { for (int k = 0; k < n; k++) if (!rbn_same(a + k, b + k)) return 0; return 1; }

int rbs_host_begin(RbsHost *h, uint32_t match, int n) {
    RbnPad *keep = h->pads;
    if (n < 1 || n > RBS_PLAYERS || !match) return 0;
    if (!keep) keep = malloc((size_t)RBS_FRAMES * RBS_PLAYERS * sizeof *keep);
    memset(h, 0, sizeof *h);
    h->pads = keep; h->match = match; h->n = n;
    return keep != NULL;
}
int rbs_host_put(RbsHost *h, uint32_t frame, const RbnPad *pads) {
    if (!h->pads || h->end || frame != h->have + 1 || frame >= RBS_FRAMES) return 0;
    memcpy(h->pads + (size_t)frame * RBS_PLAYERS, pads, (size_t)h->n * sizeof *pads);
    h->have = frame;
    return 1;
}
void rbs_host_check(RbsHost *h, uint32_t frame, uint32_t hash) { if (frame) h->check[frame / 30 % RBS_CHECKS] = (RbsCheck){frame, hash}; }
void rbs_host_end(RbsHost *h, uint32_t frame) { if (h->pads && !h->end && frame) h->end = frame < h->have ? h->have : frame; }
int rbs_host_done(const RbsHost *h, const RbsCursor *c) { return h->end && c->acked >= h->end; }
void rbs_host_free(RbsHost *h) { free(h->pads); memset(h, 0, sizeof *h); }

size_t rbs_host_next(RbsHost *h, RbsCursor *c, double now, uint8_t *b, size_t cap) {
    if (!h->pads || cap < RBS_HEAD) return 0;
    if (!c->up) { c->up = 1; c->moved_ms = c->heard_ms = now; c->sent_ms = now - 1000; }
    if (rbs_host_done(h, c)) return 0;
    if (now - c->heard_ms > RBS_SILENT_MS) { if (now - c->sent_ms < 1000) return 0; c->sent = c->acked; }
    else if (c->sent > c->acked && now - c->moved_ms > RBS_RESEND_MS) { c->sent = c->acked; c->moved_ms = now; c->again++; }
    if (c->sent < c->acked) c->sent = c->acked;
    uint32_t ready = h->have - c->sent, first = c->sent + 1, max = (uint32_t)(cap < RBS_MSG_MAX ? cap : RBS_MSG_MAX);
    if (c->sent - c->acked >= RBS_WINDOW) return 0;
    /* (a message every other frame while it follows; with nothing new, one each 100 ms: the end, or a sign of life) */
    if (ready < 2 ? now - c->sent_ms < (ready ? 30.0 : 100.0) : 0) return 0;
    /* (every message says again what the watcher has not confirmed, as the players' PADS do: one lost is made good by the next, 33 ms
     * later, not by the resend, 250 ms and a trip. Held pads are one run, so it costs little. Not while far behind: then only new ones) */
    uint32_t back = c->sent - c->acked;
    if (back > RBS_AGAIN) back = 0;
again:;
    first = c->sent + 1 - back; ready = h->have - c->sent + back;
    size_t n = RBS_HEAD, one = 1 + (size_t)h->n * RBN_PAD_BYTES;
    uint32_t count = 0; int runs = 0;
    while (count < ready && first + count - c->acked <= RBS_WINDOW && n + one <= max && runs < 255) {
        const RbnPad *p = h->pads + (size_t)(first + count) * RBS_PLAYERS;
        uint32_t k = 1;
        while (k < 255 && count + k < ready && alike(p, h->pads + (size_t)(first + count + k) * RBS_PLAYERS, h->n)) k++;
        b[n] = (uint8_t)k;
        for (int q = 0; q < h->n; q++) put_pad(b + n + 1 + q * RBN_PAD_BYTES, p + q);
        n += one; runs++; count += k;
    }
    if (back && count <= back && ready > back) { back = 0; goto again; }   /* (no room for the new ones) */
    b[0] = RBS_MSG_PADS; b[1] = (uint8_t)h->n; b[2] = h->end ? 1 : 0; b[3] = (uint8_t)runs;
    put32(b + 4, h->match); put32(b + 8, first); put16(b + 12, count); put16(b + 14, 0); put32(b + 16, h->end);
    RbsCheck best = {0, 0};
    for (int i = 0; i < RBS_CHECKS; i++) if (h->check[i].frame > best.frame && h->check[i].frame < first + count) best = h->check[i];
    put32(b + 20, best.frame); put32(b + 24, best.hash);
    if (count > back) c->sent += count - back;
    c->sent_ms = now; c->msgs++; c->bytes += (long long)n;
    return n;
}
int rbs_host_ack(const RbsHost *h, RbsCursor *c, double now, const uint8_t *b, size_t len) {
    if (len != RBS_ACK_BYTES || b[0] != RBS_MSG_ACK || b[1] || b[2] || b[3] || !h->match || get32(b + 4) != h->match) return 0;
    uint32_t have = get32(b + 8), played = get32(b + 12);
    if (have > h->have || played > have) return 0;
    c->heard_ms = now;
    if (have > c->acked) { c->acked = have; c->moved_ms = now; }
    if (played > c->played) c->played = played;
    return 1;
}

int rbs_watch_begin(RbsWatch *w, uint32_t match, int n, uint32_t hold) {
    RbnPad *pads = w->pads; uint8_t *here = w->here;
    if (n < 1 || n > RBS_PLAYERS || !match) return 0;
    if (!pads) pads = malloc((size_t)RBS_FRAMES * RBS_PLAYERS * sizeof *pads);
    if (!here) here = malloc(RBS_FRAMES);
    memset(w, 0, sizeof *w);
    w->pads = pads; w->here = here; w->match = match; w->n = n; w->hold = hold ? hold : 1;
    if (!pads || !here) return 0;
    memset(here, 0, RBS_FRAMES);
    return 1;
}
int rbs_watch_take(RbsWatch *w, const uint8_t *b, size_t len) {
    if (len < RBS_HEAD || b[0] != RBS_MSG_PADS || !w->pads || !w->here || get32(b + 4) != w->match) return 0;
    size_t one = 1 + (size_t)w->n * RBN_PAD_BYTES;
    uint32_t first = get32(b + 8), count = get16(b + 12), end = get32(b + 16), sum = 0;
    int runs = b[3];
    if (b[1] != w->n || b[2] > 1 || (b[2] != 0) != (end != 0) || get16(b + 14) || len != RBS_HEAD + (size_t)runs * one) { w->bad++; return 0; }
    for (int i = 0; i < runs; i++) { uint32_t k = b[RBS_HEAD + (size_t)i * one]; if (!k) { w->bad++; return 0; } sum += k; }
    if (sum != count || !first || first >= RBS_FRAMES || count >= RBS_FRAMES - first || end >= RBS_FRAMES || (end && first + count - 1 > end) ||
        first > w->have + 1 + RBS_WINDOW || (w->end && end && end != w->end)) { w->bad++; return 0; }
    uint32_t f = first;
    for (int i = 0; i < runs; i++) {
        const uint8_t *r = b + RBS_HEAD + (size_t)i * one;
        for (uint32_t k = 0; k < r[0]; k++, f++) {
            if (w->here[f]) { w->dup++; continue; }   /* (the first copy stands) */
            for (int p = 0; p < w->n; p++) w->pads[(size_t)f * RBS_PLAYERS + p] = get_pad(r + 1 + p * RBN_PAD_BYTES);
            w->here[f] = 1;
        }
    }
    while (w->have + 1 < RBS_FRAMES && w->here[w->have + 1]) w->have++;
    if (end && end >= w->have) w->end = end;
    uint32_t cf = get32(b + 20);
    if (cf) w->check[cf / 30 % RBS_CHECKS] = (RbsCheck){cf, get32(b + 24)};
    return 1;
}
size_t rbs_watch_ack(const RbsWatch *w, uint8_t *b, size_t cap) {
    if (cap < RBS_ACK_BYTES || !w->match) return 0;
    memset(b, 0, RBS_ACK_BYTES); b[0] = RBS_MSG_ACK;
    put32(b + 4, w->match); put32(b + 8, w->have); put32(b + 12, w->played);
    return RBS_ACK_BYTES;
}
int rbs_watch_can(RbsWatch *w, uint32_t frame) {
    if (!frame || (w->end && frame > w->end)) return 0;
    int all = w->end && w->have >= w->end;
    if (!w->open && (all || w->have >= frame - 1 + w->hold)) w->open = 1;
    if (w->open && frame > w->have) { w->open = 0; w->stalls++; }   /* (ran dry: buffered anew, one longer pause instead of many short ones) */
    if (!w->open) return 0;
    if (frame > w->played) w->played = frame;
    return 1;
}
int rbs_watch_get(const RbsWatch *w, int p, uint32_t frame, RbnPad *out) {
    if (p < 0 || p >= w->n || !frame || frame > w->have) return 0;
    *out = w->pads[(size_t)frame * RBS_PLAYERS + p];
    return 1;
}
int rbs_watch_check(const RbsWatch *w, uint32_t frame, uint32_t *hash) {
    const RbsCheck *c = &w->check[frame / 30 % RBS_CHECKS];
    if (!frame || c->frame != frame) return 0;
    *hash = c->hash;
    return 1;
}
int rbs_watch_over(const RbsWatch *w) { return w->end && w->played >= w->end; }
void rbs_watch_free(RbsWatch *w) { free(w->pads); free(w->here); memset(w, 0, sizeof *w); }
