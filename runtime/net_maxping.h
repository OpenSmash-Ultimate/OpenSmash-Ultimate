/* "Max ping" (0.6.6, config/online_max_ping.txt: "off" or 25 .. 200 ms): the most ping of their own an opponent may have in the
 * Quickplay search. The player's own ping does not count in their own limit; the other player's limit counts it.
 * The lobby's server does the choosing; this game says its limit and its search with each PING and reads what the server
 * answers. A limit holds for 5 minutes of a search at most, by the server's clock; then the search is open to everyone, as
 * with no limit. Rooms and Battle Arenas are never limited. Plain C with no Windows calls: tests/test_max_ping.py checks
 * this file alone.
 *
 * On the wire, big endian, at the END of messages that exist already; a lobby that does not know it reads none of it:
 *   PING, last 8 bytes: 'M' 'L' version u8 (1) limit u16 search u8 elapsed u16. limit: the other player's own ping in ms (as
 *     the game shows it at their place, net_ping.h), 0 off, sent always; search: 0 not searching, else 1 .. 255, another for each search
 *     the player begins; elapsed: seconds since it began.
 *   PONG, last 7 bytes, only as the answer to such a PING: 'M' 'L' version u8 (1) limit in force u16 (0 none) seconds left u16.
 *   PONG, the 4 bytes before those, only while the lobby wants this game to search again: 'M' 'S' version u8 (1) wish u8. The
 *     same number (1 .. 255) is said for some seconds: acted on once. Two players a limit kept apart each wait alone in a room
 *     of their own when it ends, and the game searches again by itself only once: they would never meet. */
#ifndef NET_MAXPING_H
#define NET_MAXPING_H
#include <stdlib.h>

#define MAX_PING_STEP 25
#define MAX_PING_TOP 200
#define MAX_PING_TAIL 8
#define MAX_PING_PONG_TAIL 7
#define MAX_PING_AGAIN 4
#define MAX_PING_WISH_MS 8000     /* (a wish the game could not follow within this is dropped: the lobby asks again later) */
#define MAX_PING_AGAIN_MS 30000   /* (a search begun again this soon after the last one, no match between them, goes on with it: the game asks again by itself) */

/* the file's first line: 0 off (also anything that is no number), else a multiple of 25 from 25 to 200 */
static inline int max_ping_parse(const char *line) {
    while (*line == ' ' || *line == '\t') line++;
    if (*line < '0' || *line > '9') return 0;
    int v = 0;
    for (; *line >= '0' && *line <= '9' && v < 100000; line++) v = v * 10 + (*line - '0');
    v = (v + MAX_PING_STEP / 2) / MAX_PING_STEP * MAX_PING_STEP;
    return v > MAX_PING_TOP ? MAX_PING_TOP : v;
}
/* the setting's next choice: Off, 25, 50 .. 200, round */
static inline int max_ping_next(int v, int dir) {
    int n = MAX_PING_TOP / MAX_PING_STEP + 1, k = v / MAX_PING_STEP + (dir < 0 ? -1 : 1);
    return (k + n) % n * MAX_PING_STEP;
}

/* The search as the game's state shows it, looked at a few times a second. on: the player searches; match: a match is
 * played, or its results are on. ms: a clock. Returns 1 when a search began or ended (a PING goes at once). */
typedef struct MaxPingSearch { int on, id, played; unsigned long long began, ended; } MaxPingSearch;
static inline int max_ping_watch(MaxPingSearch *s, int on, int match, unsigned long long ms) {
    if (match) { s->played = 1; on = 0; }
    if (on == s->on) return 0;
    s->on = on;
    if (!on) { s->ended = ms; return 1; }
    if (!s->id || s->played || ms - s->ended >= MAX_PING_AGAIN_MS) { s->id = s->id % 255 + 1; s->began = ms; }
    s->played = 0;
    return 1;
}

static inline void max_ping_tail(unsigned char t[MAX_PING_TAIL], int limit, int search, unsigned long long elapsed_s) {
    unsigned e = search ? elapsed_s > 0xFFFF ? 0xFFFF : (unsigned)elapsed_s : 0;
    t[0] = 'M'; t[1] = 'L'; t[2] = 1;
    t[3] = (unsigned char)(limit >> 8); t[4] = (unsigned char)limit;
    t[5] = (unsigned char)search;
    t[6] = (unsigned char)(e >> 8); t[7] = (unsigned char)e;
}
/* a PONG of n bytes: 1 when it has the tail (min: the fields before it end there at the earliest) */
static inline int max_ping_answer(const unsigned char *p, int n, int min, int *limit, int *left_s) {
    if (n < min + MAX_PING_PONG_TAIL) return 0;
    const unsigned char *t = p + n - MAX_PING_PONG_TAIL;
    if (t[0] != 'M' || t[1] != 'L' || t[2] != 1) return 0;
    *limit = t[3] << 8 | t[4]; *left_s = t[5] << 8 | t[6];
    return 1;
}
/* the wish in such a PONG, 0 none */
static inline int max_ping_again(const unsigned char *p, int n, int min) {
    int limit, left;
    if (n < min + MAX_PING_AGAIN + MAX_PING_PONG_TAIL || !max_ping_answer(p, n, min, &limit, &left)) return 0;
    const unsigned char *t = p + n - MAX_PING_PONG_TAIL - MAX_PING_AGAIN;
    return t[0] == 'M' && t[1] == 'S' && t[2] == 1 ? t[3] : 0;
}
#endif
