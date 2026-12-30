/* runtime/hle_rb_match.h alone: who plays an Online match and which address is the other player's (tests/test_rb_match.py).
 * Each case says what it is; "old" is what the count by addresses up to 0.6.4-rc.5 made of it (rollback only with exactly one
 * address sent to in the last 30 s). Exits with the number of wrong cases. */
#include <stdio.h>
#include "../../runtime/hle_rb_match.h"

static int wrong, cases;
static void is(const char *what, long long got, long long want) {
    cases++;
    if (got != want) wrong++;
    printf("%s %s: %lld%s", got == want ? "ok   " : "WRONG", what, got, got == want ? "\n" : "");
    if (got != want) printf(", not %lld\n", want);
}
#define NEVER 1e12
static const RbmPeer quiet = {0, NEVER, NEVER, {0}};
static RbmPeer peer(unsigned ip, double heard) { RbmPeer p = quiet; p.ip = ip; p.heard = heard; return p; }
static RbmPeer says(RbmPeer p, int state, int reason, int slot, unsigned key, double ago) {
    p.said = (RblMatch){state, reason, 2, slot, key}; p.said_ago = ago; return p;
}

int main(void) {
    const unsigned two[8] = {0, 0, 3, 3, 3, 3, 3, 3}, three[8] = {0, 0, 0, 3, 3, 3, 3, 3}, odd[8] = {0, 7, 3, 3, 3, 3, 3, 3}, one[8] = {0, 3, 3, 3, 3, 3, 3, 3}, cpu[8] = {0, 0, 1, 1, 3, 3, 3, 3}, self[8] = {0, 1, 3, 3, 3, 3, 3, 3};
    const unsigned long long c[8] = {0x1111, 0x2222, 0, 0, 0, 0, 0, 0}, left_over[8] = {0x1111, 0x2222, 0x3333, 0x4444, 0, 0, 0, 0}, other[8] = {0x1111, 0x5555, 0, 0, 0, 0, 0, 0};
    int n, sure, k;
    is("the match's table: two", rbm_players(two, c, 0, 0x1111), 2);
    is("three", rbm_players(three, c, 0, 0x1111), 3);
    is("the table of another match (its first fighter is not the panel's)", rbm_players(two, c, 0, 0x9999), 0);
    is("a type nobody knows", rbm_players(odd, c, 0, 0x1111), 0);
    is("one player: no Online match's", rbm_players(one, c, 0, 0x1111), 0);
    unsigned key = rbm_key(two, c);
    is("the same number whatever an empty place still holds", rbm_key(two, left_over) == key, 1);
    is("another for another fighter", rbm_key(two, other) != key, 1);

    /* rows 5072 and 4817 of the testers' data: a one-on-one within 30 s of a match of three, or of a search */
    RbmPeer after[3] = {peer(1, 9000), peer(2, 40), peer(3, 21000)};
    is("after a match of three, old", sizeof after / sizeof *after == 1, 0);
    is("after a match of three, now", rbm_may(2, 0, 0, after, 3, &n), RBM_OK); is("  players", n, 2);
    k = rbm_pick(after, 3, 0, key, &sure);
    is("  nobody has said anything: the one just heard", after[k].ip, 2); is("  sure", sure, 0);
    after[2] = says(after[2], RBL_MATCH_WAITS, 0, 1, key, 50);
    k = rbm_pick(after, 3, 0, key, &sure);
    is("  the one that says it is in this match", after[k].ip, 3); is("  sure", sure, 1);
    after[2] = says(after[2], RBL_MATCH_WAITS, 0, 1, key, 4000);
    k = rbm_pick(after, 3, 0, key, &sure); is("  said too long ago", after[k].ip, 2);
    after[2] = says(after[2], RBL_MATCH_WAITS, 0, 0, key, 50);
    k = rbm_pick(after, 3, 0, key, &sure); is("  the same side as this game's: not the other player", after[k].ip, 2);
    after[2] = says(after[2], RBL_MATCH_WAITS, 0, 1, key ^ 1, 50); after[2].heard = 10;
    k = rbm_pick(after, 3, 0, key, &sure); is("  in another match now", after[k].ip, 2); is("  sure", sure, 0);

    RbmPeer alone[1] = {peer(5, 30)};
    is("an ordinary one-on-one", rbm_may(2, 0, 0, alone, 1, &n), RBM_OK);
    is("  its address", rbm_pick(alone, 1, 1, key, &sure), 0);
    alone[0] = says(alone[0], RBL_MATCH_WAITS, 0, 0, key ^ 1, 10);
    is("  the only address is tried whatever it says", rbm_pick(alone, 1, 1, key, &sure), 0);
    is("nobody to play with", rbm_may(2, 0, 0, alone, 0, &n), RBM_NO_ADDRESS);

    RbmPeer more[3] = {peer(1, 20), peer(2, 25), peer(3, 30)};
    is("a match of three", rbm_may(3, 0, 0, more, 2, &n), RBM_PLAYERS); is("  players", n, 3);
    is("a match of four", rbm_may(4, 0, 0, more, 3, &n), RBM_PLAYERS);
    is("a match of three with one address only (old: played with rollback, wrongly)", rbm_may(3, 0, 0, more, 1, &n), RBM_PLAYERS);
    is("a Battle Arena: two fight, one looks on", rbm_may(2, 1, 0, more, 2, &n), RBM_WATCHER);
    RbmPeer gone[2] = {peer(1, 20), peer(2, 15000)};
    is("  the third has left the arena", rbm_may(2, 1, 0, gone, 2, &n), RBM_OK);
    is("the table not to be believed: those heard now are counted", rbm_may(0, 0, 0, after, 2, &n), RBM_OK); is("  players", n, 2);
    is("  three there", rbm_may(0, 0, 0, more, 2, &n), RBM_PLAYERS);
    is("a Local Wireless room of two", rbm_may(0, 0, 1, more, 1, &n), RBM_OK);
    is("  two people at one PC and one at the other (old: played as two, and split)", rbm_may(rbm_people(three), 0, 1, more, 1, &n), RBM_PLAYERS); is("  players", n, 3);
    is("  one against one", rbm_may(rbm_people(two), 0, 1, more, 1, &n), RBM_OK); is("  players", n, 2);
    is("  one against one and two of the computer's: as ever", rbm_may(rbm_people(cpu), 0, 1, more, 1, &n), RBM_OK); is("  players", n, 2);
    is("  one person in the table and two games: as ever", rbm_may(rbm_people(self), 0, 1, more, 1, &n), RBM_OK);
    is("  of three, whatever the table", rbm_may(2, 0, 1, more, 2, &n), RBM_PLAYERS);

    alone[0] = says(alone[0], RBL_MATCH_LEFT, RBM_MEMORY, 0, 0, 100);
    is("the other game leaves it to the game's own netcode", rbm_refused(alone, 1, 1, key), RBM_OTHER + RBM_MEMORY);
    printf("word %s\n", rbm_word(rbm_refused(alone, 1, 1, key)));
    is("  said for an earlier match", rbm_refused((RbmPeer[1]){says(peer(5, 30), RBL_MATCH_LEFT, RBM_MEMORY, 0, 0, 9000)}, 1, 1, key), 0);
    more[1] = says(more[1], RBL_MATCH_LEFT, RBM_PLAYERS, 0, key ^ 1, 10);
    is("  an old opponent leaves its own match: not this one's matter", rbm_refused(more, 3, 1, key), 0);
    more[1] = says(more[1], RBL_MATCH_LEFT, RBM_WATCHER, 0, key, 10);
    is("  this match's", rbm_refused(more, 3, 1, key), RBM_OTHER + RBM_WATCHER);
    for (int i = 1; i < RBM_REASONS; i++) if (!rbm_word(i) || !*rbm_word(i) || !*rbm_word(RBM_OTHER + i)) { wrong++; printf("WRONG: no word for %d\n", i); }
    {   /* (the arena's note) */
        char t[400], small[24];
        RbmHere h[3] = {{"Ann", RBH_FULL}, {"", RBH_NO_WATCH}, {"Bob", RBH_NONE}};
        is("note: nobody else", rbm_arena_note(h, 0, t, sizeof t), -1);
        is("  one, all of it", rbm_arena_note(h, 1, t, sizeof t), 1);
        is("  one, rollback but no watching: enough for a 1v1", rbm_arena_note(h + 1, 1, t, sizeof t), 1);
        is("  one without", rbm_arena_note(h + 2, 1, t, sizeof t), 0);
        is("  and it names them", strstr(t, "Bob: ") != NULL, 1);
        is("  two, one can't watch", rbm_arena_note(h, 2, t, sizeof t), 0);
        is("  who has no name", strstr(t, "Someone: Needs an Update") != NULL && !strstr(t, "Ann"), 1);
        is("  three", rbm_arena_note(h, 3, t, sizeof t), 0);
        is("  a small buffer", rbm_arena_note(h, 3, small, sizeof small) == 0 && strlen(small) < sizeof small, 1);
        h[2].state = RBH_OFF;
        is("  one has it off", rbm_arena_note(h, 3, t, sizeof t) == 0 && strstr(t, "Bob: Rollback Set to OFF") != NULL, 1);
        h[1].state = RBH_ASKING;
        is("  one not heard yet", rbm_arena_note(h, 2, t, sizeof t), 2);
        h[1].state = RBH_FULL;
        is("  two, all of it", rbm_arena_note(h, 2, t, sizeof t), 1);
    }
    {   /* (the arena's places by rollback's players) */
        unsigned t[RBM_PLACES]; unsigned char m[RBM_PLACES]; int at[RBM_PLACES];
        for (int a = 0; a < RBM_PLACES; a++) for (int b = a + 1; b < RBM_PLACES; b++) for (int own = 0; own < RBM_PLACES; own++) {
            int seen = 0;
            for (int i = 0; i < RBM_PLACES; i++) { t[i] = i == a || i == b ? 0 : RBM_NONE; m[i] = i == own; }
            if (rbm_ring(t, m, at) != (own == a ? 0 : own == b ? 1 : 2) || at[0] != a || at[1] != b) { wrong++; printf("WRONG: the arena's places %d and %d, own %d\n", a, b, own); }
            for (int i = 0; i < RBM_PLACES; i++) seen |= 1 << at[i];
            if (seen != 255) { wrong++; printf("WRONG: places %d and %d: not every place once\n", a, b); }
            cases++;
        }
        for (int i = 0; i < RBM_PLACES; i++) { t[i] = i < 3 ? 0 : RBM_NONE; m[i] = i == 1; }
        is("the arena's places: three fight", rbm_ring(t, m, at), -1);
        t[1] = t[2] = RBM_NONE;
        is("  one alone", rbm_ring(t, m, at), -1);
        t[1] = 0; m[0] = 1;
        is("  both marked as this game's", rbm_ring(t, m, at), -1);
        m[0] = m[1] = 0;
        is("  no place marked: it looks on", rbm_ring(t, m, at), 2);
    }
    is("a reason from a newer game", rbm_word(RBM_OTHER + 63)[0], 'o');
    {   /* (the record put back after the fight: the fighter's number stays the fight's, all the rest is the game's own) */
        unsigned char own[0x260], now[0x260], want[0x260];
        for (int i = 0; i < 0x260; i++) { own[i] = (unsigned char)(i * 7 + 1); now[i] = (unsigned char)(i * 5 + 3); }
        memset(own + 0xc, 0xff, 4); memset(now + 0xc, 0, 4); now[0xc] = 1;   /* (-1: none yet; the second fighter) */
        memcpy(want, own, sizeof want); memcpy(want + 0xc, now + 0xc, 4);
        rbm_record_back(now, own, sizeof now, 1);
        is("the game's record back: the fighter's number", now[0xc] | now[0xd] << 8 | now[0xe] << 16 | now[0xf] << 24, 1);
        is("  and nothing else of the fight's", memcmp(now, want, sizeof now), 0);
        rbm_record_back(now, own, sizeof now, 0);
        is("  the old way: all of it", memcmp(now, own, sizeof now), 0);
    }
    printf("%d cases, %d wrong\n", cases, wrong);
    return wrong;
}
