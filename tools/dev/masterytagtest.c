/* Offline checks of the Online results' tag with mastery points (runtime/mastery_tag_core.c): the points a match
 * should earn by the lobbies' formula and which tag shows them. tests/test_mastery_tag.py builds and runs it; exit code
 * 0 when every check passes. */
#include <stdio.h>
#include <string.h>

#include "../../runtime/mastery_tag.h"

static int failures, checks;
#define CHECK(cond, ...) do { checks++; if (!(cond)) { failures++; printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

static MatchMastery match(int me, int end, int left, int ss, const char *f0, int s0, int p0, const char *f1, int s1, int p1) {
    MatchMastery m;
    memset(&m, 0, sizeof m);
    m.have = 1; m.me = me; m.end = end; m.left = left; m.stock_start = ss; m.n = 2;
    snprintf(m.p[0].fighter, sizeof m.p[0].fighter, "%s", f0); m.p[0].stocks = s0; m.p[0].place = p0;
    snprintf(m.p[1].fighter, sizeof m.p[1].fighter, "%s", f1); m.p[1].stocks = s1; m.p[1].place = p1;
    return m;
}

int main(void) {
    /* the winner: base 50 + 50 + 10 a stock left (2 of 3) */
    MatchMastery m = match(0, MASTERY_END_NORMAL, -1, 3, "mario", 2, 1, "fox", 0, 2);
    CHECK(mastery_tag_estimate(&m, 14, 2, 180) == 120, "winner with 2 stocks: %d", mastery_tag_estimate(&m, 14, 2, 180));
    /* the loser: base 50 + 10 a stock taken (3 - 2 = 1) */
    m.me = 1;
    CHECK(mastery_tag_estimate(&m, 14, 2, 180) == 60, "loser who took 1 stock: %d", mastery_tag_estimate(&m, 14, 2, 180));
    /* caps: 30 for the winner's stocks, 20 for the loser's */
    m = match(1, MASTERY_END_NORMAL, -1, 5, "mario", 0, 2, "fox", 5, 1);
    CHECK(mastery_tag_estimate(&m, 20, 2, 300) == 130, "winner's stock bonus at most 30: %d", mastery_tag_estimate(&m, 20, 2, 300));
    m = match(0, MASTERY_END_NORMAL, -1, 5, "mario", 0, 2, "fox", 1, 1);
    CHECK(mastery_tag_estimate(&m, 20, 2, 300) == 70, "loser's stock bonus at most 20: %d", mastery_tag_estimate(&m, 20, 2, 300));
    /* a time match (no stocks): base + win only; no winner known: base */
    m = match(0, MASTERY_END_TIME, -1, 0, "mario", 0, 1, "fox", 0, 2);
    CHECK(mastery_tag_estimate(&m, 14, 2, 180) == 100, "time match winner: %d", mastery_tag_estimate(&m, 14, 2, 180));
    m.me = 1;
    CHECK(mastery_tag_estimate(&m, 14, 2, 180) == 50, "time match loser: %d", mastery_tag_estimate(&m, 14, 2, 180));
    m = match(0, MASTERY_END_TIME, -1, 3, "mario", 2, 0, "fox", 2, 0);
    CHECK(mastery_tag_estimate(&m, 14, 2, 420) == 50, "a tie: base only: %d", mastery_tag_estimate(&m, 14, 2, 420));
    /* a player left: 0 to that one, base to the other */
    m = match(0, MASTERY_END_LEFT, 1, 3, "mario", 3, 0, "fox", 2, 0);
    CHECK(mastery_tag_estimate(&m, 14, 2, 90) == 50, "the one who stayed: %d", mastery_tag_estimate(&m, 14, 2, 90));
    m.me = 1;
    CHECK(mastery_tag_estimate(&m, 14, 2, 90) == 0, "the one who left: %d", mastery_tag_estimate(&m, 14, 2, 90));
    /* matches the lobbies do not count: 0 */
    m = match(0, MASTERY_END_NORMAL, -1, 3, "mario", 2, 1, "fox", 0, 2);
    CHECK(mastery_tag_estimate(&m, 14, 2, 59) == 0, "under 60 s");
    CHECK(mastery_tag_estimate(&m, 1, 2, 180) == 0, "a Local Wireless room's mode");
    CHECK(mastery_tag_estimate(&m, 14, 3, 180) == 0, "3 players");
    m.have = 0;
    CHECK(mastery_tag_estimate(&m, 14, 2, 180) == 0, "no mastery data");
    CHECK(mastery_tag_estimate(NULL, 14, 2, 180) == 0, "no match");

    /* the tag: this game's player's panel only, its fighter or one of the fighter's other parts */
    MasteryTag t;
    memset(&t, 0, sizeof t);
    t.ready = 1; t.me = 1; snprintf(t.key, sizeof t.key, "ptrainer"); t.before = 4200; t.gained = 120;
    uint32_t v = 0;
    CHECK(mastery_tag_panel(&t, 1, "ptrainer", 0, &v) && v == 4200, "before: %u", v);
    CHECK(mastery_tag_panel(&t, 1, "ptrainer", 1, &v) && v == 4320, "after: %u", v);
    CHECK(mastery_tag_panel(&t, 1, "plizardon", 1, &v) && v == 4320, "a form of the fighter: %u", v);
    CHECK(!mastery_tag_panel(&t, 0, "ptrainer", 1, &v), "another player's panel keeps the game's number");
    CHECK(!mastery_tag_panel(&t, 1, "mario", 1, &v), "another fighter keeps the game's number");
    CHECK(!mastery_tag_panel(&t, 1, "", 1, &v), "a fighter not known keeps the game's number");
    t.ready = 0;
    CHECK(!mastery_tag_panel(&t, 1, "ptrainer", 1, &v), "no tag (points not known): the game's number");
    t.ready = 1; t.before = 4294967290ll;
    CHECK(mastery_tag_panel(&t, 1, "ptrainer", 1, &v) && v == 4294967295u, "the number held at the largest: %u", v);

    printf("%d checks, %d failed\n", checks, failures);
    return failures != 0;
}
