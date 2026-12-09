/* OpenSmash mastery points on the Online results' tag (the panel that showed the Global Smash Power): what it shows,
 * worked out without the game (mastery_tag_core.c, tests/test_mastery_tag.py), and the game's side
 * (hle_mastery_tag.c: the panel's number function wrapped, the player's points asked of the lobbies). */
#pragma once
#include <stdint.h>
#include "net_results.h"

/* The points this match should earn this game's player, as the lobbies count them (OpenSmash's mastery spec, section 2):
 * only a match of 2 players, Quickplay (mode 14) or Battle Arena (20), 60 s or more; 50 for playing it, 50 more for the
 * win, the winner 10 a stock left (30 at most), the loser 10 a stock taken (20 at most; none in a time match); a match a
 * player left: 0 to that player, 50 to the other. What the game cannot know is left out: the first win of the day with
 * the fighter (50 more), the caps (the same pair past 5 matches a day, 2000 points a day, the same network) and the two
 * games' agreement - the lobby's number is the real one. 0 for a match that earns nothing or that is not known. */
int mastery_tag_estimate(const MatchMastery *m, int mode, int players, int seconds);

/* The tag of this game's player for the last match: its fighter (the key, "mario"), its slot in the fight, its points
 * before the match and the estimate above. */
typedef struct {
    int ready;           /* the match's end set it; the points before are known */
    int me;              /* this game's player slot in the fight (0-based) */
    char key[24];        /* its fighter */
    long long before;    /* its mastery points before the match (the lobbies' answer at the match's start) */
    int gained;          /* mastery_tag_estimate */
} MasteryTag;

/* The number a results panel shows: panel_player its player slot, panel_key its fighter's key, after 0 for the panel's
 * "before" number, 1 for its "after" one. 1 with *out when the panel is this game's player's (same slot and fighter, a
 * fighter's other parts count as it: Pyra / Mythra, the Pokemon Trainer's three); 0 otherwise (the game's own number). */
int mastery_tag_panel(const MasteryTag *t, int panel_player, const char *panel_key, int after, uint32_t *out);

/* (hle_rb_core.c) an Online match's first fight starts: the player's points are asked of the lobbies (a thread), and
 * the last match's tag goes */
void mastery_tag_match_start(void);
/* (hle_rb_core.c, hle_online_delay.c) the match's report is made: the tag of this match */
void mastery_tag_match_over(const MatchPlayed *m);
/* SSBU_MASTERY_TAG=0: the tag shows the game's own number, as before; on by default */
int mastery_tag_on(void);
