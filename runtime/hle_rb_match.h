/* Who plays an Online match set up now, and with which of the addresses this game talks to (hle_rb_core.c online_setup_try):
 * no game and no network here, so tools/dev/rbmatchtest.c runs it alone.
 *
 * Up to 0.6.4-rc.5 the players were counted by the addresses the game had sent to in the last 30 seconds. A one-on-one begun
 * within 30 s of another match, or of a search, counted that one's players too ("an Online match with 2 other players'
 * games") and was left to the game's own netcode, with the other game waiting for nothing. Now the match says how many play:
 * the game's own table of its 8 places. The addresses only say who may be the other one. */
#ifndef HLE_RB_MATCH_H
#define HLE_RB_MATCH_H
#include "hle_rb_link.h"   /* (RblMatch) */
#include <stdio.h>
#include <string.h>

/* why a match is not played with rollback here: the word goes to a pre-release's data (perf_fight_left) and, as its number,
 * to the other game (RblMatch reason): new ones at the end */
enum { RBM_OK, RBM_PLAYERS, RBM_WATCHER, RBM_NO_ADDRESS, RBM_MOVIE, RBM_MEMORY, RBM_LINK, RBM_PANEL, RBM_NO_ANSWER, RBM_NO_AGREEMENT,
       RBM_VERSION, RBM_REASONS, RBM_OTHER = 64 };   /* (RBM_OTHER + n: the other game said n) */
static const char *rbm_word(int why) {
    static const char *const W[RBM_REASONS] = {"", "players", "watcher", "no_address", "movie", "memory", "link", "panel", "no_answer", "no_agreement", "version"};
    static const char *const O[RBM_REASONS] = {"other", "other_players", "other_watcher", "other_no_address", "other_movie", "other_memory", "other_link", "other_panel",
                                               "other_no_answer", "other_no_agreement", "other_version"};
    if (why >= RBM_OTHER) return O[why - RBM_OTHER < RBM_REASONS ? why - RBM_OTHER : 0];
    return W[why > 0 && why < RBM_REASONS ? why : 0];
}

/* An arena or a room before its next match: does everyone in it play, or look on, with rollback? What this game knows of each other
 * game there, and the note for it. n others. -1: nothing to say, 0: no rollback (red), 1: rollback (green), 2: not known yet. */
enum { RBH_ASKING, RBH_OFF, RBH_NONE, RBH_NO_WATCH, RBH_NEWER, RBH_FULL };   /* (OFF: it said so; NONE: not a word of rollback from it, or an older
 * version's; NO_WATCH: rollback, but only for a 1v1 alone in the arena; NEWER: a later version of rollback than this game's) */
typedef struct RbmHere { char name[33]; int state; } RbmHere;
static int rbm_arena_note(const RbmHere *p, int n, char *out, size_t size) {
    static const char *const WHY[] = {"Rollback Set to OFF", "Needs an Update", "Has a Newer Version"};
    size_t k = 0;
    int bad = 0, asking = 0;
    if (size) out[0] = 0;
    if (n <= 0 || !size) return -1;
    for (int i = 0; i < n; i++) {
        asking += p[i].state == RBH_ASKING;
        bad += p[i].state != RBH_ASKING && p[i].state != RBH_FULL && !(n == 1 && p[i].state == RBH_NO_WATCH);
    }
    if (!bad) { snprintf(out, size, asking ? "Rollback: Checking..." : "Rollback: Enabled!"); return asking ? 2 : 1; }
    k = (size_t)snprintf(out, size, "Rollback: Disabled");
    for (int w = 0; w < 3; w++) {   /* (off; to be updated; newer) */
        for (int i = 0; i < n && k < size; i++) {
            int of = p[i].state == RBH_OFF ? 0 : p[i].state == RBH_NONE || p[i].state == RBH_NO_WATCH ? 1 : p[i].state == RBH_NEWER ? 2 : -1;
            if (of != w) continue;
            k += (size_t)snprintf(out + k, size - k, "\n%s: %s", p[i].name[0] ? p[i].name : "Someone", WHY[w]);   /* (Someone: neither the game's list nor its own word has the name yet) */
        }
    }
    return 0;
}

#define RBM_PLACES 8
#define RBM_NONE 3            /* (a place's type: 0 a player, 1 the computer, 3 nobody) */
#define RBM_FRESH_MS 3000     /* what the other game said counts this long (it says it again every 100-250 ms) */
#define RBM_HOLD_MS 3000      /* several addresses and none has said it is in this match: that long before the likeliest is tried */
#define RBM_ARENA_MS 10000    /* a Battle Arena's other games: here if heard in this time */

/* The match's players by the game's table; 0: not to be believed (its first place is not the panel being set up). */
static int rbm_players(const unsigned type[RBM_PLACES], const unsigned long long chara[RBM_PLACES], unsigned panel_type, unsigned long long panel_chara) {
    int n = 0;
    if (type[0] != panel_type || chara[0] != panel_chara) return 0;
    for (int i = 0; i < RBM_PLACES; i++) {
        if (type[i] > RBM_NONE) return 0;
        n += type[i] != RBM_NONE;
    }
    return n >= 2 ? n : 0;
}
/* Of them the people (once rbm_players believes the table): a room's match may have the computer in it too, and rollback plays that. */
static int rbm_people(const unsigned type[RBM_PLACES]) {
    int n = 0;
    for (int i = 0; i < RBM_PLACES; i++) n += type[i] == 0;
    return n;
}
/* the same number on both sides' PCs for one match: its places and fighters; never 0 */
static unsigned rbm_key(const unsigned type[RBM_PLACES], const unsigned long long chara[RBM_PLACES]) {
    unsigned h = 2166136261u;
    for (int i = 0; i < RBM_PLACES; i++) {
        unsigned long long v = type[i] == RBM_NONE ? ~0ull : chara[i];
        h = (h ^ type[i]) * 16777619u;
        for (int k = 0; k < 8; k++) h = (h ^ (unsigned)(v >> 8 * k & 255)) * 16777619u;
    }
    return h ? h : 1;
}
/* (a Battle Arena) Its places are the arena's members, not its fighters: with the first member looking on, a 1v1 is at places 1 and 2
 * (from 0), and any two can be. at: the places by rollback's players, the two fighters first, in the places' order, then the empty ones.
 * mark: the places the game marks as its own. Returns this game's player, 0 or 1; 2: it looks on; -1: not a match of two, or not to be told. */
static int rbm_ring(const unsigned type[RBM_PLACES], const unsigned char mark[RBM_PLACES], int at[RBM_PLACES]) {
    int n = 0, two;
    for (int i = 0; i < RBM_PLACES; i++) if (type[i] != RBM_NONE) at[n++] = i;
    two = n == 2;
    for (int i = 0; i < RBM_PLACES; i++) if (type[i] == RBM_NONE) at[n++] = i;
    if (!two || (mark[at[0]] && mark[at[1]])) return -1;
    return mark[at[0]] ? 0 : mark[at[1]] ? 1 : 2;
}

typedef struct RbmPeer {
    unsigned ip;
    double heard;       /* ms since the game itself last heard it, as the set-up began (1e12 never) */
    double said_ago;    /* ms since it last said something about a match (1e12 never) */
    RblMatch said;
} RbmPeer;
/* May rollback play it? players: rbm_players' (0 not known: the addresses are counted, those heard in the last seconds alone).
 * room: a Local Wireless room's match: players: rbm_people's, and never fewer than its games (two people may play at one PC: with a
 * third at the other, rollback took it for a match of two and the games split from logic frame 10 on). *counted: how many players that makes. */
static int rbm_may(int players, int arena, int room, const RbmPeer *p, int n, int *counted) {
    int here = 0, near_ = 0;
    for (int i = 0; i < n; i++) { here += p[i].heard <= RBM_ARENA_MS; near_ += p[i].heard <= RBM_FRESH_MS; }
    if (room) players = players > n + 1 ? players : n + 1;
    else if (!players) players = (near_ ? near_ : n) + 1;
    *counted = players;
    if (!n) return RBM_NO_ADDRESS;
    if (players != 2) return RBM_PLAYERS;
    /* (two fight and a third looks on: its game follows the game's own netcode) */
    if (arena && here > 1) return RBM_WATCHER;
    return RBM_OK;
}
/* The other player's address: -1 none, else its place in p. *sure: it says itself that it is in this match, on the other side. */
static int rbm_pick(const RbmPeer *p, int n, int own, unsigned key, int *sure) {
    int best = -1, rank = -1;
    for (int i = 0; i < n; i++) {
        int fresh = p[i].said_ago <= RBM_FRESH_MS, talks = p[i].heard <= RBM_FRESH_MS, r;
        if (!fresh || !key || !p[i].said.key) r = talks ? 3 : 1;
        else if (p[i].said.key == key && p[i].said.slot == 1 - own) r = 4;
        else r = talks && p[i].said.slot == 1 - own ? 2 : 0;   /* (another match's) */
        if (r > rank || (r == rank && p[i].heard < p[best].heard)) { rank = r; best = i; }
    }
    *sure = rank == 4;
    return best;
}
/* The other player's game has said that it leaves this match to the game's own netcode: its reason (RBM_OTHER + n), 0 no. */
static int rbm_refused(const RbmPeer *p, int n, int own, unsigned key) {
    for (int i = 0; i < n; i++)
        if (p[i].said_ago <= RBM_FRESH_MS && p[i].said.state == RBL_MATCH_LEFT && (n == 1 || (key && p[i].said.key == key && p[i].said.slot == 1 - own)))
            return RBM_OTHER + (p[i].said.reason & 63);
    return 0;
}

/* The fight is over: the game's own record of a player (own, built at the set-up) back over the one the fight was played with
 * (now), but for its fighter's number, the 4 bytes at + 0xc. The record's builder, main+0x17880c0, always leaves -1 there
 * ("none yet"); main+0x1789230 gives the numbers once all the records are built, 0, 1, ... in the order of the places,
 * alike on every game, and the game's code then finds a fighter's record by it (main+0x140e2b8 and some twenty others).
 * Nothing in the game takes it back before the next set-up builds the records anew: the results, the GSP and the next
 * search of a match without rollback see the numbers. The own record was copied before they were given: put back whole, no
 * fighter had a record any more and the results page showed the loser's card white and no names.
 * (The game's mark at + 0x256 of player 1, 0 -> 1 at the fight's end, still goes back to 0 here: keeping it did not change
 * the page, and what it is for is not known.) */
#define RBM_REC_FIGHTER 0xc
static void rbm_record_back(unsigned char *now, const unsigned char *own, size_t size, int keep) {
    unsigned char fighter[4];
    memcpy(fighter, now + RBM_REC_FIGHTER, 4);
    memcpy(now, own, size);
    if (keep) memcpy(now + RBM_REC_FIGHTER, fighter, 4);
}
#endif
