/* Delayed spectating (runtime/hle_rb_spec.c) with the real rollback netcode (hle_rb_net.c), no game. Two players run a toy
 * fight - its state hashed from both pads every frame - over a link that loses, delays and reorders; each rolls back on wrong
 * guesses. Player 1 streams the final pads to watchers over links of their own.
 * usage: rbspectest <seed> <delay> <loss% players> <loss% watchers> <watchers> <hold> [mode]
 * modes: outage (watchers cut off for 8 s), away (one never answers), flip / skip / guess: a deliberate fault, which must FAIL. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "../../runtime/hle_rb_spec.h"
#define FRAMES 5000u
#define TICK 16.6667
#define W 4
static uint64_t mix(uint64_t h, uint64_t v) { h ^= v + 0x9e3779b97f4a7c15ull + (h << 6) + (h >> 2); return h * 0xff51afd7ed558ccdull; }
static uint64_t ph(const RbnPad *p) { uint64_t h = mix(p->buttons, (uint16_t)p->lx | (uint64_t)(uint16_t)p->ly << 16); h = mix(h, (uint16_t)p->rx | (uint64_t)(uint16_t)p->ry << 16); return mix(h, (uint16_t)p->lt | (uint64_t)(uint16_t)p->rt << 16); }
typedef struct Rng { uint32_t s; } Rng;
static uint32_t rnd(Rng *r) { r->s ^= r->s << 13; r->s ^= r->s >> 17; r->s ^= r->s << 5; return r->s >> 4; }
static uint64_t seed;
static RbnPad raw(int who, uint32_t f) {
    uint64_t h = mix(mix(seed, (uint64_t)who + 1), f / (uint32_t)(3 + who * 4)); RbnPad p; memset(&p, 0, sizeof p);
    p.buttons = h & 0xFFF; p.lx = (int16_t)(h >> 16); p.ly = (int16_t)(h >> 24); p.rx = (h >> 40) % 4 ? 0 : (int16_t)(h >> 32); p.lt = (h >> 50) & 1 ? 30000 : 0;
    return p;
}
typedef struct Pkt { int to; double at; size_t len; uint8_t b[RBN_MSG_MAX > RBS_MSG_MAX ? RBN_MSG_MAX : RBS_MSG_MAX]; } Pkt;
typedef struct Link { Pkt *q; int n, cap; Rng r; int loss, lag, jit; } Link;
static void post(Link *l, int to, double now, const uint8_t *b, size_t len) {
    if ((int)(rnd(&l->r) % 100) < l->loss) return;
    int copies = rnd(&l->r) % 50 ? 1 : 2;   /* (now and then a datagram comes twice) */
    double at = now + l->lag + rnd(&l->r) % (l->jit + 1);
    while (copies--) {
        if (l->n == l->cap) { l->cap = l->cap ? l->cap * 2 : 256; l->q = realloc(l->q, (size_t)l->cap * sizeof *l->q); }
        Pkt *p = &l->q[l->n++]; p->to = to; p->at = at + copies * 9; p->len = len; memcpy(p->b, b, len);
    }
}
static int get(Link *l, int to, double now, Pkt *out) {
    for (int i = 0; i < l->n; i++) if (l->q[i].to == to && l->q[i].at <= now) { *out = l->q[i]; l->q[i] = l->q[--l->n]; return 1; }
    return 0;
}
typedef struct Peer { void *net; uint32_t cur; uint64_t st[RBN_RING], fin[FRAMES + 2]; uint32_t nfin, acked, heard; long rb, stall; } Peer;
static Peer P[2]; static size_t nsize;
static uint64_t log_players = 1;   /* (everything the players did, hashed: must be the same with and without watchers) */
static uint64_t run(Peer *p, uint32_t f) { uint64_t s = f > 1 ? p->st[(f - 1) % RBN_RING] : 77; for (int k = 0; k < 2; k++) { RbnPad a = rbn_get(k, f, NULL); s = mix(s, ph(&a)); } return p->st[f % RBN_RING] = s; }
static int fail(const char *what, long a, long b) { printf("FAIL: %s (%ld, %ld)\n", what, a, b); return 1; }
int main(int argc, char **argv) {
    if (argc < 7) return 2;
    seed = strtoull(argv[1], NULL, 0); int delay = atoi(argv[2]), nw = atoi(argv[5]); uint32_t hold = (uint32_t)atoi(argv[6]); const char *mode = argc > 7 ? argv[7] : "";
    if (nw > W) return 2;
    Link lp = {0}, lw = {0};
    lp.r.s = (uint32_t)seed * 2654435761u | 1; lp.loss = atoi(argv[3]); lp.lag = 25; lp.jit = 45;
    lw.r.s = (uint32_t)seed * 1597334677u | 1; lw.loss = atoi(argv[4]); lw.lag = 40; lw.jit = 120;
    for (int i = 0; i < 2; i++) { rbn_state(&nsize); P[i].net = malloc(nsize); rbn_reset(2, i, delay); memcpy(P[i].net, rbn_state(&nsize), nsize); }
    static RbsHost H; static RbsCursor C[W]; static RbsWatch S[W]; static uint64_t ws[W]; long wchecks = 0;
    if (!rbs_host_begin(&H, (uint32_t)seed | 1, 2)) return fail("host begin", 0, 0);
    for (int w = 0; w < nw; w++) { if (!rbs_watch_begin(&S[w], (uint32_t)seed | 1, 2, hold)) return fail("watch begin", w, 0); ws[w] = 77; }
    double players_done = 0, watch_done = 0; long max_lag = 0;
    for (int t = 0; t < 40000; t++) {
        double now = t * TICK; int busy = 0;
        for (int i = 0; i < 2; i++) {
            Peer *p = &P[i]; size_t z; memcpy(rbn_state(&z), p->net, nsize); Pkt k; static RbnMsg m;
            while (get(&lp, i, now, &k)) {
                if (!rbn_parse(k.b, k.len, &m)) return fail("player message", i, 0);
                for (int j = 0; j < m.count; j++) rbn_remote(1 - i, m.first + (uint32_t)j, m.pads[j]);
                if (m.ack[i] > p->acked) p->acked = m.ack[i];
                if (m.frame > p->heard) p->heard = m.frame;
            }
            uint32_t bad = rbn_take_mismatch();
            if (bad && bad <= p->cur) { p->rb++; for (uint32_t f = bad; f <= p->cur; f++) run(p, f); }
            if (p->cur < FRAMES) {
                if (rbn_can_run(p->cur + 1)) { p->cur++; rbn_local(p->cur, raw(i, p->cur)); run(p, p->cur); } else p->stall++;
                busy = 1;
            }
            uint32_t c = rbn_confirmed(); if (c > p->cur) c = p->cur;
            while (p->nfin < c) { p->nfin++; p->fin[p->nfin] = p->st[p->nfin % RBN_RING];
                if (i == 0) { RbnPad a[2] = {rbn_get(0, p->nfin, NULL), rbn_get(1, p->nfin, NULL)};
                    if (!strcmp(mode, "flip") && p->nfin == 3000) a[1].buttons ^= 1;
                    if (!strcmp(mode, "skip") && p->nfin > 3000) { a[0] = raw(0, 1); }
                    if (!rbs_host_put(&H, p->nfin, a)) return fail("history", p->nfin, H.have);
                    if (p->nfin % 30 == 0) rbs_host_check(&H, p->nfin, (uint32_t)p->fin[p->nfin]); } }
            if (i == 0 && p->nfin == FRAMES) rbs_host_end(&H, FRAMES);
            if (p->nfin < FRAMES || P[1 - i].nfin < FRAMES) busy = 1;
            memset(&m, 0, sizeof m); m.type = RBN_MSG_PADS; m.player = i; m.first = p->acked + 1; m.frame = p->cur; m.ack[1 - i] = rbn_remote_newest(1 - i); m.heard[1 - i] = p->heard;
            for (uint32_t f = m.first; f <= rbn_local_newest() && m.count < RBN_MAX_PADS; f++) rbn_local_get(f, &m.pads[m.count++]);
            uint8_t b[RBN_MSG_MAX]; size_t len = rbn_build(b, sizeof b, &m); if (len) post(&lp, 1 - i, now, b, len);
            if (!players_done) log_players = mix(mix(log_players, p->cur), mix((uint64_t)p->rb, mix((uint64_t)p->stall, p->st[p->cur % RBN_RING])));
            memcpy(p->net, rbn_state(&z), nsize);
        }
        if (!busy && !players_done) players_done = now;
        int open = 0;
        for (int w = 0; w < nw; w++) {
            int cut = !strcmp(mode, "outage") && now > 30000 && now < 38000, away = !strcmp(mode, "away") && w == 0;
            Pkt k; uint8_t b[RBS_MSG_MAX]; size_t len;
            while (get(&lw, 100 + w, now, &k)) if (!rbs_host_ack(&H, &C[w], now, k.b, k.len) && k.len != RBS_ACK_BYTES) return fail("ack", w, 0);
            for (int j = 0; j < 3 && (len = rbs_host_next(&H, &C[w], now, b, sizeof b)) > 0; j++) { if (!cut && !away) post(&lw, w, now, b, len); }
            if (away) continue;
            while (get(&lw, w, now, &k)) if (!cut) rbs_watch_take(&S[w], k.b, k.len);
            if (S[w].bad) return fail("a good message refused", w, (long)S[w].bad);
            uint32_t f = S[w].played + 1;
            if (rbs_watch_can(&S[w], f)) {
                for (int q = 0; q < 2; q++) { RbnPad a; if (!rbs_watch_get(&S[w], q, f, &a)) return fail("ran without a pad", f, q); if (!strcmp(mode, "guess") && f == 2000 && q) a.lx ^= 64; ws[w] = mix(ws[w], ph(&a)); }
                if (P[0].nfin < f) return fail("the watcher ran a frame that was not final", f, P[0].nfin);
                if (ws[w] != P[0].fin[f]) return fail("the watcher's fight differs at frame", f, w);
                uint32_t h; if (rbs_watch_check(&S[w], f, &h)) { wchecks++; if (h != (uint32_t)ws[w]) return fail("hash", f, w); }
                if ((long)(P[0].cur - f) > max_lag) max_lag = (long)(P[0].cur - f);
            }
            if (!cut && t % 4 == 0 && (len = rbs_watch_ack(&S[w], b, sizeof b))) post(&lw, 100 + w, now, b, len);
            if (!rbs_watch_over(&S[w]) || !rbs_host_done(&H, &C[w])) open = 1;
        }
        if (!busy && !open) { watch_done = now; break; }
    }
    if (!players_done) return fail("the players did not finish", P[0].nfin, P[1].nfin);
    for (uint32_t f = 1; f <= FRAMES; f++) if (P[0].fin[f] != P[1].fin[f]) return fail("the players differ", f, 0);
    if (nw && !watch_done) return fail("a watcher did not finish", S[nw - 1].played, S[nw - 1].have);
    long stalls = 0, again = 0; long long bytes = 0; for (int w = 0; w < nw; w++) { stalls += (long)S[w].stalls; again += (long)C[w].again; bytes += C[w].bytes; }
    printf("PASS players %016llx rollbacks %ld stalls %ld | watchers %d: hashes %ld, longest behind %.1f s, pauses %ld, resends %ld, %.1f kB/s each, done %.1f s after the players\n",
           (unsigned long long)log_players, P[0].rb + P[1].rb, P[0].stall + P[1].stall, nw, wchecks, max_lag / 60.0, stalls, again, nw ? bytes / 1000.0 / nw / (watch_done / 1000) : 0, nw ? (watch_done - players_done) / 1000 : 0);
    rbs_host_free(&H); for (int w = 0; w < nw; w++) rbs_watch_free(&S[w]);
    for (int i = 0; i < 2; i++) free(P[i].net);
    free(lp.q); free(lw.q);
    return 0;
}
