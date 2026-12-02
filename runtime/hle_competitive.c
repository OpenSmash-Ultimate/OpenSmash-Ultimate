/* Competitive rules (SSBU_COMPETITIVE=1): every match plays SSBU Arena 0.2.78's official ranked rule (competitive_rule.h:
 * 1 on 1 stock, 3 stocks, 7:00, launch rate 1.0x, no items, no Final Smash meter, no hazards, no stage morph, no pause),
 * whatever ruleset the player picked or the room host sent. Ported from SSBU Arena's competitive.c and ranked_rule.c; the
 * rule copies and the match block were checked on 13.0.5 (docs/research/m98-4-ranked-rule-hash.md in the notes repo, and
 * the "[competitive] the game's rule" line below, which decodes the player's own rule as the game loads it).
 *
 * The rule lives in three copies of one struct in the game's data (13.0.4 0x710530454c, 0x7105309924, 0x710530f49c; 13.0.5 is
 * the data page 0x1000 later, game_addr()). Profile 1 cleared five of their bytes; with only part of the rule forced the
 * launch rate, the item list and the fields not understood still came from each player's save (Arena found two games
 * simulating different fights that way), so profile 2 keeps the whole settings block (+ 0x50 .. + 0x87) at the image.
 * The match block's rule header (+ 5 rule kind, + 0x48 time, + 0x4c stocks, + 0x54 item frequency) and each player's panel
 * state (+ 5 rule kind, + 8 time, + 0xa stocks) are written as the match is set up: the header is built from the copies
 * before the records, the records from the panels, so a set-up that started from the player's own rule still plays this one.
 *
 * Where: the player record builder runs once per player as a match is set up, before the battle takes its copy of the rule,
 * and the graphics frame end runs once a frame (also on a rollback's re-run frames, in the same order on both peers, so the
 * rule stays identical); both write the image. No thread, no polling. The rule editor still shows and saves the player's
 * choices: it works on its own buffer, and the save's rule sets are never written here.
 * Both players of a rollback match must run it (the rules must match): the rollback hello carries the profile hash
 * (hle_rb_net.c rbn_comp_hash, which covers the values enforced), and a flagged game refuses a peer without the same one.
 *
 * At each fight's start the rule really played is read back and hashed (cr_hash, the layout of Arena's rule hash, so the
 * official rule gives CR_OFFICIAL_HASH as on Arena) and logged once; competitive_rule_last() keeps it for a later report. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "competitive_rule.h"
#include "frame_hooks.h"
#include "game_addr.h"
#include "hle_rb_net.h"
#include "host.h"

enum { COMP_ORDER = 300 };   /* (after rollback, netplay and the fight test: it only writes rule bytes) */
static const u64 rule_copy[3] = {0x710530454cull, 0x7105309924ull, 0x710530f49cull};   /* 13.0.4's; game_addr() moves them */

static u64 copy_block(int i) { u64 r = game_addr(rule_copy[i]); return r ? r + CR_OFF : 0; }

/* The image on the three copies; a copy that differs is written again (the game loads the player's rule into them at boot and
 * when a ruleset is picked). The first few times, the rule the game had put there is logged, decoded: on 13.0.5 that is the
 * check that the copies and the field offsets are where this file says (a player's rule reads as one: sane time, stocks,
 * launch rate). */
static int said_game_rule;
static void comp_keep(void) {
    for (int i = 0; i < 3; i++) {
        u64 b = copy_block(i);
        if (!b || !memcmp(P(u8, b), CR_IMAGE, CR_LEN)) continue;
        if (said_game_rule < 6) {
            char t[240]; cr_describe(P(u8, b), t, sizeof t);
            int d = cr_first_diff(P(u8, b), CR_IMAGE);
            fprintf(stderr, "[competitive] the game's rule on copy %d (%#llx): %s; the competitive rule written over it (first difference at + 0x%x)\n",
                    i, (unsigned long long)(b - CR_OFF), t, CR_OFF + d);
            said_game_rule++;
        }
        memcpy(P(u8, b), CR_IMAGE, CR_LEN);
    }
}

/* the match block's rule header (a set-up's) */
static void comp_header(void) {
    u64 mb = GAME_ADDR(MATCH_BLOCK);
    if (ld8(mb + 5) != CR_MB_KIND) st8(mb + 5, (u8)CR_MB_KIND);
    if (ld32(mb + 0x48) != CR_MB_TIME) st32(mb + 0x48, CR_MB_TIME);
    if (ld32(mb + 0x4c) != CR_MB_STOCK) st32(mb + 0x4c, CR_MB_STOCK);
    if (ld32(mb + 0x54) != CR_MB_ITEMS) st32(mb + 0x54, CR_MB_ITEMS);
}

static int played_pending;               /* a match was set up: its rule is hashed at its fight's start */
static volatile LONG played_have, played_hash;
static int set_ups;

/* the record builder (args: x0 the panel state, x1 the player): before it, the copies, the header and this player's panel;
 * after it, the copies and the header again (the builder is the game's: nothing it does is left to stand) */
static void comp_record_before(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)ctx;
    u64 st = args[0];
    int idx = (int)args[1];
    if (idx == 0) {
        u64 mb = GAME_ADDR(MATCH_BLOCK);
        if (set_ups++ < 20)
            fprintf(stderr, "[competitive] match set-up: the header had rule kind %u, time %u frames, %u stocks, items %u: the competitive rule's written\n",
                    ld8(mb + 5), ld32(mb + 0x48), ld32(mb + 0x4c), ld32(mb + 0x54));
        played_pending = 1; InterlockedExchange(&played_have, 0);
    }
    comp_keep();
    comp_header();
    if (st) { st8(st + 5, (u8)CR_PANEL_KIND); st16(st + 8, (u16)CR_PANEL_TIME); st8(st + 0xa, (u8)CR_PANEL_STOCK); }
}
static void comp_record_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    comp_keep();
    comp_header();
}

int game_fight_on(void);   /* (hle_fight_test.c: the game's ready-go flag, read at each frame end) */
/* the rule a match really plays, read back at its fight's start (read only) */
static void comp_played(void) {
    CrPlayed p; memset(&p, 0, sizeof p);
    for (int i = 0; i < 3; i++) { u64 b = copy_block(i); if (b) memcpy(p.copy[i], P(u8, b), CR_LEN); }
    u64 mb = GAME_ADDR(MATCH_BLOCK);
    p.mb_kind = ld8(mb + 5); p.mb_time = ld32(mb + 0x48); p.mb_stock = ld32(mb + 0x4c); p.mb_items = ld32(mb + 0x54);
    p.hazards = ld8(GAME_ADDR(STAGE_HAZARDS));
    u32 h = cr_hash(&p);
    InterlockedExchange(&played_hash, (LONG)h); InterlockedExchange(&played_have, 1);
    char t[240]; cr_describe(p.copy[1], t, sizeof t);
    int same = !memcmp(p.copy[0], p.copy[1], CR_LEN) && !memcmp(p.copy[1], p.copy[2], CR_LEN);
    fprintf(stderr, "[competitive] fight start: rule hash %08x (the official %08x: %s); copy 1: %s%s; match block: kind %u, time %u frames, %u stocks, items %u; hazards switch %u\n",
            h, CR_OFFICIAL_HASH, h == CR_OFFICIAL_HASH ? "the official rule" : "NOT the official rule", t, same ? "" : " (the three copies differ)",
            p.mb_kind, p.mb_time, p.mb_stock, p.mb_items, p.hazards);
}
static void comp_frame_end(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    comp_keep();
    u64 items = GAME_ADDR(MATCH_BLOCK) + 0x54;   /* (the item frequency, every frame as profile 1 did: items came out without it) */
    if (ld32(items) != CR_MB_ITEMS) st32(items, CR_MB_ITEMS);
    if (played_pending && game_fight_on()) { played_pending = 0; comp_played(); }
}

/* The hash of the rule the last match really played (cr_hash, read at its fight's start): 1 and *hash, or 0 when none was
 * taken (the profile off, or no fight yet since the last set-up). For a later result report to the server, as Arena's RH. */
int competitive_rule_last(uint32_t *hash) {
    if (!played_have) return 0;
    *hash = (uint32_t)played_hash;
    return 1;
}

/* (main, before the game runs) */
void competitive_start(void) {
    const char *e = getenv("SSBU_COMPETITIVE");
    if (!e || e[0] != '1') return;
    rbn_comp_profile = 2;   /* (the rollback handshake compares its hash: hle_rb_net.h) */
    char t[240]; cr_describe(CR_IMAGE, t, sizeof t);
    fprintf(stderr, "[competitive] SSBU_COMPETITIVE=1 (profile %d, hash %08x): every match plays the competitive rule: %s\n",
            rbn_comp_profile, rbn_comp_hash(), t);
    frame_hook_add(FRAME_HOOK_RECORD, COMP_ORDER, comp_record_before, comp_record_after, NULL);
    frame_hook_add(FRAME_HOOK_END, COMP_ORDER, comp_frame_end, NULL, NULL);
}
