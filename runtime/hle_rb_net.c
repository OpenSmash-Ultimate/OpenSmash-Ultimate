/* Rollback build, M5: the netcode's own part (see rb_net.h). Each table is a ring of RBN_RING
 * entries by frame & (RBN_RING - 1), and every entry keeps its frame number too, so one left from
 * an older lap is never taken for the current frame. */
#include <string.h>
#include <stdlib.h>
#include "hle_rb_net.h"
#include "hle_rb_autodelay.h"   /* (0.6.0: rbn_auto_v5_delay) */

#define MASK (RBN_RING - 1)

typedef struct Remote {
    RbnPad pad[RBN_RING]; uint32_t at[RBN_RING];       /* real pads received */
    RbnPad guess[RBN_RING]; uint32_t guess_at[RBN_RING];   /* the guess a frame ran on, until its real pad comes */
    uint32_t wrong_at[RBN_RING];   /* (the frame whose guess the real pad contradicted: rbn_wrong) */
    uint32_t newest;                                   /* every frame up to this one received */
    uint32_t gone;                                     /* (v0.9.2) gone from the fight after this frame: none from then on, 0: here */
    int gone_none;                                     /* gone before its first pad (cutoff 0; gone is then 1): none of its pads is real */
} Remote;
#define SAMPLES 32
/* everything a session keeps, in one place (rbn_state: the test runs two sessions in one process) */
static struct Net {
    int nplayers, local_player, delay;
    uint32_t mismatch;   /* the earliest frame run on a wrong guess, not yet taken (0: none) */
    uint32_t wrong;      /* the same, but never a frame put back or a resync's (rbn_put_mismatch): for a desync's report */
    RbnPad local_pad[RBN_RING];
    uint32_t local_at[RBN_RING], local_newest;
    Remote remote[RBN_PLAYERS];
    int32_t diff[RBN_PLAYERS][SAMPLES];   /* (frame advantage over each player: local - remote, the newest SAMPLES) */
    int ndiff[RBN_PLAYERS], next_diff[RBN_PLAYERS], owed;
    double ts_extra, ts_gap, ts_base; int ts_left, ts_far;   /* (rbn_sync_extra_ms) */
    struct { uint32_t from, to; double t0, t1; } seen[RBN_PLAYERS];   /* (rbn_sync_peer: each player's frames, by this game's clock) */
    int16_t hyst[4];                        /* (rbn_local: the sticks' last values sent) */
} N;
void *rbn_state(size_t *size) { *size = sizeof N; return &N; }
#define nplayers N.nplayers
#define local_player N.local_player
#define delay N.delay
#define mismatch N.mismatch
#define local_pad N.local_pad
#define local_at N.local_at
#define local_newest N.local_newest
#define remote N.remote
#define diff N.diff
#define ndiff N.ndiff
#define next_diff N.next_diff
#define owed N.owed

void rbn_reset(int n, int local, int d) {
    memset(local_pad, 0, sizeof local_pad); memset(local_at, 0, sizeof local_at); memset(remote, 0, sizeof remote);
    nplayers = n < 1 ? 1 : n > RBN_PLAYERS ? RBN_PLAYERS : n;
    local_player = local;
    delay = d < 0 ? 0 : d > 15 ? 15 : d;
    local_newest = mismatch = N.wrong = 0;
    memset(N.hyst, 0, sizeof N.hyst);
}
int rbn_delay(void) { return delay; }
int rbn_players(void) { return nplayers; }
int rbn_local_player(void) { return local_player; }

static void guessed_wrong(uint32_t frame) {
    if (!mismatch || frame < mismatch) mismatch = frame;
    if (!N.wrong || frame < N.wrong) N.wrong = frame;
}
static int16_t rest(int16_t v) { return v >= -RBN_REST && v <= RBN_REST ? 0 : v; }
RbnPad rbn_rest(RbnPad p) {
    p.lx = rest(p.lx); p.ly = rest(p.ly); p.rx = rest(p.rx); p.ry = rest(p.ry);
    p.lt = p.lt > 0x27FF ? 32767 : 0; p.rt = p.rt > 0x27FF ? 32767 : 0;   /* (the game only asks past 0x27FF: hle_hid.c) */
    return p;
}
int rbn_same(const RbnPad *a, const RbnPad *b) {
    return a->buttons == b->buttons && a->lx == b->lx && a->ly == b->ly && a->rx == b->rx && a->ry == b->ry && a->lt == b->lt && a->rt == b->rt;
}

RbnPad rbn_local(uint32_t frame, RbnPad now) {
    static const RbnPad none;
    uint32_t at = frame + (uint32_t)delay;
    for (uint32_t f = local_newest + 1; f < at; f++) { local_pad[f & MASK] = none; local_at[f & MASK] = f; }   /* the first frames: nothing held */
    if (at > local_newest) {
        /* (a stick held off the middle wavers by a few units frame to frame; each change sent was a wrong guess on the other
         * game - a rollback - though no move came of it. A stick value is kept until it moves more than RBN_HYST, as SSBU
         * Arena's rb_net.c stick_hyst does (GPL-3.0-or-later); the middle and the rims are taken at once. Only this game's
         * own pad: what it plays and what it sends are the same value) */
        RbnPad p = rbn_rest(now);
        int16_t *v[4] = {&p.lx, &p.ly, &p.rx, &p.ry};
        for (int k = 0; k < 4; k++) {
            int16_t x = *v[k];
            if (!x || x >= 32767 || x <= -32767 || abs((int)x - (int)N.hyst[k]) > RBN_HYST) N.hyst[k] = x;
            *v[k] = N.hyst[k];
        }
        local_pad[at & MASK] = p; local_at[at & MASK] = at; local_newest = at;
    }
    return local_at[frame & MASK] == frame ? local_pad[frame & MASK] : none;
}
int rbn_local_get(uint32_t frame, RbnPad *out) {
    if (!frame || frame > local_newest || local_at[frame & MASK] != frame) return 0;
    *out = local_pad[frame & MASK];
    return 1;
}
int rbn_delay_more(int n, int most) {
    for (; n > 0 && delay < most && local_newest; n--) {
        uint32_t f = local_newest + 1;
        local_pad[f & MASK] = local_pad[local_newest & MASK]; local_at[f & MASK] = f;
        local_newest = f; delay++;
    }
    return delay;
}
uint32_t rbn_local_newest(void) { return local_newest; }

long long rbn_miss[5];   /* wrong guesses: buttons; left stick only; right stick only; triggers only; of the sticks', under 2048 apart */
void rbn_remote(int p, uint32_t frame, RbnPad pad) {
    if (p < 0 || p >= nplayers || p == local_player || !frame) return;
    Remote *r = &remote[p];
    if (frame + RBN_RING <= r->newest + 1 || frame > r->newest + RBN_RING) return;   /* outside the ring */
    if (r->at[frame & MASK] == frame) return;   /* (sent again: it already came) */
    if (r->gone && (frame > r->gone || r->gone_none)) return;    /* (past its cutoff: none, on every game alike) */
    pad = rbn_rest(pad);
    r->pad[frame & MASK] = pad; r->at[frame & MASK] = frame;
    while (r->at[(r->newest + 1) & MASK] == r->newest + 1) r->newest++;
    if (r->guess_at[frame & MASK] == frame) {
        const RbnPad *g = &r->guess[frame & MASK];
        if (!rbn_same(g, &pad)) {   /* (a wrong guess, by kind: the report's census of what mispredicts) */
            int d = 0;
            if (g->buttons != pad.buttons) rbn_miss[0]++;
            else if (g->lx != pad.lx || g->ly != pad.ly) { rbn_miss[1]++; d = abs(g->lx - pad.lx) > abs(g->ly - pad.ly) ? abs(g->lx - pad.lx) : abs(g->ly - pad.ly); }
            else if (g->rx != pad.rx || g->ry != pad.ry) { rbn_miss[2]++; d = abs(g->rx - pad.rx) > abs(g->ry - pad.ry) ? abs(g->rx - pad.rx) : abs(g->ry - pad.ry); }
            else rbn_miss[3]++;
            if (d && d < 2048) rbn_miss[4]++;
        }
        if (!rbn_same(&r->guess[frame & MASK], &pad)) { guessed_wrong(frame); r->wrong_at[frame & MASK] = frame; }
        r->guess_at[frame & MASK] = 0;
    }
}
uint32_t rbn_remote_newest(int p) { return p >= 0 && p < nplayers ? remote[p].newest : 0; }

RbnPad rbn_get(int p, uint32_t frame, int *guessed) {
    static const RbnPad none;
    if (guessed) *guessed = 0;
    if (p < 0 || p >= nplayers || !frame) return none;
    if (p == local_player) { RbnPad out = none; rbn_local_get(frame, &out); return out; }
    Remote *r = &remote[p];
    if (r->gone && (frame > r->gone || r->gone_none)) return none;
    if (r->at[frame & MASK] == frame) return r->pad[frame & MASK];
    /* not here yet: the newest real pad before it, held (a re-run of the frame guesses again, maybe better) */
    RbnPad g = none;
    for (uint32_t f = frame - 1; f && f + RBN_RING > frame; f--) if (r->at[f & MASK] == f) { g = r->pad[f & MASK]; break; }
    r->guess[frame & MASK] = g; r->guess_at[frame & MASK] = frame;
    if (guessed) *guessed = 1;
    return g;
}

int rbn_wrong(int p, uint32_t frame) { return p >= 0 && p < nplayers && p != local_player && frame && remote[p].wrong_at[frame & MASK] == frame; }
uint32_t rbn_peek_mismatch(void) { return mismatch; }
uint32_t rbn_take_mismatch(void) { uint32_t m = mismatch; mismatch = 0; return m; }
uint32_t rbn_take_wrong(void) { uint32_t w = N.wrong; N.wrong = 0; return w; }
void rbn_put_mismatch(uint32_t m) { if (m && (!mismatch || m < mismatch)) mismatch = m; }

/* (a gone player's pads are all known once its real ones up to the cutoff came: none after it) */
static uint32_t known_up_to(int p) {
    return remote[p].gone && (remote[p].gone_none || remote[p].newest >= remote[p].gone) ? 0xFFFFFFF0u : remote[p].newest;
}
int rbn_gone_known(int p) { return p >= 0 && p < nplayers && p != local_player && known_up_to(p) == 0xFFFFFFF0u; }
uint32_t rbn_confirmed(void) {
    uint32_t c = local_newest;
    for (int p = 0; p < nplayers; p++) if (p != local_player && known_up_to(p) < c) c = known_up_to(p);
    return c;
}
/* (a pad can come after the fight's last safe point: it is known then, but the frame ran on the guess it contradicts and never runs again) */
uint32_t rbn_real_to(void) {
    uint32_t c = rbn_confirmed();
    return mismatch && mismatch <= c ? mismatch - 1 : c;
}
/* SSBU_RB_MAXBACK=<n> (1..16): how far past a peer's newest pad the game runs before it waits (default RBN_MAX_BACK) */
int rbn_max_back(void) {
    static int max_back = -1;
    if (max_back < 0) { const char *e = getenv("SSBU_RB_MAXBACK"); int v = e && *e ? atoi(e) : 0; max_back = v >= 1 && v <= 16 ? v : RBN_MAX_BACK; }
    return max_back;
}
int rbn_can_run(uint32_t frame) {
    const uint32_t mb = (uint32_t)rbn_max_back();
    for (int p = 0; p < nplayers; p++) if (p != local_player && frame > known_up_to(p) + mb) return 0;
    return 1;
}
void rbn_gone(int p, uint32_t after, uint32_t ran) {
    if (p < 0 || p >= nplayers || p == local_player) return;
    Remote *r = &remote[p];
    /* (after 0: gone before its first pad - a game that never started the fight. That cutoff was taken as 1 before,
     * and then frame 1's pad, which never comes, was waited for without end: 0.5.1's freeze report 683764e5, "player 1
     * is gone from this fight (the host's game never started this fight) after logic frame 1", 1633 times) */
    if (!after) {
        if (r->gone_none) return;
        r->gone_none = 1;
        if (!r->gone) r->gone = 1;
    } else {
        if (r->gone && r->gone <= after) return;   /* (the earliest cutoff heard holds) */
        r->gone = after;
    }
    /* frames past the cutoff this game already ran (up to `ran`) on a guess, or on a real pad that came before it
     * left, other than none: run again */
    static const RbnPad none;
    for (uint32_t f = after + 1; f <= ran && f < after + RBN_RING; f++) {
        int other = 0;
        if (r->guess_at[f & MASK] == f) { other = !rbn_same(&r->guess[f & MASK], &none); r->guess_at[f & MASK] = 0; }
        else if (r->at[f & MASK] == f) other = !rbn_same(&r->pad[f & MASK], &none);
        if (other) guessed_wrong(f);
    }
}
uint32_t rbn_gone_after(int p) { return p >= 0 && p < nplayers ? remote[p].gone : 0; }

/* ---- the wire ---- */
static void put16(uint8_t *p, uint16_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); }
static void put32(uint8_t *p, uint32_t v) { for (int i = 0; i < 4; i++) p[i] = (uint8_t)(v >> 8 * i); }
static void put64(uint8_t *p, uint64_t v) { put32(p, (uint32_t)v); put32(p + 4, (uint32_t)(v >> 32)); }
static uint16_t get16(const uint8_t *p) { return (uint16_t)(p[0] | p[1] << 8); }
static uint32_t get32(const uint8_t *p) { return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24; }
static uint64_t get64(const uint8_t *p) { return get32(p) | (uint64_t)get32(p + 4) << 32; }

size_t rbn_build(uint8_t *b, size_t cap, const RbnMsg *m) {
    if (m->type != RBN_MSG_PADS || m->count < 0 || m->count > RBN_MAX_PADS || m->player < 0 || m->player >= RBN_PLAYERS) return 0;
    if (cap < RBN_HEAD) return 0;
    put32(b + 4, m->first); put32(b + 8, m->frame); put32(b + 12, m->check_frame); put32(b + 16, m->check);
    for (int p = 0; p < RBN_PLAYERS; p++) { put32(b + 20 + 4 * p, m->ack[p]); put32(b + 20 + 4 * RBN_PLAYERS + 4 * p, m->heard[p]); }
    size_t n = RBN_HEAD;
    int runs = 0;
    for (int i = 0; i < m->count;) {
        int k = 1;
        while (i + k < m->count && k < 255 && rbn_same(&m->pads[i], &m->pads[i + k])) k++;
        if (n + RBN_RUN_BYTES > cap) return 0;
        uint8_t *q = b + n;
        const RbnPad *p = &m->pads[i];
        q[0] = (uint8_t)k;
        put64(q + 1, p->buttons);
        put16(q + 9, (uint16_t)p->lx); put16(q + 11, (uint16_t)p->ly); put16(q + 13, (uint16_t)p->rx);
        put16(q + 15, (uint16_t)p->ry); put16(q + 17, (uint16_t)p->lt); put16(q + 19, (uint16_t)p->rt);
        n += RBN_RUN_BYTES; runs++; i += k;
    }
    b[0] = RBN_MSG_PADS; b[1] = (uint8_t)m->player; b[2] = (uint8_t)m->count; b[3] = (uint8_t)(runs | (m->behind ? 0x80 : 0));
    return n;
}
int rbn_parse(const uint8_t *b, size_t len, RbnMsg *m) {
    if (len < RBN_HEAD || b[0] != RBN_MSG_PADS || b[1] >= RBN_PLAYERS || b[2] > RBN_MAX_PADS) return 0;
    int runs = b[3] & 0x7f;
    if (len != RBN_HEAD + (size_t)runs * RBN_RUN_BYTES) return 0;
    m->type = RBN_MSG_PADS; m->player = b[1]; m->count = b[2]; m->behind = b[3] >> 7;
    m->first = get32(b + 4); m->frame = get32(b + 8); m->check_frame = get32(b + 12); m->check = get32(b + 16);
    for (int p = 0; p < RBN_PLAYERS; p++) { m->ack[p] = get32(b + 20 + 4 * p); m->heard[p] = get32(b + 20 + 4 * RBN_PLAYERS + 4 * p); }
    int i = 0;
    for (int r = 0; r < runs; r++) {
        const uint8_t *q = b + RBN_HEAD + (size_t)r * RBN_RUN_BYTES;
        int k = q[0];
        if (!k || i + k > m->count) return 0;   /* (the runs must add up to the count, no more) */
        RbnPad p;
        p.buttons = get64(q + 1);
        p.lx = (int16_t)get16(q + 9); p.ly = (int16_t)get16(q + 11); p.rx = (int16_t)get16(q + 13);
        p.ry = (int16_t)get16(q + 15); p.lt = (int16_t)get16(q + 17); p.rt = (int16_t)get16(q + 19);
        while (k--) m->pads[i++] = p;
    }
    return i == m->count;
}

size_t rbn_hello_build(uint8_t *b, size_t cap, const RbnHello *h) {
    if (cap < RBN_HELLO_BYTES || h->player < -1 || h->player >= RBN_PLAYERS) return 0;   /* (-1: a joiner with no number yet) */
    memset(b, 0, RBN_HELLO_BYTES);
    b[0] = RBN_MSG_HELLO; b[1] = h->player < 0 ? 0xFF : (uint8_t)h->player; b[2] = (uint8_t)h->version; b[3] = (uint8_t)(h->agreed != 0);
    b[4] = (uint8_t)(h->input_delay < 0 ? 0 : h->input_delay > 255 ? 255 : h->input_delay);
    b[5] = (uint8_t)(h->players < 0 ? 0 : h->players > RBN_PLAYERS ? RBN_PLAYERS : h->players);
    b[6] = (uint8_t)(h->assign < 0 ? 0 : h->assign > RBN_PLAYERS ? 0 : h->assign);
    b[7] = (uint8_t)(h->delay_how == 1 || h->delay_how == 2 ? h->delay_how : 0);
    put64(b + 8, h->seed); put64(b + 16, h->t); put64(b + 24, h->echo); put32(b + 32, h->hold);
    b[36] = (uint8_t)(h->cost >= 1 && h->cost <= 3 ? h->cost : 0);   /* (0.6.0: the Auto delay v5 cost + 1) */
    b[38] = (uint8_t)h->runs; b[39] = (uint8_t)(h->runs >> 8);   /* (0.6.4: what this game runs on, for the other's log) */
    return RBN_HELLO_BYTES;
}
#define RBN_DELAY_MAX 8
#define RBN_ONLINE_DELAY_MAX 9   /* (the online rule's: 150 ms one way is 9 frames) */
int rbn_delay_for_rtt(double rtt_ms) {
    /* one more frame each 30 ms, rounded: at 46 ms and delay 1 the internet test rolled back every 4 frames (the
     * other player snapping about); at 48 ms and delay 2 still every 6 on the host, the joiner's pads late over its
     * Wi-Fi (the round trip, the least of 30, can't show one way being slower): 45-75 ms now gets 3. Under 15 ms (a
     * home network) stays 1. At most RBN_DELAY_MAX (was 5: a slow path rolled back 6-9 frames, the teleporting the
     * owner saw, 2026-11-10) */
    int d = 1 + (int)(rtt_ms > 0 ? (rtt_ms + 15) / 30 : 0);
    return d > RBN_DELAY_MAX ? RBN_DELAY_MAX : d;
}
int rbn_online_delay_for_rtt(double rtt_ms) {
    /* the one-way trip in frames, less one, from 2 to RBN_DELAY_MAX (was 4: at 150 ms one way, delay 4 waited for pads
     * 13-30 % of the time and rolled back 6-9 frames, catch-ups of 60-65 ms, the teleporting the owner saw; delay 7 waited
     * once, catch-ups 22 ms - pair runs 2026-11-10), and 1 under 15 ms (a home network). 2 at the least: at a 40 ms
     * round trip, delay 1 made 1263 rollbacks in a fight, about 50 frames a second and a desync; delay 2 made 15 in two
     * fights, 60 a second, in sync */
    /* (Before 2026-11-24, with costlier catch-ups:) from 100 ms one way, the whole trip in frames, not less one, at most RBN_ONLINE_DELAY_MAX: a frame less made
     * rollbacks of 4-6 frames there, and with the load each over the 16.7 ms frame - pair runs 2026-11-11, catch-ups over
     * a frame at 120 ms one way, delay 6 -> 7: 25 % / 18 % -> 4.6 % / 2.1 %; at 150, 8 -> 9: 27 % / 14 % -> 3.5 % / 4.3 %.
     * The frame more is 17 ms of input delay, where the trip is already 100 ms or more. */
    /* 2026-11-24 (NET130 sweep, plan/INPUT_LAG_2026-11-24.md): catch-ups now cost ~3 ms to load + ~1.8 ms a frame (depth
     * 4 ~10 ms), so the one-way trip in frames less TWO everywhere: at 141 ms one way delay 6 had 0-18 waits, 1-3 % of
     * catch-ups over the frame, 17-32 refreshes over 25 ms a side in a fight, against delay 8's 0 and 0-11 - two frames
     * (33 ms) of input delay back for that; delay 5 there: up to 18 % over the frame; 4 and less waited for pads hundreds
     * of times. At 72 ms one way delay 2: no waits, under 1 % over the frame. */
    if (rtt_ms < 15) return 1;
    /* SSBU_RB_AUTO_DELAY_V2 (default 1; 0 = the rule below, 0.5.0-0.5.3): SSBU Arena's Auto V2 (its rb_net.c auto_ping_frames,
     * GPL-3.0-or-later): ceil(RTT / 2 / 16.67 + 0.25) - 1 frames, at least 2, here at most RBN_ONLINE_DELAY_MAX. Round trip ->
     * delay: 15-91 ms 2 | 92-125 3 | 126-158 4 | 159-191 5 | 192-225 6 | 226-258 7 | 259-291 8 | 292 and more 9. One frame
     * more than the rule below from 92 ms (two from 192 ms): pairs on one PC, 2026-11-27, with the pad sent at its read
     * (SSBU_RB_EARLY_SEND), frames over 25 ms a minute on both games: 100 ms delay 2 -> 3: 21-42 -> 5; 150 ms 3 -> 4: 91 -> 8,
     * 200 ms 4 -> 6; the catch-ups that miss the frame are what players see as stutter, and a catch-up of 3+ frames
     * costs 10-12 ms on players' PCs (their logs), so the frame of input delay buys most of them back. */
    {   const char *e = getenv("SSBU_RB_AUTO_DELAY_V2");
        if (!(e && *e == '0')) {
            int d = ((int)(rtt_ms + 0.5) * 3 + 25 + 99) / 100 - 1;   /* (ceil(ms * 60 / 2000 + 0.25) - 1 in integers, as Arena's) */
            return d < 2 ? 2 : d > RBN_ONLINE_DELAY_MAX ? RBN_ONLINE_DELAY_MAX : d;
        }
    }
    double one_way = rtt_ms / 2;
    int d = (int)(one_way / (1000.0 / 60) + 0.5) - 2;
    return d < 2 ? 2 : d > RBN_ONLINE_DELAY_MAX ? RBN_ONLINE_DELAY_MAX : d;
}
int rbn_auto_less1(void) { const char *e = getenv("SSBU_RB_AUTO_DELAY_LESS1"); return !(e && *e == '0'); }
int rbn_auto_v5_delay(long eff_us, int bump, int old) {
    int d = rbad_v4_frames(eff_us, 1000) + (bump > 0 ? (bump > 2 ? 2 : bump) : 0);
    if (d < 2) d = 2;
    if (d > RBAD_V4_MAX) d = RBAD_V4_MAX;
    if (old > d) d = old;
    /* (0.6.4) one frame less at every distance, never under 2. The rule above is SSBU Arena's, where a pad read in frame F is played
     * at F + delay; here it is played at F + 1 + delay (hle_rb_core.c, rbn_local(key + 1, ...)) and has left at its read since
     * SSBU_RB_EARLY_SEND, so the same number was one frame more of input delay and of time for the trip. One less = SSBU Arena's.
     * Only player 1 picks the delay and every hello carries it, so the games always agree. SSBU_RB_AUTO_DELAY_LESS1=0: as 0.6.3. */
    return rbn_auto_less1() && d > 2 ? d - 1 : d;
}
int rbn_hello_parse(const uint8_t *b, size_t len, RbnHello *h) {
    /* (a version 1 hello, 16 bytes, is read far enough to say which version the other game speaks) */
    if ((len != RBN_HELLO_BYTES && len != 16) || b[0] != RBN_MSG_HELLO || (b[1] >= RBN_PLAYERS && b[1] != 0xFF)) return 0;
    memset(h, 0, sizeof *h);
    h->player = b[1] == 0xFF ? -1 : b[1]; h->version = b[2]; h->agreed = b[3]; h->seed = get64(b + 8);
    if (len == RBN_HELLO_BYTES) {
        h->input_delay = b[4]; h->players = b[5]; h->assign = b[6] <= RBN_PLAYERS ? b[6] : 0;
        h->delay_how = b[7] == 1 || b[7] == 2 ? b[7] : 0;
        h->t = get64(b + 16); h->echo = get64(b + 24); h->hold = get32(b + 32);
        h->cost = b[36] >= 1 && b[36] <= 3 ? b[36] : 0;
        h->runs = b[38] | b[39] << 8;
    }
    return 1;
}

size_t rbn_choice_build(uint8_t *b, size_t cap, const RbnChoice *c) {
    if (cap < RBN_CHOICE_BYTES || c->player < 0 || c->player >= RBN_PLAYERS) return 0;
    memset(b, 0, RBN_CHOICE_BYTES);
    b[0] = RBN_MSG_CHOICE; b[1] = (uint8_t)c->player; b[2] = (uint8_t)c->colour;
    b[3] = (uint8_t)((c->has_stage != 0) | (c->ask != 0) << 1 | (c->has_tag != 0) << 2 | (c->gc != 0) << 3); b[4] = (uint8_t)c->hazards;
    put64(b + 8, c->chara);
    memcpy(b + 16, c->stage, 0x20);
    if (c->has_tag) memcpy(b + 48, c->tag, RBN_TAG_BYTES);
    return RBN_CHOICE_BYTES;
}
int rbn_choice_parse(const uint8_t *b, size_t len, RbnChoice *c) {
    if (len != RBN_CHOICE_BYTES || b[0] != RBN_MSG_CHOICE || b[1] >= RBN_PLAYERS) return 0;
    c->player = b[1]; c->colour = b[2]; c->has_stage = b[3] & 1; c->ask = b[3] >> 1 & 1; c->has_tag = b[3] >> 2 & 1; c->gc = b[3] >> 3 & 1; c->hazards = b[4];
    c->chara = get64(b + 8);
    memcpy(c->stage, b + 16, 0x20);
    memcpy(c->tag, b + 48, RBN_TAG_BYTES);
    return 1;
}

size_t rbn_rules_build(uint8_t *b, size_t cap, const RbnRules *r) {
    if (r->player < 0 || r->player >= RBN_PLAYERS || r->len < 0 || r->len > RBN_RULES_CHUNK || r->off < 0 || r->total < 0 ||
        r->total > RBN_RULES_MAX || r->off + r->len > r->total || cap < (size_t)(RBN_RULES_HEAD + r->len)) return 0;
    memset(b, 0, RBN_RULES_HEAD);
    b[0] = RBN_MSG_RULES; b[1] = (uint8_t)r->player; b[2] = (uint8_t)(r->ask != 0);
    put32(b + 4, r->id); put16(b + 8, (uint16_t)r->total); put16(b + 10, (uint16_t)r->off); put16(b + 12, (uint16_t)r->len);
    memcpy(b + RBN_RULES_HEAD, r->data, (size_t)r->len);
    return RBN_RULES_HEAD + (size_t)r->len;
}
int rbn_rules_parse(const uint8_t *b, size_t len, RbnRules *r) {
    if (len < RBN_RULES_HEAD || b[0] != RBN_MSG_RULES || b[1] >= RBN_PLAYERS) return 0;
    r->player = b[1]; r->ask = b[2] & 1; r->id = get32(b + 4);
    r->total = get16(b + 8); r->off = get16(b + 10); r->len = get16(b + 12);
    if (r->len > RBN_RULES_CHUNK || r->total > RBN_RULES_MAX || r->off + r->len > r->total || len != RBN_RULES_HEAD + (size_t)r->len) return 0;
    memcpy(r->data, b + RBN_RULES_HEAD, (size_t)r->len);
    return 1;
}

size_t rbn_ready_build(uint8_t *b, size_t cap, const RbnReady *r) {
    if (cap < RBN_READY_BYTES || r->player < 0 || r->player >= RBN_PLAYERS) return 0;
    b[0] = RBN_MSG_READY; b[1] = (uint8_t)r->player; b[2] = (uint8_t)(r->all != 0); b[3] = 0;
    return RBN_READY_BYTES;
}
int rbn_ready_parse(const uint8_t *b, size_t len, RbnReady *r) {
    if (len != RBN_READY_BYTES || b[0] != RBN_MSG_READY || b[1] >= RBN_PLAYERS) return 0;
    r->player = b[1]; r->all = b[2] & 1;
    return 1;
}

size_t rbn_menu_build(uint8_t *b, size_t cap, const RbnMenu *m) {
    if (cap < RBN_MENU_BYTES || m->player < 0 || m->player >= RBN_PLAYERS) return 0;
    b[0] = RBN_MSG_MENU; b[1] = (uint8_t)m->player; b[2] = (uint8_t)(m->buttons & 3); b[3] = (uint8_t)(m->done & 1);
    return RBN_MENU_BYTES;
}
int rbn_menu_parse(const uint8_t *b, size_t len, RbnMenu *m) {
    if (len != RBN_MENU_BYTES || b[0] != RBN_MSG_MENU || b[1] >= RBN_PLAYERS) return 0;
    m->player = b[1]; m->buttons = b[2] & 3; m->done = b[3] & 1;
    return 1;
}

size_t rbn_left_build(uint8_t *b, size_t cap, const RbnLeft *l) {
    if (cap < RBN_LEFT_BYTES || l->player < 0 || l->player >= RBN_PLAYERS) return 0;
    b[0] = RBN_MSG_LEFT; b[1] = (uint8_t)l->player; b[2] = b[3] = 0; put32(b + 4, l->frame);
    return RBN_LEFT_BYTES;
}
int rbn_left_parse(const uint8_t *b, size_t len, RbnLeft *l) {
    if (len != RBN_LEFT_BYTES || b[0] != RBN_MSG_LEFT || b[1] >= RBN_PLAYERS) return 0;
    l->player = b[1]; l->frame = get32(b + 4);
    return 1;
}
size_t rbn_pre_build(uint8_t *b, size_t cap, const RbnPre *p) {
    if (cap < RBN_PRE_BYTES || p->player < 0 || p->player >= RBN_PLAYERS) return 0;
    b[0] = RBN_MSG_PRE; b[1] = (uint8_t)p->player; b[2] = b[3] = 0; put32(b + 4, p->frames);
    return RBN_PRE_BYTES;
}
int rbn_pre_parse(const uint8_t *b, size_t len, RbnPre *p) {
    if (len != RBN_PRE_BYTES || b[0] != RBN_MSG_PRE || b[1] >= RBN_PLAYERS) return 0;
    p->player = b[1]; p->frames = get32(b + 4);
    return 1;
}

size_t rbn_gen_build(uint8_t *b, size_t cap, const RbnGen *g) {
    if (g->player < 0 || g->player >= RBN_PLAYERS || g->count < 1 || g->count > RBN_GEN_MAX || g->which < 0 || g->which >= RBN_GENS || cap < RBN_GEN_HEAD + 4u * (size_t)g->count) return 0;
    b[0] = RBN_MSG_GEN; b[1] = (uint8_t)g->player; b[2] = (uint8_t)g->count; b[3] = (uint8_t)g->which; put32(b + 4, g->first);
    for (int i = 0; i < g->count; i++) put32(b + RBN_GEN_HEAD + 4 * i, g->h[i]);
    return RBN_GEN_HEAD + 4u * (size_t)g->count;
}
int rbn_gen_parse(const uint8_t *b, size_t len, RbnGen *g) {
    if (len < RBN_GEN_HEAD || b[0] != RBN_MSG_GEN || b[1] >= RBN_PLAYERS || b[2] < 1 || b[2] > RBN_GEN_MAX || b[3] >= RBN_GENS || len != RBN_GEN_HEAD + 4u * (size_t)b[2]) return 0;
    g->player = b[1]; g->count = b[2]; g->which = b[3]; g->first = get32(b + 4);
    for (int i = 0; i < g->count; i++) g->h[i] = get32(b + RBN_GEN_HEAD + 4 * i);
    return 1;
}
int rbn_gen_draws(const uint32_t from[4], const uint32_t to[4], int most) {
    uint32_t s[4];
    memcpy(s, from, sizeof s);
    for (int n = 0; n <= most; n++) {
        if (!memcmp(s, to, sizeof s)) return n;
        uint32_t t = s[0] ^ (s[0] << 11);
        s[0] = s[1]; s[1] = s[2]; s[2] = s[3];
        s[3] = s[3] ^ (s[3] >> 19) ^ t ^ (t >> 8);
    }
    return -1;
}

/* ---- frame advantage ---- */
static void sync_clear(void) { memset(ndiff, 0, sizeof ndiff); memset(next_diff, 0, sizeof next_diff); }
void rbn_sync_reset(void) { sync_clear(); owed = 0; N.ts_extra = N.ts_gap = N.ts_base = 0; N.ts_left = N.ts_far = 0; memset(N.seen, 0, sizeof N.seen); }
static int cmp_i32(const void *a, const void *b) { int32_t x = *(const int32_t *)a, y = *(const int32_t *)b; return (x > y) - (x < y); }
/* Ported from SSBU Arena's runtime/rb_timesync.c and rb_net.c rbn_pace_extra (GPL-3.0-or-later; the robust mean, half the
 * lead given back over 30 frames, at most 4 ms a frame) on GGPO's frame advantage (timesync.cpp, MIT: each side's
 * advantage as both measure it, the difference halved). See hle_rb_net.h. */
double rbn_sync_extra_ms(uint32_t frame, double frame_ms) {
    if (frame % RBN_TS_EVERY == 0) {
        int ready = 1, any = 0;
        double gap = 0, pace = 0;   /* (the player this game is furthest ahead of, and its frames' period) */
        for (int p = 0; p < nplayers; p++) {
            if (p == local_player || remote[p].gone) continue;
            if (ndiff[p] < 8) { ready = 0; break; }
            int32_t v[SAMPLES];
            memcpy(v, diff[p], sizeof(int32_t) * (size_t)ndiff[p]);
            qsort(v, (size_t)ndiff[p], sizeof v[0], cmp_i32);
            int lo = ndiff[p] / 3, hi = ndiff[p] - ndiff[p] / 3;
            double sum = 0;
            for (int i = lo; i < hi; i++) sum += v[i];
            double gp = sum / (hi - lo) / 2 * frame_ms;   /* (the samples are twice the gap: GGPO's split of the difference) */
            if (!any || gp > gap) {
                gap = gp;
                uint32_t df = N.seen[p].to - N.seen[p].from;
                pace = df >= 8 ? (N.seen[p].t1 - N.seen[p].t0) / df : 0;
            }
            any = 1;
        }
        if (ready && any) {
            N.ts_gap = gap;
            /* A peer that cannot keep 60 (a PC at 30 frames a second): 4 ms a frame at most let this game run on to RBN_MAX_BACK
             * frames ahead and stay there, every wrong guess a rollback of 7 frames and a wait for pads each frame. So once this
             * game is ahead by more than RBN_TS_FAR frames at two decisions in a row, it takes the pace its peer's frames come at
             * (rbn_sync_peer), and keeps it while the peer is slower; it drops it at once when it is no longer ahead (the
             * peer is back at its speed, and neither may then hold the other). One hitch does not start it. */
            N.ts_far = gap > RBN_TS_FAR * frame_ms ? N.ts_far + 1 : 0;
            static int slow_on = -1;   /* (SSBU_RB_TS_SLOW=0: 4 ms at most, as before) */
            if (slow_on < 0) { const char *e = getenv("SSBU_RB_TS_SLOW"); slow_on = !(e && *e == '0'); }
            if (slow_on && (N.ts_far >= 2 || N.ts_base > 0)) N.ts_base = gap > -frame_ms / 2 && pace > frame_ms * RBN_TS_SLOWER ? pace - frame_ms : 0;
            if (N.ts_base > RBN_TS_SLOW_MAX_MS) N.ts_base = RBN_TS_SLOW_MAX_MS;
            double give = gap > 2.0 ? gap / 2 / RBN_TS_EVERY : 0;
            if (give > RBN_TS_MAX_MS) give = RBN_TS_MAX_MS;
            N.ts_extra = give + N.ts_base;
            N.ts_left = N.ts_extra > 0 ? RBN_TS_EVERY : 0;
            sync_clear();   /* (the next decision on samples taken after this one) */
            for (int p = 0; p < nplayers; p++) { N.seen[p].from = N.seen[p].to; N.seen[p].t0 = N.seen[p].t1; }
        }
    }
    if (N.ts_left > 0) { N.ts_left--; return N.ts_extra; }
    return 0;
}
void rbn_sync_peer(int p, uint32_t frame, double now_ms) {
    if (p < 0 || p >= RBN_PLAYERS || p == local_player) return;
    if (!N.seen[p].from) { N.seen[p].from = N.seen[p].to = frame; N.seen[p].t0 = N.seen[p].t1 = now_ms; }
    else if (frame > N.seen[p].to) { N.seen[p].to = frame; N.seen[p].t1 = now_ms; }
}
double rbn_sync_gap_ms(void) { return N.ts_gap; }
void rbn_sync_sample(int p, int32_t local_adv, int32_t remote_adv) {
    if (p < 0 || p >= RBN_PLAYERS || p == local_player) return;
    diff[p][next_diff[p]] = local_adv - remote_adv;
    next_diff[p] = (next_diff[p] + 1) % SAMPLES;
    if (ndiff[p] < SAMPLES) ndiff[p]++;
}
int rbn_sync_wait(uint32_t frame) {
    /* every 8 frames, once at least 4 samples came since the last wait was paid: half the mean difference, whole
     * frames, at most 8. (M6: it was every 32 frames, at most 4, which could not keep up with a peer at ~20 ms a
     * frame, some 5 frames lost in 32: the game ahead ran into RBN_MAX_BACK, twopc15. rb_net_test "slow": 241
     * stalls that way, 3 now, the normal runs about the same.) */
    /* (M7: per player; the wait is for the one this game is furthest ahead of, once every other player has given
     * at least 4 samples: a game must not run ahead of the slowest, nor wait on a player not heard from yet) */
    if (frame % 8 == 0 && !owed) {
        int w = 0, ready = 1, any = 0;
        for (int p = 0; p < nplayers; p++) {
            if (p == local_player || remote[p].gone) continue;   /* (gone: no samples come) */
            if (ndiff[p] < 4) { ready = 0; break; }
            int64_t sum = 0;
            for (int i = 0; i < ndiff[p]; i++) sum += diff[p][i];
            int wp = (int)(sum / ndiff[p] / 2);
            if (!any || wp > w) w = wp;
            any = 1;
        }
        if (ready && any) {
            owed = w < 0 ? 0 : w > 8 ? 8 : w;
            sync_clear();   /* (samples from before the wait would ask for it again) */
        }
    }
    if (owed && frame % 4 == 0) {   /* (spread: one frame in four) */
        if (!--owed) sync_clear();   /* (paid: samples taken while paying would ask for part of it again) */
        return 1;
    }
    return 0;
}

/* ---- pace ---- */
void rbn_pace_reset(RbnPace *p) { memset(p, 0, sizeof *p); }
int rbn_pace_frame(RbnPace *p, double game_ms) {
    int late = game_ms > RBN_PACE_LATE_MS;
    if (p->n == RBN_PACE_SPAN) p->nlate -= p->late[p->next];
    else p->n++;
    p->late[p->next] = (uint8_t)late;
    p->ms[p->next] = game_ms < RBN_PACE_CLAMP_MS ? game_ms : RBN_PACE_CLAMP_MS;
    p->nlate += late;
    p->next = (p->next + 1) % RBN_PACE_SPAN;
    return late;
}
int rbn_pace_behind(const RbnPace *p) {
    if (p->n * 2 < RBN_PACE_SPAN) return 0;
    double sum = 0;
    for (int k = 0; k < p->n; k++) sum += p->ms[k];
    return sum / p->n > RBN_PACE_BEHIND_MS;
}
int rbn_pace_verdict(double own_behind, double peer_behind, double speed, double catch_share) {
    if (speed >= RBN_VERDICT_SPEED) return RBN_VERDICT_FULL;   /* (the fight ran at speed: nobody is blamed, whatever the behind shares) */
    int ours = own_behind >= RBN_VERDICT_BEHIND, peer = peer_behind >= RBN_VERDICT_BEHIND;
    if (ours && peer) return RBN_VERDICT_BOTH;
    if (ours) return RBN_VERDICT_OURS;
    if (peer) return RBN_VERDICT_PEER;
    return catch_share >= RBN_VERDICT_CATCH_SHARE ? RBN_VERDICT_CATCH : RBN_VERDICT_LINK;
}
