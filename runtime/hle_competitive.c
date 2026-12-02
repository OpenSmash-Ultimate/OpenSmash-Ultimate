/* Competitive rules (SSBU_COMPETITIVE=1): no Final Smash meter, no items, no stage hazards, no stage morph and no pause,
 * whatever ruleset the player picked or the room host sent. Ported from SSBU Arena's competitive.c; the rule bytes and addresses
 * were checked on 13.0.5 (docs/research/m98-4-ranked-rule-hash.md in the notes repo).
 *
 * The rule lives in three copies of one struct in the game's data (13.0.4 0x710530454c, 0x7105309924, 0x710530f49c; 13.0.5 is
 * the data page 0x1000 later, game_addr()). The settings bytes cleared: + 0x5f charge (Final Smash meter), + 0x61 stage_gimmick
 * (hazards), + 0x63 change_stage (morph), + 0x65 can_pause, + 0x68 item frequency. The match block's item frequency
 * (MATCH_BLOCK + 0x54) is cleared too: a saved ruleset keeps its own and items still came out without it.
 *
 * Where: the player record builder runs once per player as a match is set up, before the battle takes its copy of the rule, and
 * the graphics frame end runs once a frame (also on a rollback's re-run frames, in the same order on both peers, so the rule
 * stays identical); both clear. The rule editor still shows the player's choices: the match does not read what it shows.
 * Both players of a rollback match must run it (the rules must match): the rollback hello carries the profile and its hash (hle_rb_net.c rbn_comp_hash), and a flagged game refuses a peer without them. */
#include <stdio.h>
#include <stdlib.h>

#include "frame_hooks.h"
#include "game_addr.h"
#include "hle_rb_net.h"

enum { COMP_ORDER = 300 };   /* (after rollback, netplay and the fight test: it only writes rule bytes) */
static const u64 rule_copy[3] = {0x710530454cull, 0x7105309924ull, 0x710530f49cull};   /* 13.0.4's; game_addr() moves them */

static u64 cleared_total;
static void comp_clear(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    u64 n = 0;
    for (int i = 0; i < 3; i++) {
        u64 r = game_addr(rule_copy[i]);
        if (!r) continue;
        static const int off[] =  /* keep in step with rbn_comp_hash's field list (hle_rb_net.c) */  {0x5f, 0x61, 0x63, 0x65, 0x68};
        for (unsigned k = 0; k < sizeof off / sizeof off[0]; k++)
            if (ld8(r + off[k])) { st8(r + off[k], 0); n++; }
    }
    u64 items = GAME_ADDR(MATCH_BLOCK) + 0x54;
    if (ld32(items)) { st32(items, 0); n++; }
    if (n && cleared_total++ < 20) fprintf(stderr, "[competitive] cleared %llu rule value(s) (FS meter, items, hazards, morph, pause)\n", (unsigned long long)n);
}

/* (main, before the game runs) */
void competitive_start(void) {
    const char *e = getenv("SSBU_COMPETITIVE");
    if (!e || e[0] != '1') return;
    fprintf(stderr, "[competitive] SSBU_COMPETITIVE=1 (profile 1): no Final Smash meter, items, hazards, stage morph or pause\n");
    rbn_comp_profile = 1;   /* (the rollback handshake compares it: hle_rb_net.h) */
    frame_hook_add(FRAME_HOOK_RECORD, COMP_ORDER, comp_clear, comp_clear, NULL);   /* (before and after the record builder) */
    frame_hook_add(FRAME_HOOK_END, COMP_ORDER, comp_clear, NULL, NULL);
}
