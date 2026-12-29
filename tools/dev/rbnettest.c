/* Rollback netplay's netcode, runtime/hle_rb_net.c, alone (from Piaka11's WindowSmash PR #103, GPL-3.0).
 * M5: rb_net.c alone. Two peers run a toy fight (a state hashed from both pads each frame) over a
 * link that drops, delays and reorders messages; each rolls back on its wrong guesses. Passes when
 * both peers' confirmed states agree frame by frame, equal a run with every pad known, and no
 * rollback reached back further than RBN_MAX_BACK.
 * M7: up to 4 peers (argv[3]), as the game will play 3+: each sends to the host (peer A, player 1) only,
 * and the host passes every other peer's messages on to the rest (as received: the same bytes, again
 * lost, delayed and reordered on the way). Usage: rbnettest <delay> [-|slow|norollback|leave] [players].
 * Built and run by tests/test_rb_net.py (clang-cl on Windows, clang elsewhere; no game):
 *   clang-cl /nologo /O2 tools\dev\rbnettest.c runtime\hle_rb_net.c /Febuild\rbnettest.exe */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "../../runtime/hle_rb_net.h"
#ifdef _WIN32
static void rb_setenv(const char *k, const char *v) { char t[128]; snprintf(t, sizeof t, "%s=%s", k, v); _putenv(t); }
#else
static void rb_setenv(const char *k, const char *v) { setenv(k, v, 1); }
#endif

#define FRAMES 4000
#define TICKS 6000

static uint64_t mix(uint64_t h, uint64_t v) { h ^= v + 0x9e3779b97f4a7c15ull + (h << 6) + (h >> 2); return h * 0xff51afd7ed558ccdull; }
static uint64_t pad_hash(const RbnPad *p) { return mix(mix(p->buttons, (uint16_t)p->lx | (uint64_t)(uint16_t)p->ly << 16), (uint16_t)p->lt); }
static uint32_t rnd_state = 12345;
static uint32_t rnd(void) { rnd_state = rnd_state * 1664525u + 1013904223u; return rnd_state >> 8; }

/* what a player holds when it reads its pad at frame f: changes every few frames, sticks often in the rest zone */
static RbnPad read_pad(int who, uint32_t f) {
    uint64_t h = mix(who + 1, f / (uint32_t)(4 + who * 3));
    RbnPad p = {0};
    p.buttons = h & 0x1f;
    p.lx = (int16_t)((h >> 8) % 3 == 0 ? (int)((h >> 16) % 1200) - 600 : (int)((h >> 16) % 65535) - 32767);   /* (noise within the rest zone: no rollback) */
    p.ly = (int16_t)((int)((h >> 32) % 65535) - 32767);
    p.lt = (int16_t)((h >> 48) & 1 ? 30000 : 100);
    return p;
}

typedef struct Msg { int to, at; uint8_t bytes[RBN_MSG_MAX]; size_t len; } Msg;
static Msg *link_q; static int nlink, link_cap;

#define TP 4   /* (players at most in the test) */
typedef struct Peer {
    int who, start;            /* player index; the tick it starts at */
    void *net;                 /* its rb_net session */
    uint32_t cur;              /* the last frame run */
    uint64_t state[RBN_RING];  /* the state after each frame (by frame & mask) */
    uint64_t final[FRAMES + 64];   /* the state after each confirmed frame */
    uint32_t final_n;
    uint32_t acked_by[TP];     /* the newest frame of ours each player has all of */
    uint32_t heard[TP];        /* the newest frame each player said it was running */
    uint64_t peer_check[TP][FRAMES + 64]; uint8_t has_check[TP][FRAMES + 64];
    RbnPad used_local[FRAMES + 64];   /* the pad our player has at each frame (after the delay) */
    long rollbacks, rerun, waits, stalls, max_back, desyncs, checks, relayed;
} Peer;
static Peer peers[TP];
static int np = 2;     /* (players) */
static int sabotage;   /* (argv[2] "norollback": wrong guesses kept, the test must FAIL) */
static int slow;       /* (argv[2] "slow", M6: B misses one tick in 6 for the first half, as a PC at ~20 ms a frame) */
/* (argv[2] "leave", v0.9.2: the last player stops at LEAVE_T; the host, LEAVE_QUIET ticks without its pads, cuts it off
 * at the newest it has and tells the others (a LEFT 1..6 ticks on); those left must stay the same as each other) */
#define LEAVE_T 2000
#define LEAVE_QUIET 60
static int leave, left_cut, left_heard_t;
static int left_told_at[TP];
static long long msg_bytes, msg_pads, msgs;   /* (M6: PADS sizes, runs against 20 bytes a pad) */
static size_t net_size;

static void use(Peer *p) { size_t n; memcpy(rbn_state(&n), p->net, net_size); }
static void keep(Peer *p) { size_t n; memcpy(p->net, rbn_state(&n), net_size); }

static uint64_t step(Peer *p, uint32_t f) {
    uint64_t s = f > 1 ? p->state[(f - 1) & (RBN_RING - 1)] : 0x1234;
    for (int k = 0; k < np; k++) { RbnPad a = rbn_get(k, f, NULL); s = mix(s, pad_hash(&a)); }
    return s;
}
/* a message on its way: lost 1 in 10, else there 1..6 ticks on (so out of order too) */
static void post(int to, int t, const uint8_t *bytes, size_t len) {
    if (!(rnd() % 10)) return;
    if (nlink == link_cap) link_q = realloc(link_q, sizeof *link_q * (link_cap = link_cap ? link_cap * 2 : 256));
    Msg *q = &link_q[nlink++];
    memcpy(q->bytes, bytes, len); q->len = len;
    q->to = to; q->at = t + 1 + (int)(rnd() % 6);
}

static void tick(Peer *p, int t) {
    use(p);
    /* the messages that arrived */
    for (int i = 0; i < nlink;) {
        if (link_q[i].to != p->who || link_q[i].at > t) { i++; continue; }
        static RbnMsg m;
        Msg got = link_q[i];
        link_q[i] = link_q[--nlink];
        if (!rbn_parse(got.bytes, got.len, &m)) { fprintf(stderr, "FAIL: a message did not parse\n"); exit(1); }
        int j = m.player;
        if (j == p->who || j >= np) { fprintf(stderr, "FAIL: a message from player %d at player %d\n", j, p->who); exit(1); }
        if (p->who == 0) for (int k = 1; k < np; k++) if (k != j) { post(k, t, got.bytes, got.len); p->relayed++; }   /* (the host passes it on) */
        for (int k = 0; k < m.count; k++) rbn_remote(j, m.first + (uint32_t)k, m.pads[k]);
        if (m.ack[p->who] > p->acked_by[j]) p->acked_by[j] = m.ack[p->who];
        if (m.frame > p->heard[j]) p->heard[j] = m.frame;
        if (m.check_frame && m.check_frame < FRAMES + 64) { p->peer_check[j][m.check_frame] = m.check; p->has_check[j][m.check_frame] = 1; }
        /* (each side's advantage as each measures it, late alike: the difference cancels the trip) */
        rbn_sync_sample(j, (int32_t)p->cur - (int32_t)(p->heard[j] + 2), (int32_t)m.frame - (int32_t)(m.heard[p->who] + 2));
    }
    /* (leave: the host gives up on the last player once it has been quiet; the others hear so a little later) */
    int lp = np - 1;
    if (leave && p->who == 0 && !left_cut) {
        if (rbn_remote_newest(lp) > (uint32_t)left_heard_t) { left_heard_t = (int)rbn_remote_newest(lp); left_told_at[0] = t; }
        else if (t >= LEAVE_T && t - left_told_at[0] > LEAVE_QUIET) {
            left_cut = (int)rbn_remote_newest(lp); rbn_gone(lp, (uint32_t)left_cut, p->cur);
            for (int k = 1; k < lp; k++) left_told_at[k] = t + 1 + (int)(rnd() % 6);
        }
    } else if (leave && left_cut && p->who != 0 && p->who != lp && left_told_at[p->who] && t >= left_told_at[p->who]) {
        rbn_gone(lp, (uint32_t)left_cut, p->cur); left_told_at[p->who] = 0;
    }
    /* a wrong guess: back to before it, run again */
    uint32_t m = rbn_take_mismatch();
    if (m && !leave) {   /* (rbn_wrong names that frame, and the player whose guess it was) */
        int w = 0;
        for (int j = 0; j < np; j++) w += rbn_wrong(j, m);
        if (!w || rbn_wrong(p->who, m)) { fprintf(stderr, "FAIL: frame %u ran on a wrong guess, and rbn_wrong does not say so\n", m); exit(1); }
    }
    if (m && m <= p->cur && !sabotage) {
        long back = (long)(p->cur - m + 1);
        if (back > p->max_back) p->max_back = back;
        p->rollbacks++;
        for (uint32_t f = m; f <= p->cur; f++) { p->state[f & (RBN_RING - 1)] = step(p, f); p->rerun++; }
    }
    /* the next frame, unless waiting for the peer to catch up or too far past its pads */
    uint32_t next = p->cur + 1;
    if (next <= FRAMES) {
        if (rbn_sync_wait(next)) p->waits++;
        else if (!rbn_can_run(next)) p->stalls++;
        else {
            p->used_local[next] = rbn_local(next, read_pad(p->who, next));
            p->state[next & (RBN_RING - 1)] = step(p, next);
            p->cur = next;
        }
    }
    /* frames now final: kept, and checked against the peer's hash */
    uint32_t c = rbn_confirmed();
    if (c > p->cur) c = p->cur;
    while (p->final_n < c) { p->final_n++; p->final[p->final_n] = p->state[p->final_n & (RBN_RING - 1)]; }
    for (int j = 0; j < np; j++)
        for (uint32_t f = 1; f <= p->final_n; f++)
            if (p->has_check[j][f] && rbn_gone_after(j) && f > rbn_gone_after(j)) p->has_check[j][f] = 0;   /* (past a gone player's cutoff) */
            else if (p->has_check[j][f]) { p->checks++; if ((uint32_t)p->final[f] != p->peer_check[j][f]) p->desyncs++; p->has_check[j][f] = 0; }
    /* our pads some player hasn't got (from the oldest any lacks, every time: messages get lost), our frame, what we
     * have of each, and our hash */
    static RbnMsg out;
    memset(&out, 0, sizeof out);
    out.type = RBN_MSG_PADS; out.player = p->who;
    uint32_t low = ~0u;
    for (int j = 0; j < np; j++) if (j != p->who && p->acked_by[j] < low && !rbn_gone_after(j)) low = p->acked_by[j];
    out.first = low + 1;
    for (uint32_t f = out.first; f <= rbn_local_newest() && out.count < RBN_MAX_PADS; f++) rbn_local_get(f, &out.pads[out.count++]);
    for (int j = 0; j < np; j++) if (j != p->who) { out.ack[j] = rbn_remote_newest(j); out.heard[j] = p->heard[j]; }
    out.frame = p->cur;
    if (p->final_n) { out.check_frame = p->final_n; out.check = (uint32_t)p->final[p->final_n]; }
    static uint8_t bytes[RBN_MSG_MAX];
    size_t len = rbn_build(bytes, sizeof bytes, &out);
    if (!len) { fprintf(stderr, "FAIL: a message did not build\n"); exit(1); }
    msg_bytes += (long long)len; msg_pads += out.count; msgs++;
    if (p->who == 0) { for (int k = 1; k < np; k++) post(k, t, bytes, len); }   /* (the host: to everyone) */
    else post(0, t, bytes, len);                                               /* (the others: to the host) */
    keep(p);
}

int main(int argc, char **argv) {
    int d = argc > 1 ? atoi(argv[1]) : 2;
    {   /* HELLO: built and parsed back the same; a wrong length is refused */
        RbnHello h = {1, RBN_VERSION, 1, 3, 0x0123456789abcdefull, 0x1122334455667788ull, 0x99aabbccddeeff00ull, 123456}, g;
        uint8_t b[RBN_HELLO_BYTES];
        size_t n = rbn_hello_build(b, sizeof b, &h);
        if (n != RBN_HELLO_BYTES || !rbn_hello_parse(b, n, &g) || g.player != 1 || g.version != RBN_VERSION || !g.agreed || g.seed != h.seed ||
            g.input_delay != 3 || g.t != h.t || g.echo != h.echo || g.hold != h.hold ||
            rbn_hello_parse(b, n - 1, &g)) { fprintf(stderr, "FAIL: HELLO round trip\n"); return 1; }
        /* (the ping overlay: how player 1 chose its delay, byte 7; 0 - an older game's - and anything else read as not said) */
        if (g.delay_how != 0) { fprintf(stderr, "FAIL: a HELLO without a delay's how\n"); return 1; }
        for (int how = 0; how <= 3; how++) {
            int want = how <= 2 ? how : 0;
            h.delay_how = how;
            n = rbn_hello_build(b, sizeof b, &h);
            if (n != RBN_HELLO_BYTES || b[7] != want || !rbn_hello_parse(b, n, &g) || g.delay_how != want || g.input_delay != 3) {
                fprintf(stderr, "FAIL: HELLO delay how %d\n", how); return 1;
            }
            b[7] = (uint8_t)(how + 5);
            if (!rbn_hello_parse(b, n, &g) || g.delay_how != 0) { fprintf(stderr, "FAIL: a HELLO with byte 7 = %d\n", how + 5); return 1; }
        }
        h.delay_how = 0;
        /* (Host/Join: a joiner with no number yet, its join id in the seed; the host's answer saying its number) */
        RbnHello j = {-1, RBN_VERSION, 0, 0, 0xfeedfacecafebeefull}, k;
        n = rbn_hello_build(b, sizeof b, &j);
        if (n != RBN_HELLO_BYTES || b[1] != 0xFF || !rbn_hello_parse(b, n, &k) || k.player != -1 || k.seed != j.seed || k.assign) {
            fprintf(stderr, "FAIL: a joiner's HELLO round trip\n"); return 1;
        }
        RbnHello a = {0, RBN_VERSION, 0, 0, 0}; a.players = 4; a.assign = 3;
        n = rbn_hello_build(b, sizeof b, &a);
        if (!n || !rbn_hello_parse(b, n, &k) || k.player != 0 || k.players != 4 || k.assign != 3) { fprintf(stderr, "FAIL: the host's assigning HELLO round trip\n"); return 1; }
        RbnHello bad = {-2, RBN_VERSION};
        if (rbn_hello_build(b, sizeof b, &bad)) { fprintf(stderr, "FAIL: a HELLO from player -2 built\n"); return 1; }
        /* (a version 1 hello, 16 bytes: read far enough to tell its version) */
        uint8_t old[16] = {RBN_MSG_HELLO, 0, 1, 0};
        if (!rbn_hello_parse(old, sizeof old, &g) || g.version != 1) { fprintf(stderr, "FAIL: a version 1 HELLO not told apart\n"); return 1; }
    }
    {   /* the delay from the round trip: 1 on a home network, one more each 30 ms rounded, at most 8 */
        static const struct { double rtt; int d; } k[] = {{0, 1}, {3, 1}, {14.9, 1}, {15, 2}, {44.9, 2}, {45, 3}, {48, 3}, {74.9, 3}, {75, 4}, {105, 5}, {165, 7}, {900, 8}, {-1, 1}};
        for (unsigned i = 0; i < sizeof k / sizeof *k; i++)
            if (rbn_delay_for_rtt(k[i].rtt) != k[i].d) { fprintf(stderr, "FAIL: delay for %.1f ms is %d, not %d\n", k[i].rtt, rbn_delay_for_rtt(k[i].rtt), k[i].d); return 1; }
        /* (SSBU_RB_AUTO_DELAY_V2=0, as 0.5.3: under 15 ms 1; else the one-way trip in frames less two, from 2 to 9) */
        static const struct { double rtt; int d; } o[] = {{0, 1}, {14.9, 1}, {15, 2}, {30, 2}, {40, 2}, {50, 2}, {83, 2}, {84, 2}, {100, 2}, {116, 2}, {149, 2}, {150, 3},
                                                          {199, 4}, {200, 4}, {240, 5}, {283, 6}, {300, 7}, {366, 9}, {900, 9}, {-1, 1}};
        rb_setenv("SSBU_RB_AUTO_DELAY_V2", "0");
        for (unsigned i = 0; i < sizeof o / sizeof *o; i++)
            if (rbn_online_delay_for_rtt(o[i].rtt) != o[i].d) { fprintf(stderr, "FAIL: online delay (V2 off) for %.1f ms is %d, not %d\n", o[i].rtt, rbn_online_delay_for_rtt(o[i].rtt), o[i].d); return 1; }
        /* (the default, SSBU Arena's Auto V2: ceil(RTT / 2 / 16.67 + 0.25) - 1, from 2 to 9; 1 under 15 ms) */
        static const struct { double rtt; int d; } v[] = {{0, 1}, {14.9, 1}, {15, 2}, {60, 2}, {91, 2}, {92, 3}, {100, 3}, {125, 3}, {126, 4}, {150, 4}, {158, 4},
                                                          {159, 5}, {191, 5}, {192, 6}, {200, 6}, {225, 6}, {226, 7}, {258, 7}, {259, 8}, {291, 8}, {292, 9}, {900, 9}, {-1, 1}};
        rb_setenv("SSBU_RB_AUTO_DELAY_V2", "1");
        for (unsigned i = 0; i < sizeof v / sizeof *v; i++)
            if (rbn_online_delay_for_rtt(v[i].rtt) != v[i].d) { fprintf(stderr, "FAIL: online delay (V2) for %.1f ms is %d, not %d\n", v[i].rtt, rbn_online_delay_for_rtt(v[i].rtt), v[i].d); return 1; }
        /* (0.6.0) Auto v5, SSBU Arena's rule: v4 of the covered round trip (46 ms -> 4, 87 -> 5, 132 -> 6, 144+ -> 7) + the rollback
         * cost's 0..2 frames, at least 2, at most 7, never under the 0.5.x rule's delay (old) */
        static const struct { long eff_us; int bump, old, d; } a[] = {{0, 0, 1, 2}, {5000, 0, 1, 2}, {10667, 0, 1, 3}, {46000, 0, 2, 4}, {60000, 0, 2, 4},
            {87000, 0, 2, 5}, {110000, 0, 3, 5}, {132000, 0, 4, 6}, {144000, 0, 4, 7}, {400000, 0, 7, 7}, {46000, 1, 2, 5}, {46000, 2, 2, 6},
            {46000, 3, 2, 6}, {132000, 2, 4, 7}, {5000, 2, 1, 4}, {300000, 0, 9, 9}, {270000, 2, 8, 8}, {60000, -1, 2, 4}};
        rb_setenv("SSBU_RB_AUTO_DELAY_LESS1", "0");   /* (as 0.6.3) */
        for (unsigned i = 0; i < sizeof a / sizeof *a; i++)
            if (rbn_auto_v5_delay(a[i].eff_us, a[i].bump, a[i].old) != a[i].d) { fprintf(stderr, "FAIL: Auto v5 for %ld us, +%d, 0.5.x %d is %d, not %d\n", a[i].eff_us, a[i].bump, a[i].old, rbn_auto_v5_delay(a[i].eff_us, a[i].bump, a[i].old), a[i].d); return 1; }
        for (double rtt = 0; rtt <= 600; rtt += 0.5) {   /* (v5 never under the 0.5.x rule, for a steady ping: eff = the round trip) */
            int old = rbn_online_delay_for_rtt(rtt), d = rbn_auto_v5_delay((long)(rtt * 1000), 0, old);
            if (d < old || d < 2 || (d > 7 && d != old)) { fprintf(stderr, "FAIL: Auto v5 at %.1f ms: %d against the 0.5.x rule's %d\n", rtt, d, old); return 1; }
        }
        /* (0.6.4, the default) one frame less than that at every distance and every cost, never under 2; it never falls as the line gets worse */
        for (int bump = 0; bump <= 2; bump++) for (int us = 0, last = 0; us <= 600000; us += 500) {
            int old = rbn_online_delay_for_rtt(us / 1000.0), was, d;
            rb_setenv("SSBU_RB_AUTO_DELAY_LESS1", "0"); was = rbn_auto_v5_delay(us, bump, old);
            rb_setenv("SSBU_RB_AUTO_DELAY_LESS1", ""); d = rbn_auto_v5_delay(us, bump, old);
            if (d != (was > 2 ? was - 1 : 2) || d < last) { fprintf(stderr, "FAIL: Auto one less at %.1f ms, +%d: %d (was %d, last %d)\n", us / 1000.0, bump, d, was, last); return 1; }
            last = d;
        }
        if (rbn_auto_v5_delay(40000, 0, 2) != 2 || rbn_auto_v5_delay(80000, 0, 2) != 4 || rbn_auto_v5_delay(125000, 0, 3) != 5) { fprintf(stderr, "FAIL: Auto one less at 40 / 80 / 125 ms\n"); return 1; }
    }
    {   /* CHOICE: built and parsed back the same */
        RbnChoice c = {0, 3, 1, 1, 0xc100000000123456ull, {0}}, d;
        for (int k = 0; k < 0x20; k++) c.stage[k] = (uint8_t)(k * 7);
        uint8_t b[RBN_CHOICE_BYTES];
        size_t n = rbn_choice_build(b, sizeof b, &c);
        if (n != RBN_CHOICE_BYTES || !rbn_choice_parse(b, n, &d) || d.player != 0 || d.colour != 3 || !d.has_stage || d.hazards != 1 ||
            d.chara != c.chara || memcmp(d.stage, c.stage, 0x20) || d.has_tag || d.gc || rbn_choice_parse(b, n - 1, &d)) { fprintf(stderr, "FAIL: CHOICE round trip%c", 10); return 1; }
        /* with a name tag: its 0x60 bytes come through, the other flags kept */
        c.has_tag = 1; c.ask = 1; c.gc = 1;
        for (int k = 0; k < RBN_TAG_BYTES; k++) c.tag[k] = (uint8_t)(k * 13 + 1);
        n = rbn_choice_build(b, sizeof b, &c);
        if (n != RBN_CHOICE_BYTES || !rbn_choice_parse(b, n, &d) || !d.has_tag || !d.ask || !d.has_stage || !d.gc || memcmp(d.tag, c.tag, RBN_TAG_BYTES))
            { fprintf(stderr, "FAIL: CHOICE with a name tag%c", 10); return 1; }
    }
    {   /* RULES (streamlining 2): a chunk built and parsed back the same; an ask with no data; a chunk past the blob,
         * or a wrong length, refused */
        static RbnRules r, g;
        static uint8_t b[RBN_RULES_HEAD + RBN_RULES_CHUNK];
        r.player = 0; r.id = 0xa1b2c3d4u; r.total = 0x5ee; r.off = RBN_RULES_CHUNK; r.len = r.total - r.off;   /* (the last chunk) */
        for (int k = 0; k < r.len; k++) r.data[k] = (uint8_t)(k * 13 + 1);
        size_t n = rbn_rules_build(b, sizeof b, &r);
        if (n != RBN_RULES_HEAD + (size_t)r.len || !rbn_rules_parse(b, n, &g) || g.player != 0 || g.ask || g.id != r.id || g.total != r.total ||
            g.off != r.off || g.len != r.len || memcmp(g.data, r.data, (size_t)r.len) || rbn_rules_parse(b, n - 1, &g)) { fprintf(stderr, "FAIL: RULES round trip%c", 10); return 1; }
        RbnRules ask = {2, 1};
        n = rbn_rules_build(b, sizeof b, &ask);
        if (n != RBN_RULES_HEAD || !rbn_rules_parse(b, n, &g) || !g.ask || g.player != 2 || g.len) { fprintf(stderr, "FAIL: a RULES ask%c", 10); return 1; }
        r.off = 0x500;   /* (0x500 + 0x300 > 0x5ee) */
        if (rbn_rules_build(b, sizeof b, &r)) { fprintf(stderr, "FAIL: a RULES chunk past the blob built%c", 10); return 1; }
    }
    {   /* PRE (v0.9.4): built and parsed back the same; a wrong length or a player past the table refused */
        RbnPre a = {3, 0x01020304u}, g;
        uint8_t b[RBN_PRE_BYTES + 1];
        size_t n = rbn_pre_build(b, sizeof b, &a);
        if (n != RBN_PRE_BYTES || !rbn_pre_parse(b, n, &g) || g.player != 3 || g.frames != a.frames || rbn_pre_parse(b, n - 1, &g) ||
            rbn_parse(b, n, &(RbnMsg){0})) { fprintf(stderr, "FAIL: PRE round trip%c", 10); return 1; }
        RbnPre bad = {RBN_PLAYERS, 1};
        if (rbn_pre_build(b, sizeof b, &bad)) { fprintf(stderr, "FAIL: a PRE from player %d built%c", RBN_PLAYERS, 10); return 1; }
    }
    {   /* PADS in runs (M6): 64 pads held alike are one run; a mixed sequence comes back pad for pad; runs that don't
         * add up to the count are refused */
        static RbnMsg m, g;
        static uint8_t b[RBN_MSG_MAX];
        m.type = RBN_MSG_PADS; m.player = 1; m.count = RBN_MAX_PADS; m.first = 100; m.frame = 103;
        for (int k = 0; k < RBN_PLAYERS; k++) { m.ack[k] = 90u + (unsigned)k; m.heard[k] = 200u + (unsigned)k; }
        for (int k = 0; k < m.count; k++) { m.pads[k].buttons = 0x5; m.pads[k].lx = -32767; }
        size_t n = rbn_build(b, sizeof b, &m);
        if (n != RBN_HEAD + RBN_RUN_BYTES || !rbn_parse(b, n, &g) || g.count != m.count || memcmp(g.pads, m.pads, sizeof m.pads)) {
            fprintf(stderr, "FAIL: 64 pads alike are not one run (%zu bytes)%c", n, 10); return 1;
        }
        for (int k = 0; k < m.count; k++) { m.pads[k].buttons = (uint64_t)(k / 5 % 3); m.pads[k].lx = (int16_t)(k % 7 == 0 ? 9000 : 0); }
        n = rbn_build(b, sizeof b, &m);
        if (!n || !rbn_parse(b, n, &g) || g.count != m.count || memcmp(g.pads, m.pads, sizeof m.pads) || g.first != 100 || g.frame != 103 ||
            memcmp(g.ack, m.ack, sizeof m.ack) || memcmp(g.heard, m.heard, sizeof m.heard)) {
            fprintf(stderr, "FAIL: PADS in runs round trip%c", 10); return 1;
        }
        printf("PADS: 64 mixed pads in %d runs, %zu bytes (were %d)\n", b[3], n, RBN_HEAD + RBN_MAX_PADS * RBN_PAD_BYTES);
        b[RBN_HEAD] = (uint8_t)(b[RBN_HEAD] + 1);   /* (the first run one frame longer: more than the count) */
        if (rbn_parse(b, n, &g)) { fprintf(stderr, "FAIL: runs past the count accepted%c", 10); return 1; }
        b[RBN_HEAD] = 0;
        if (rbn_parse(b, n, &g)) { fprintf(stderr, "FAIL: a run of 0 frames accepted%c", 10); return 1; }
        /* (version 14) the behind bit rides in the runs byte: it comes back, and the pads with it */
        for (int bh = 0; bh < 2; bh++) {
            m.behind = bh;
            n = rbn_build(b, sizeof b, &m);
            if (!n || !rbn_parse(b, n, &g) || g.behind != bh || g.count != m.count || memcmp(g.pads, m.pads, sizeof m.pads)) {
                fprintf(stderr, "FAIL: PADS with behind %d round trip%c", bh, 10); return 1;
            }
        }
        m.behind = 0;
    }
    {   /* pace: late past RBN_PACE_LATE_MS; behind once the mean of a full enough span is over RBN_PACE_BEHIND_MS; the verdict */
        RbnPace p; rbn_pace_reset(&p);   /* (behind: the mean of a full enough span over RBN_PACE_BEHIND_MS) */
        for (int k = 0; k < RBN_PACE_SPAN / 2 - 1; k++) rbn_pace_frame(&p, 40);
        if (rbn_pace_behind(&p)) { fprintf(stderr, "FAIL: pace behind before half a span was counted%c", 10); return 1; }
        rbn_pace_frame(&p, 40);
        if (!rbn_pace_behind(&p)) { fprintf(stderr, "FAIL: pace not behind with every frame late%c", 10); return 1; }
        for (int k = 0; k < RBN_PACE_SPAN; k++) rbn_pace_frame(&p, k % 2 ? 19 : 14.5);   /* (half late, mean 16.75: a healthy PC at the frame period) */
        if (rbn_pace_behind(&p) || p.nlate != RBN_PACE_SPAN / 2) { fprintf(stderr, "FAIL: pace behind at half late, mean on the period (%d)%c", p.nlate, 10); return 1; }
        for (int k = 0; k < RBN_PACE_SPAN; k++) rbn_pace_frame(&p, k % 2 ? 22 : 16.7);   /* (mean 19.35: slow) */
        if (!rbn_pace_behind(&p)) { fprintf(stderr, "FAIL: pace not behind at a mean of 19 ms%c", 10); return 1; }
        for (int k = 0; k < RBN_PACE_SPAN; k++) rbn_pace_frame(&p, k == 7 ? 900 : 15);   /* (one stall, clamped: the mean stays under) */
        if (rbn_pace_behind(&p)) { fprintf(stderr, "FAIL: pace behind after one stall%c", 10); return 1; }
        for (int k = 0; k < RBN_PACE_SPAN; k++) rbn_pace_frame(&p, RBN_PACE_FRAME_MS + 1.0);   /* (a frame's jitter is on time) */
        if (rbn_pace_behind(&p) || p.nlate) { fprintf(stderr, "FAIL: pace late within the margin%c", 10); return 1; }
        for (int k = 0; k < RBN_PACE_SPAN; k++) rbn_pace_frame(&p, 24.3);   /* (the one-PC slow window) */
        if (!rbn_pace_behind(&p)) { fprintf(stderr, "FAIL: pace not behind at 24 ms%c", 10); return 1; }
        if (rbn_pace_verdict(0.9, 0, 0.6, 0) != RBN_VERDICT_OURS || rbn_pace_verdict(0, 0.9, 0.6, 0) != RBN_VERDICT_PEER ||
            rbn_pace_verdict(0.5, 0.5, 0.6, 0) != RBN_VERDICT_BOTH || rbn_pace_verdict(0.1, 0.1, 0.5, 0.1) != RBN_VERDICT_LINK ||
            rbn_pace_verdict(0.1, 0.1, 0.5, 0.4) != RBN_VERDICT_CATCH || rbn_pace_verdict(0.9, 0, 0.5, 0.4) != RBN_VERDICT_OURS ||
            rbn_pace_verdict(0.1, 0.1, 0.99, 0.4) != RBN_VERDICT_FULL ||
            rbn_pace_verdict(0.9, 0, 0.99, 0) != RBN_VERDICT_FULL || rbn_pace_verdict(0, 0.9, 0.96, 0) != RBN_VERDICT_FULL) { fprintf(stderr, "FAIL: pace verdicts%c", 10); return 1; }
        printf("pace: late, behind and verdicts as expected\n");
    }
    {   /* the time sync's fractional slowing (rbn_sync_extra_ms): a game 2 frames ahead gives back half its lead over the next
         * RBN_TS_EVERY frames, a game behind does nothing, one within 2 ms does nothing, and the samples' outliers don't count */
        static const struct { int32_t diff, outlier; double want; } cases[] = {
            {4, 0, 2 * 1000.0 / 60 / 2 / RBN_TS_EVERY}, {-4, 0, 0}, {0, 0, 0}, {4, 60, 2 * 1000.0 / 60 / 2 / RBN_TS_EVERY}, {40, 0, RBN_TS_MAX_MS}};
        for (size_t k = 0; k < sizeof cases / sizeof cases[0]; k++) {
            rbn_reset(2, 0, 2); rbn_sync_reset();
            for (int i = 0; i < 30; i++) rbn_sync_sample(1, cases[k].diff + (i == 7 ? cases[k].outlier : 0), 0);
            double total = 0, first = rbn_sync_extra_ms(RBN_TS_EVERY, 1000.0 / 60);
            total += first;
            for (uint32_t f = RBN_TS_EVERY + 1; f < 2 * RBN_TS_EVERY; f++) total += rbn_sync_extra_ms(f, 1000.0 / 60);
            if (first < cases[k].want - 1e-6 || first > cases[k].want + 1e-6 || (cases[k].want > 0 && total < first * (RBN_TS_EVERY - 1))) {
                fprintf(stderr, "FAIL: time sync case %zu: %.4f ms a frame (want %.4f), %.2f ms in all%c", k, first, cases[k].want, total, 10); return 1;
            }
        }
        printf("time sync: a game ahead slowed by fractions of a frame, one behind or level not at all\n");
        rbn_reset(2, 0, 2); rbn_sync_reset();
    }
    {   /* the stick hysteresis (rbn_local): a stick wavering by less than RBN_HYST sends the same value; the middle at once */
        rbn_reset(2, 0, 0);
        int16_t in[] = {10000, 10200, 9800, 10500, 11000, 300, -20000, -19900, 32767};
        int16_t want[] = {10000, 10000, 10000, 10000, 11000, 0, -20000, -20000, 32767};
        for (int i = 0; i < (int)(sizeof in / sizeof in[0]); i++) {
            RbnPad p = {0}; p.lx = in[i];
            RbnPad got = rbn_local((uint32_t)i + 1, p);
            if (got.lx != want[i]) { fprintf(stderr, "FAIL: stick hysteresis at %d: %d, want %d%c", i, got.lx, want[i], 10); return 1; }
        }
        printf("stick hysteresis: small wavers kept at the value sent\n");
        rbn_reset(2, 0, 2);
    }
    {   /* rbn_real_to: known pads are not enough, the frame must have run on them (a pad after the fight's last safe point) */
        RbnPad held = {0}, other = {0}; held.buttons = 1; other.buttons = 2;
        rbn_reset(2, 0, 0);
        for (uint32_t f = 1; f <= 7; f++) { rbn_local(f, held); if (f <= 3) rbn_remote(1, f, held); rbn_get(1, f, NULL); }
        uint32_t a = rbn_real_to();                                               /* 3: the rest guessed */
        rbn_remote(1, 4, held); uint32_t b = rbn_real_to();                       /* 4: the guess was right */
        rbn_remote(1, 5, other); rbn_remote(1, 6, other); rbn_remote(1, 7, other);
        uint32_t c = rbn_real_to(), k = rbn_confirmed();                          /* 4: every pad known, 5 ran on a wrong guess */
        uint32_t m = rbn_take_mismatch(), d = rbn_real_to();                      /* 7: taken, to be run again */
        rbn_put_mismatch(m); uint32_t e = rbn_real_to();                          /* 4: put back, not run again */
        if (a != 3 || b != 4 || c != 4 || k != 7 || m != 5 || d != 7 || e != 4) { fprintf(stderr, "FAIL: real to %u %u %u (known %u) %u %u, wrong at %u%c", a, b, c, k, d, e, m, 10); return 1; }
        printf("real pads: a frame that ran on a wrong guess is not final once its pad is known\n");
        rbn_reset(2, 0, 2);
    }
    sabotage = argc > 2 && !strcmp(argv[2], "norollback");
    slow = argc > 2 && !strcmp(argv[2], "slow");
    leave = argc > 2 && !strcmp(argv[2], "leave");
    np = argc > 3 ? atoi(argv[3]) : 2;
    if (np < 2 || np > TP) { fprintf(stderr, "FAIL: 2 to %d players\n", TP); return 1; }
    if (leave && np < 3) { fprintf(stderr, "FAIL: leave needs 3 or 4 players%c", 10); return 1; }
    rbn_state(&net_size);
    for (int i = 0; i < np; i++) {
        peers[i].who = i; peers[i].start = 7 * i;   /* (each starts 7 ticks after the one before: the frame advantage evens it out) */
        peers[i].net = calloc(1, net_size);
        rbn_reset(np, i, d); rbn_sync_reset(); keep(&peers[i]);
    }
    for (int t = 0; t < TICKS; t++)
        for (int i = 0; i < np; i++) if (t >= peers[i].start && !(slow && i == 1 && t < TICKS / 2 && t % 6 == 0) && !(leave && i == np - 1 && t >= LEAVE_T)) tick(&peers[i], t);
    int stay = leave ? np - 1 : np;   /* (the players compared: not one that left) */
    if (leave) {
        if (!left_cut) { fprintf(stderr, "FAIL: the host never gave up on the player that left%c", 10); return 1; }
        Peer *lv = &peers[np - 1];
        use(lv);   /* (its pads sent ahead of the frames it ran, by the input delay: the others played them) */
        for (uint32_t f = lv->cur + 1; f <= (uint32_t)left_cut; f++) rbn_local_get(f, &lv->used_local[f]);
        for (uint32_t f = (uint32_t)left_cut + 1; f <= FRAMES; f++) memset(&lv->used_local[f], 0, sizeof(RbnPad));   /* (none past the cutoff) */
        printf("leave: the last player stopped at tick %d, cut off after frame %d%c", LEAVE_T, left_cut, 10);
    }
    /* a run with every pad known */
    static uint64_t ideal[FRAMES + 1];
    uint64_t s = 0x1234;
    for (uint32_t f = 1; f <= FRAMES; f++) {
        for (int k = 0; k < np; k++) s = mix(s, pad_hash(&peers[k].used_local[f]));
        ideal[f] = s;
    }
    int ok = 1;
    uint32_t n = ~0u;
    for (int i = 0; i < stay; i++) if (peers[i].final_n < n) n = peers[i].final_n;
    for (uint32_t f = 1; f <= n && ok; f++)
        for (int i = 0; i < stay; i++)
            if (peers[i].final[f] != ideal[f]) { fprintf(stderr, "FAIL: frame %u differs at peer %c\n", f, 'A' + i); ok = 0; break; }
    for (int i = 0; i < np; i++) {
        Peer *p = &peers[i];
        printf("peer %c: ran to %u, %u confirmed; %ld rollbacks (%ld frames again, deepest %ld), %ld waits, %ld stalls; %ld hashes checked, %ld differ%s\n",
               'A' + i, p->cur, p->final_n, p->rollbacks, p->rerun, p->max_back, p->waits, p->stalls, p->checks, p->desyncs, i == 0 && np > 2 ? " (the host)" : "");
        if (i < stay && (p->max_back > RBN_MAX_BACK || p->desyncs || p->final_n < FRAMES - 64)) ok = 0;
    }
    if (msgs) printf("messages: %lld, %.1f pads and %.1f bytes each on average (%.1f without runs)\n", msgs, (double)msg_pads / msgs,
                     (double)msg_bytes / msgs, RBN_HEAD + (double)msg_pads / msgs * RBN_PAD_BYTES);
    printf("delay %d%s%s, %d players: %u frames compared with the run with all pads known: %s\n", d, slow ? " (B slow)" : "", leave ? " (the last one leaves)" : "", np, n, ok ? "PASS" : "FAIL");
    return ok ? 0 : 1;
}
