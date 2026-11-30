/* The latency limit ("Max ping"): the most ping to the online lobby's server this player accepts of an opponent the
 * server picks for them (Quickplay, 1 against 1; not Battle Arenas or Local Wireless rooms, which players choose).
 * The player's own ping is not counted. Off by default. This game only tells the lobby the limit and shows what the
 * lobby says back; the pairing is the lobby server's. Plain C: tests/test_net_latency.py checks this file alone.
 *
 * config/latency_limit.txt (the settings menu's and the launcher's Online > Max ping), one line:
 *   off                                  (the default)
 *   <ms> strict [<step> <seconds>]       never matched above <ms> (step and seconds: flexible's, kept)
 *   <ms> flexible [<step> [<seconds>]]   <step> ms more every <seconds> of searching (30 and 60), then no limit;
 *                                        each search starts at <ms> again
 *
 * ON THE WIRE (netplay versions 2 and 3):
 *   JOIN to the official lobby, after "CV": 'L' 'L', u16 length 8, u8 mode (1 strict, 2 flexible), u8 0, u16 limit ms, u16 step ms,
 *   u16 seconds (all big-endian). Not sent with the limit off.
 *   Type 31 LIMIT, lobby to game: u16 limit ms now (0: none any more), u8 kind (1: nobody within it yet, once,
 *   after 45 s of a strict search; 2: a flexible search widened to it).
 * What the lobby is asked to do: pair two players only when each one's ping to the lobby is within the other's
 * limit as it stands then (a player without a limit has none, and is held to the other's). */
#ifndef NET_LATENCY_H
#define NET_LATENCY_H
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define NET_LATENCY_FILE "config/latency_limit.txt"
#define NET_LATENCY_MIN 20
#define NET_LATENCY_MAX 200
#define NET_LATENCY_STEP_MS 10   /* the settings' steps */
enum { NET_LATENCY_OFF, NET_LATENCY_STRICT, NET_LATENCY_FLEXIBLE };
enum { NET_LATENCY_NOBODY = 1, NET_LATENCY_WIDENED = 2 };
#define NET_LATENCY_BLOCK 12     /* the JOIN's block, bytes */

typedef struct NetLatency { int mode, ms, step, seconds; } NetLatency;

static inline int net_latency_clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }

/* A line of the file; anything not understood is off. */
static inline NetLatency net_latency_parse(const char *line) {
    NetLatency l = { NET_LATENCY_OFF, 60, 30, 60 };   /* (what the settings start from) */
    int ms = 0, step = 30, seconds = 60;
    char mode[16] = "";
    int n = line ? sscanf(line, "%d %15s %d %d", &ms, mode, &step, &seconds) : 0;
    if (n < 1 || ms <= 0) return l;
    l.mode = !strcmp(mode, "strict") ? NET_LATENCY_STRICT : NET_LATENCY_FLEXIBLE;
    l.ms = net_latency_clamp(ms, NET_LATENCY_MIN, NET_LATENCY_MAX);
    l.step = net_latency_clamp(step, 5, 200);
    l.seconds = net_latency_clamp(seconds, 15, 600);
    return l;
}

static inline void net_latency_format(NetLatency l, char *out, size_t n) {
    if (l.mode == NET_LATENCY_OFF) snprintf(out, n, "off");
    else if (l.mode == NET_LATENCY_STRICT && l.step == 30 && l.seconds == 60) snprintf(out, n, "%d strict", l.ms);
    else if (l.mode == NET_LATENCY_STRICT) snprintf(out, n, "%d strict %d %d", l.ms, l.step, l.seconds);
    else snprintf(out, n, "%d flexible %d %d", l.ms, l.step, l.seconds);
}

/* The settings menu's step: off, 20, 30 .. 200, round. */
static inline NetLatency net_latency_cycle(NetLatency l, int dir) {
    int count = (NET_LATENCY_MAX - NET_LATENCY_MIN) / NET_LATENCY_STEP_MS + 2;   /* (with off) */
    int i = l.mode == NET_LATENCY_OFF ? 0 : (l.ms - NET_LATENCY_MIN + NET_LATENCY_STEP_MS / 2) / NET_LATENCY_STEP_MS + 1;
    i = ((i + (dir < 0 ? -1 : 1)) % count + count) % count;
    if (!i) l.mode = NET_LATENCY_OFF;
    else {
        if (l.mode == NET_LATENCY_OFF) l.mode = NET_LATENCY_FLEXIBLE;
        l.ms = NET_LATENCY_MIN + (i - 1) * NET_LATENCY_STEP_MS;
    }
    return l;
}

/* The JOIN's block into out (NET_LATENCY_BLOCK bytes); its length, 0 with the limit off. */
static inline int net_latency_block(NetLatency l, unsigned char *out) {
    if (l.mode == NET_LATENCY_OFF) return 0;
    const int v[3] = { l.ms, l.step, l.seconds };
    out[0] = 'L'; out[1] = 'L'; out[2] = 0; out[3] = 8;
    out[4] = (unsigned char)l.mode; out[5] = 0;
    for (int i = 0; i < 3; i++) { out[6 + 2 * i] = (unsigned char)(v[i] >> 8); out[7 + 2 * i] = (unsigned char)v[i]; }
    return NET_LATENCY_BLOCK;
}

/* What the screen says for a LIMIT message ("" for one not understood). */
static inline void net_latency_note(int ms, int kind, char *out, size_t n) {
    if (kind == NET_LATENCY_NOBODY && ms > 0) snprintf(out, n, "No opponent within %d ms yet", ms);
    else if (kind == NET_LATENCY_WIDENED && ms > 0) snprintf(out, n, "Now searching up to %d ms", ms);
    else if (kind == NET_LATENCY_WIDENED) snprintf(out, n, "Now searching at any ping");
    else if (n) out[0] = 0;
}
#endif
