/* Damaged and hostile datagrams at the spectator stream's two parsers: none may crash, or change a pad already taken.
 * usage: rbspecfuzz <seed> <rounds> */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "../../runtime/hle_rb_spec.h"
static uint32_t s;
static uint32_t r(void) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return s >> 3; }
int main(int c, char **v) {
    if (c < 3) return 2;
    s = (uint32_t)atoi(v[1]) * 2654435761u | 1;
    long n = atol(v[2]), took = 0, acks = 0, bad = 0;
    static RbsHost h; static RbsWatch w; RbsCursor k = {0};
    uint8_t b[RBS_MSG_MAX], a[RBS_ACK_BYTES]; double now = 0;
    if (!rbs_host_begin(&h, 99, 2) || !rbs_watch_begin(&w, 99, 2, 30)) return 1;
    for (uint32_t f = 1; f <= 4000; f++) {
        RbnPad p[2]; memset(p, 0, sizeof p); p[0].buttons = f / 3; p[1].lx = (int16_t)(f * 77);
        rbs_host_put(&h, f, p);
    }
    rbs_host_end(&h, 4000);
    for (long i = 0; i < n; i++) {
        now += 40;
        size_t len = rbs_host_next(&h, &k, now, b, sizeof b);
        if (!len || r() % 4 == 0) {
            len = r() % (sizeof b + 1);
            for (size_t j = 0; j < len; j++) b[j] = (uint8_t)r();
            if (len > 8) { b[0] = RBS_MSG_PADS; b[4] = 99; b[5] = b[6] = b[7] = 0; }
        }
        uint8_t *x = malloc(len ? len : 1); memcpy(x, b, len);   /* (an exact allocation: reading past it is caught) */
        for (int j = r() % 5; len && j > 0; j--) x[r() % (len < RBS_HEAD || r() % 2 ? len : RBS_HEAD)] ^= (uint8_t)(1u << r() % 8);
        if (len && r() % 5 == 0) len = r() % len;
        RbnPad was, is; uint32_t f = w.have ? 1 + r() % w.have : 0;
        if (f) rbs_watch_get(&w, 0, f, &was);
        took += rbs_watch_take(&w, x, len);
        if (f && (!rbs_watch_get(&w, 0, f, &is) || !rbn_same(&was, &is))) { printf("FAIL: a pad already taken changed\n"); return 1; }
        if (w.have >= RBS_FRAMES || (w.end && w.have > w.end)) { printf("FAIL: past the end\n"); return 1; }
        rbs_watch_can(&w, w.played + 1);
        free(x);
        rbs_watch_ack(&w, a, sizeof a);
        if (r() % 2) a[r() % sizeof a] ^= (uint8_t)r();
        acks += rbs_host_ack(&h, &k, now, a, r() % 6 ? sizeof a : r() % sizeof a);
        if (k.acked > h.have) { printf("FAIL: more acknowledged than sent\n"); return 1; }
        if (r() % 2000 == 0) { bad += (long)w.bad; rbs_watch_begin(&w, 99, 2, 30); memset(&k, 0, sizeof k); }
    }
    printf("PASS %ld datagrams, %ld taken, %ld refused as damaged; %ld acks taken\n", n, took, bad + (long)w.bad, acks);
    rbs_host_free(&h); rbs_watch_free(&w);
    return 0;
}
