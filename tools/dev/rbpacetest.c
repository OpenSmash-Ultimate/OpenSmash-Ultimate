/* The time sync against a slow peer (runtime/hle_rb_net.c, rbn_sync_extra_ms), with no game: two games on real-valued
 * clocks, 60 frames a second each, one of them slower for a while. Prints, for the last 10 s of the slow part, how far past the
 * other's newest pad the fast game ran (what a wrong guess rolls back) and how often it had to wait for pads.
 * Usage: rbpacetest <slow frame ms> <one way ms> [hitch]: hitch: no slow part, the peer only stops 100 ms once. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "../../runtime/hle_rb_net.h"
#define Q 4096
typedef struct { double at; uint32_t frame, heard, pad; } Msg;
typedef struct { void *net; uint32_t cur, heard; double next; Msg q[Q]; unsigned r, w; } Game;
static Game g[2]; static size_t sz;
static void use(int i) { size_t n; memcpy(rbn_state(&n), g[i].net, sz); }
static void keep(int i) { size_t n; memcpy(g[i].net, rbn_state(&n), sz); }
int main(int argc, char **argv) {
    double slow = argc > 1 ? atof(argv[1]) : 33.3, way = argc > 2 ? atof(argv[2]) : 30; int hitch = argc > 3;
    const double F = 1000.0 / 60, T0 = 5000, T1 = 35000, END = 60000;
    static const RbnPad none;
    rbn_state(&sz);
    for (int i = 0; i < 2; i++) { g[i].net = calloc(1, sz); rbn_reset(2, i, 2); rbn_sync_reset(); keep(i); }
    double depth = 0, extra = 0, after = 0, most_after = 0, least = 0; long n = 0, waits = 0, blocked = 0, na = 0, deep = 0; uint32_t f0[2] = {0}, f1[2] = {0}; int hitched = 0;
    for (double t = 0; t < END; t += 0.25) {
        for (int i = 0; i < 2; i++) {
            Game *a = &g[i], *b = &g[!i];
            if (t < a->next) continue;
            use(i);
            while (a->r != a->w && a->q[a->r % Q].at <= t) {
                Msg m = a->q[a->r++ % Q];
                for (uint32_t f = a->heard + 1; f <= m.pad; f++) rbn_remote(!i, f, none);
                if (m.pad > a->heard) a->heard = m.pad;
                rbn_sync_sample(!i, (int32_t)a->cur - (int32_t)(m.frame + 1), (int32_t)m.frame - (int32_t)(m.heard + 1));
                rbn_sync_peer(!i, m.frame, m.at);
            }
            if (t >= T0 && !f0[i]) f0[i] = a->cur;
            int in = t > T1 - 10000 && t < T1;
            if (!rbn_can_run(a->cur + 1)) { if (i == 0 && in) blocked++; a->next = t + 1; keep(i); continue; }
            a->cur++;
            rbn_local(a->cur, none);
            double ex = rbn_sync_extra_ms(a->cur, F), ms = F;
            if (i == 1 && !hitch && t >= T0 && t < T1 && slow > F) ms = slow;
            if (i == 1 && hitch && !hitched && t >= T0) { ms = 100; hitched = 1; }
            if (i == 0 && in) { int d = (int)a->cur - (int)a->heard; if (d > 0) depth += d; if (d >= 6) deep++; extra += ex; n++; }
            if (i == 0 && t > T1 + 5000) { after += ex; na++; }
            if (hitch && t >= T0) { double lead = (double)g[0].cur - (double)g[1].cur; if (lead < least) least = lead; if (ex > most_after) most_after = ex; }
            b->q[b->w++ % Q] = (Msg){t + way, a->cur, a->heard, rbn_local_newest()};
            a->next = (a->next + F < t ? t : a->next) + ms + ex;
            keep(i);
        }
        if (t < T1) { f1[0] = g[0].cur; f1[1] = g[1].cur; }
    }
    (void)waits;
    if (hitch) printf("hitch: most slowed %.1f ms a frame, the lead turned at most to %.0f frames; slowed %.2f ms a frame long after\n", most_after, least, na ? after / na : 0.0);
    else printf("peer %.1f ms a frame, %.0f ms one way: %.1f frames past the peer's pads on average, %.0f %% of frames 6 or more, waited %.0f ms of 10 s, slowed %.1f ms a frame; after it: %.2f ms\n",
           slow, way, depth / n, 100.0 * deep / n, blocked * 1.0, extra / n, na ? after / na : 0.0);
    return 0;
}
