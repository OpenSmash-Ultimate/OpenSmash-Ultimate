/* hle_rb_autodelay.h - (0.6.0) the Auto input delay rule, the same as SSBU Arena's: a copy of its runtime/rb_autodelay.h
 * (SSBU Arena test/merge-0289-ad5 ecfe762, GPL-3.0-or-later), game-free. hle_rb_core.c uses rbad_v5_* (v4 + this PC's rollback
 * cost); the rest is kept as it is in SSBU Arena so the two files can be compared. Keep the two copies alike. */
/* rb_autodelay.h - (0.2.80) the Auto input delay rule of online rollback matches, game-free (rb_net.c includes it; the unit
 * test tests/test_auto_delay.c too). No game content.
 *
 * 0.2.85 rule v4 (SSBU_RB_AUTO_DELAY_V4, default 1; 0 = the 0.2.81 rule below exactly, still capped at 7), owner 07/12:
 * "about the one-way trip plus ~2 frames, no less one, at most 7":
 *   RTT_eff = RTT_p90 + (RTT_p90 - RTT_p50) / 2          (a ping that jumps around counts more: half its spread again)
 *   delay   = round((RTT_eff / 2 + 3 ms) / 16.667 ms + 2), at least 2, at most 7 (SSBU_RB_NET_DELAY_MAX lowers the most, 1..7)
 *   Bands of RTT_eff: under 10.7 ms 2 | 10.7-44 ms 3 | 44-77.3 ms 4 | 77.3-110.7 ms 5 | 110.7-144 ms 6 | 144 ms and more 7.
 *   Why (Piaka11's ranked matches, 0.2.84): Auto chose 2 at 55-87 ms (~20 % of the frames rolled back); fixed 4 at 46 ms: one
 *   rollback every 10 s; fixed 5 at a steady 132 ms: 48-87 rollbacks a match, 1-2 frames; fixed 4 at a jumping 107-120 ms:
 *   550-725 rollbacks ~6 frames deep (stutters). A frame of delay covers 33.3 ms of round trip, so one rule cannot give 4 at both
 *   46 and 87 ms: the bands are centred so that 46 -> 4, 87 -> 5, 110 -> 5, 132 -> 6, and the spread pushes a jumping ping up.
 *   Mixed versions: both games play ONE delay, the larger wish (rb_net.c hs_delay_agree); next to a 0.2.81..0.2.84 game (v3 less
 *   one) the v4 wish is the larger one, so both play the v4 delay.
 * 0.2.81 rule = v3 less one frame (SSBU_RB_AUTO_DELAY_LESS1, default 1; 0 = the 0.2.80 v3 below exactly):
 *   delay = ceil((RTT_p90 / 2 + 3 ms) / 16.667 ms) - 1, at least 2, at most 8 (SSBU_RB_NET_DELAY_MAX overrides the most, 1..9);
 *   1 when RTT_p90 is under 15 ms (unchanged). Examples: 80 ms (p90 ~86) -> 2 (0.2.80: 3); 150 ms (p90 ~156) -> 4 (0.2.80: 5);
 *   30 ms -> 2 (as 0.2.80). The same delays as OpenSmash on a real link.
 *   Why: since 0.2.81 a rollback found inside the pacing wait no longer defers a capture that does not fit before the next tick
 *   (rb_rollback.c SSBU_RB_NET_DCFIT): the hitches that a frame less of delay used to bring (the many rollbacks at 80 ms / delay 2)
 *   went from 15-39 to 3-9 gaps over 25 ms per minute (HANDOFF_RB_LOWDELAY 03/12), so the extra frame of v3 is given back as
 *   responsiveness; the price is more rollbacks (~260-320 per minute per game at 80 ms / delay 2 instead of 2-36).
 *   Mixed versions: both games still play ONE delay, the larger of the two wishes (rb_net.c hs_delay_agree), so a 0.2.80 game
 *   against a 0.2.81 one plays the 0.2.80 delay (one frame more): nothing breaks.
 * v3 (0.2.80, SSBU_RB_AUTO_DELAY_V3, default 1; 0 = the 0.2.68 rule "v2" of rb_net.c auto_ping_frames, unchanged):
 *   delay = ceil((RTT_p90 / 2 + 3 ms) / 16.667 ms), at least 2, at most 8; 1 when RTT_p90 is under 15 ms (a home network / the
 *   same PC: half of it plus 3 ms is inside one frame even at the 90th percentile, so a second frame would only add lag; v2 gave
 *   1 there too, from the median).
 *   RTT_p90 = the 90th percentile (nearest rank) of the round trips measured before the match (rb_net.c: the newest
 *   RBAD_V3_WINDOW pings, one every 100 ms, at least RBAD_V3_MIN of them).
 * Why v3: v2 took the median and a frame off (ceil(rtt * 0.03 + 0.25) - 1): 2 frames up to ~91 ms, 4 at 150 ms, so 1-2 frames of
 * the one-way trip were left to rollback, and jitter on top of that (late pads) gave rollbacks deep enough to miss the frame.
 * v3 covers the one-way trip of the slow 10 % of the pings plus 3 ms (the send and the frame's own phase).
 * SPDX-License-Identifier: GPL-3.0-or-later */
#ifndef HLE_RB_AUTODELAY_H
#define HLE_RB_AUTODELAY_H

#define RBAD_V3_MIN 10                                  /* round trips needed before the rule decides (about 1 s of pings) */
#define RBAD_V3_WINDOW 20                               /* the newest round trips it looks at (about 2 s of pings) */
#define RBAD_V3_MAX 8                                   /* the most frames by default (SSBU_RB_NET_DELAY_MAX overrides) */
#define RBAD_V3_LAN_US 15000                            /* RTT_p90 under this: 1 frame */
#define RBAD_V3_MARGIN_US 3000                          /* added to the one-way trip */

/* the 90th percentile (nearest rank: the ceil(0.9 n)-th smallest) of n round trips in microseconds; v is not changed; -1 if n < 1 */
static long rbad_p90_us(const long *v, int n) {
    if (n < 1) return -1;
    long s[64]; if (n > 64) { v += n - 64; n = 64; }
    for (int i = 0; i < n; i++) s[i] = v[i];
    for (int i = 1; i < n; i++) for (int j = i; j > 0 && s[j] < s[j - 1]; j--) { long t = s[j]; s[j] = s[j - 1]; s[j - 1] = t; }
    int r = (9 * n + 9) / 10;                           /* ceil(0.9 n), 1..n */
    return s[r - 1];
}
/* the 0.2.80 v3 delay in frames for a 90th-percentile round trip in microseconds; mx = the most (>= 1). In integers: no float edge. */
static int rbad_v3_0280_frames(long p90_us, int mx) {
    if (mx < 1) mx = 1;
    if (p90_us < RBAD_V3_LAN_US) return 1;
    long long need2 = (long long)p90_us + 2 * RBAD_V3_MARGIN_US;     /* twice the microseconds the delay has to cover */
    int d = (int)((need2 * 30 + 999999) / 1000000);   /* ceil((need2 / 2) / 16666.67 us), exact */
    if (d < 2) d = 2;
    return d > mx ? mx : d;
}
/* (0.2.81) the Auto delay: v3 less one frame, at least 2 (1 under 15 ms as v3), at most mx */
static int rbad_v3_frames(long p90_us, int mx) {
    if (mx < 1) mx = 1;
    if (p90_us < RBAD_V3_LAN_US) return 1;
    int d = rbad_v3_0280_frames(p90_us, 1000) - 1;
    if (d < 2) d = 2;
    return d > mx ? mx : d;
}
/* (0.2.85) the median (nearest rank: the ceil(0.5 n)-th smallest) of n round trips in microseconds; -1 if n < 1 */
static long rbad_p50_us(const long *v, int n) {
    if (n < 1) return -1;
    long s[64]; if (n > 64) { v += n - 64; n = 64; }
    for (int i = 0; i < n; i++) s[i] = v[i];
    for (int i = 1; i < n; i++) for (int j = i; j > 0 && s[j] < s[j - 1]; j--) { long t = s[j]; s[j] = s[j - 1]; s[j - 1] = t; }
    return s[(n + 1) / 2 - 1];
}
#define RBAD_V4_MAX 7                                   /* (0.2.85) the most frames, Auto and fixed (the launcher's list ends at 7 too) */
#define RBAD_V4_PLUS 2                                  /* frames on top of the one-way trip */
/* (0.2.85) the round trip the v4 rule covers: the p90 plus half of its distance from the median (p50 < 0 or above p90: the p90) */
static long rbad_v4_eff_us(long p50_us, long p90_us) {
    if (p90_us < 0) return -1;
    if (p50_us < 0 || p50_us > p90_us) return p90_us;
    return p90_us + (p90_us - p50_us) / 2;
}
/* (0.2.85) the v4 delay for a covered round trip (rbad_v4_eff_us) in microseconds; mx = the most (1..). In integers:
 * round((eff / 2 + 3 ms) * 60 / 1 s + 2) = floor(((eff + 6 ms) * 30 + 2.5 s) / 1 s) */
static int rbad_v4_frames(long eff_us, int mx) {
    if (mx < 1) mx = 1;
    if (eff_us < 0) eff_us = 0;
    long long t = ((long long)eff_us + 2 * RBAD_V3_MARGIN_US) * 30 + (RBAD_V4_PLUS * 1000000LL + 500000);
    int d = (int)(t / 1000000);
    if (d < 2) d = 2;
    return d > mx ? mx : d;
}
/* (12/12, feat/auto-delay-v5) rule v5 (SSBU_RB_AUTO_DELAY_V5, default 1; 0 = v4 above exactly) = v4 plus this PC's own rollback cost:
 *   delay = v4 + 1 when this PC's rollback ticks recently took RBAD_V5_COST1_MS (40 ms) or more at the 99th percentile,
 *           v4 + 2 from RBAD_V5_COST2_MS (60 ms); at least 2, at most 7 (as v4).
 * Why (telemetry of Arena 0.2.87/0.2.88, 894 rollback matches, 11-12/12, AUTO_DELAY_V5_1212.md): the v4 network part sits near the
 * 5 % frames-again line in every band (one frame less is worse everywhere); the bad matches (over 50 % frames run again, 3 % of all)
 * come from a few slow PCs on steady pings: a rollback costs them more than a frame, they fall behind and spiral (deep 8+ rollbacks,
 * thousands of stalls). The previous match's rb_work_p99 predicts it: >= 40 ms -> 14 % of next matches spiral, < 40 ms -> 1 %.
 * Simulated on the same matches (transit histograms): mean delay 5.00 -> 5.26 frames, frames again 5.1 % -> 4.2 %, matches over 10 %
 * 78 -> 62 of 894. Both games still play ONE delay, the larger wish (hs_delay_agree), so the slower PC's bump counts for both; wire
 * unchanged (pad0 bits 4..7), so a v4 game next to a v5 one agrees the larger wish too.
 * The cost (rbad_v5_cost_update): the 99th percentile of the work of the ticks with a rollback, from a match with at least
 * RBAD_V5_COST_MIN_TICKS such ticks; the newest such measure replaces the one before, and a value not refreshed for
 * RBAD_V5_COST_KEEP matches is forgotten.
 * (14/12, AUTO_DELAY_V5_1412.md: 2,777 matches of 0.2.87/0.2.88, 136 accounts, 11-14/12) 40/60 ms confirmed (35/60 and 45/70 no better
 * per frame of delay added; the +2 tier at 60 ms helps). The memory was shortened: the first one (higher value at once, a lower one
 * halfway, kept 5 matches) piled up single spikes and raised 37 % of the matches (+0.48 frames on average, next-match spirals 7 %
 * of the flagged against 2.5 %); the previous match alone predicts better (14 % against 2.4 %). Newest measure, kept 2 matches:
 * +0.23 frames, frames again 5.55 % -> 5.01 %, matches over 10 % 269 -> 229 of 2,777 (simulated). */
#define RBAD_V5_COST1_MS 40.0
#define RBAD_V5_COST2_MS 60.0
#define RBAD_V5_COST_MIN_TICKS 20
#define RBAD_V5_COST_KEEP 2
/* the frames v5 adds for a rollback cost (99th percentile of the rollback ticks' work, ms; < 0 = not known: 0) */
static int rbad_v5_cost_frames(double cost_p99_ms) {
    if (!(cost_p99_ms >= RBAD_V5_COST1_MS)) return 0;
    return cost_p99_ms >= RBAD_V5_COST2_MS ? 2 : 1;
}
/* the v5 delay: v4 for a covered round trip (rbad_v4_eff_us) plus rbad_v5_cost_frames, at least 2, at most mx */
static int rbad_v5_frames(long eff_us, double cost_p99_ms, int mx) {
    if (mx < 1) mx = 1;
    int d = rbad_v4_frames(eff_us, 1000) + rbad_v5_cost_frames(cost_p99_ms);
    if (d < 2) d = 2;
    return d > mx ? mx : d;
}
/* the remembered cost after a match: *cost (ms, < 0 = none) and *age (matches since it was measured) updated from the match's
 * rollback-tick p99 (ms) over n_ticks ticks with a rollback */
static void rbad_v5_cost_update(double *cost, int *age, double p99_ms, long long n_ticks) {
    if (n_ticks >= RBAD_V5_COST_MIN_TICKS && p99_ms >= 0) {
        *cost = p99_ms;                                 /* (14/12) the newest measure (was: higher at once, lower halfway) */
        *age = 0;
        return;
    }
    if (*cost >= 0 && ++*age >= RBAD_V5_COST_KEEP) { *cost = -1; *age = 0; }
}
#endif
