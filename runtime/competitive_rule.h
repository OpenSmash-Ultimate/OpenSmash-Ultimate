/* The competitive profile's rule (SSBU_COMPETITIVE=1, hle_competitive.c): SSBU Arena 0.2.78's official ranked rule, the
 * values its owner confirmed on 2026-11-27: 1 on 1, stock, 3 stocks, 7:00, launch rate 1.0x, no items (the whole item list
 * off), no Final Smash meter, no stage hazards, no stage morph, no pause. Ported from SSBU Arena's runtime/ranked_rule.h
 * (feat/ranked-rule-0278, 61182c2). Pure logic, no game memory: hle_competitive.c writes the image into the game's rule
 * copies and reads them back for the hash, hle_rb_net.c hashes the profile for the rollback hello, and tools/dev/rbnettest.c
 * runs these functions alone. Nothing here is game data: these are the profile's chosen values and the layout they go in.
 *
 * The game keeps its current rule in three copies of one struct in its data (13.0.4 0x710530454c, 0x7105309924,
 * 0x710530f49c; 13.0.5 has them one page later, game_addr()); their settings are + 0x50 .. + 0x87 (0x38 bytes). A save's
 * rule set entry holds the same bytes at + 0x10 .. + 0x47, so the field offsets below were read off the game's rule loader
 * and the save's store function and checked against 12 saves in Arena's save research. CR_IMAGE is that block, one byte per
 * field. A field marked LOW or MEDIUM is one whose meaning is inferred; such fields hold what the game's own Rulesets editor
 * writes in every set it makes, so the block is a rule the game itself could have made.
 *
 * Arena's two sources of a rule, which this replaces: in the game's own Online mode the gathering's, built from the host's
 * Quickplay preferred rules (save 0x3c5e20); in the classic path each player's own last Smash rule set (the copies). With
 * only some fields forced, the launch rate, the item list and the fields not understood came from those, and two games
 * could even simulate different fights. Forcing the whole block on both games makes their rule the same whatever the saves.
 * The Quickplay preferred rules are not written: their bytes are not mapped, and the match plays the copies anyway.
 *
 * Two hashes:
 *   cr_hash: the rule a game really played, 32-bit FNV-1a over a version byte, the three copies' blocks as read back at the
 *            fight's start, the match block's rule header (+ 5 rule kind, + 0x48 time limit in frames, + 0x4c stocks,
 *            + 0x54 item frequency) and the hazards switch. The same layout as Arena's rr_hash, so the official rule gives
 *            the same value on both products (CR_OFFICIAL_HASH, Arena's RR_OFFICIAL_HASH): a later server report can
 *            compare it as Arena's server does.
 *   cr_profile_hash: what the rollback hello carries (bytes 36-39): the profile's version, every value it enforces and
 *            the game's integrity (hle_competitive.c: the build, no mods or plugins, the game data), so two games that
 *            force different values, or run another build or other game data, never agree. */
#pragma once
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#define CR_OFF 0x50                 /* the settings block inside the game's rule struct */
#define CR_LEN 0x38
#define CR_VERSION 1                /* cr_hash's layout (Arena's RR_VERSION 1: change both together, or the values part) */

/* field offsets inside the block (memory + 0x50 + k = save entry + 0x10 + k) */
enum {
    CR_MODE = 0x00, CR_STYLE = 0x01, CR_SQUAD = 0x02, CR_U13 = 0x03, CR_TIME = 0x04 /* u16 LE */, CR_STOCK = 0x06, CR_HP = 0x07,
    CR_WINS = 0x08, CR_U19 = 0x09, CR_CPU = 0x0a, CR_U1B = 0x0b, CR_STAGESEL = 0x0c, CR_TEAMATK = 0x0d, CR_LAUNCH = 0x0e,
    CR_FSMETER = 0x0f, CR_U20 = 0x10, CR_HAZARDS = 0x11, CR_U22 = 0x12, CR_MORPH = 0x13, CR_U24 = 0x14, CR_PAUSE = 0x15,
    CR_U26 = 0x16, CR_U27 = 0x17, CR_ITEMFREQ = 0x18, CR_PAD = 0x19 /* 3 bytes */, CR_ITEMLIST = 0x1c /* 28 bytes, to the end */
};
#define CR_ITEM_BYTES 12            /* the item bits of the list: bits 0 .. 95 */

static const uint8_t CR_IMAGE[CR_LEN] = {
    [CR_MODE]     = 0,              /* mode: 0 melee (here 1 on 1); 1 team, 2 tournament (HIGH) */
    [CR_STYLE]    = 1,              /* style: 1 stock (0 time, 2 stamina) (HIGH) */
    [CR_SQUAD]    = 0,              /* Squad Strike style: not used by Smash (MEDIUM) */
    [CR_U13]      = 0,              /* not understood: garbage in the game's own sets, never read as far as known (LOW) */
    [CR_TIME]     = 420 & 0xff,     /* u16 time limit in seconds: 420 = 7:00 (HIGH) */
    [CR_TIME + 1] = 420 >> 8,
    [CR_STOCK]    = 3,              /* stocks (HIGH) */
    [CR_HP]       = 5,              /* stamina HP index: 5 = 150 HP, the game's default (stamina only) (HIGH) */
    [CR_WINS]     = 0,              /* "win_1 .. win_5": 0 = one game, the game's default (MEDIUM / LOW) */
    [CR_U19]      = 0,              /* a bool: the game's default 0 (LOW) */
    [CR_CPU]      = 2,              /* CPU level index: 2 = level 3, the game's default (HIGH) */
    [CR_U1B]      = 0,              /* an enum 0..2: the game's default 0 (LOW) */
    [CR_STAGESEL] = 0,              /* stage selection: 0, the game's default (MEDIUM) */
    [CR_TEAMATK]  = 1,              /* team attack on, the doubles standard; nothing in 1 on 1 (HIGH) */
    [CR_LAUNCH]   = 10,             /* launch rate x10: 10 = 1.0x (HIGH) */
    [CR_FSMETER]  = 0,              /* Final Smash meter off (HIGH) */
    [CR_U20]      = 0,              /* an enum 0..1: the game's default 0 (LOW) */
    [CR_HAZARDS]  = 0,              /* stage hazards off (HIGH) */
    [CR_U22]      = 1,              /* not set by the loader: the game's default 1 (LOW) */
    [CR_MORPH]    = 0,              /* stage morph off (MEDIUM) */
    [CR_U24]      = 0,              /* an enum 0..10: 0 in every set the game's editor made (LOW) */
    [CR_PAUSE]    = 0,              /* pause off (HIGH) */
    [CR_U26]      = 0,              /* a bool: the game's default 0 (LOW) */
    [CR_U27]      = 1,              /* a bool: the game's default 1 (LOW) */
    [CR_ITEMFREQ] = 0,              /* item frequency / switch: 0 = no items (MEDIUM) */
    /* CR_PAD: 0. The item list: bits 0 .. 95 (bytes 0 .. 11) off, so no item can appear (the items are the first ~82 bits:
     * players' "no items" sets clear bytes 0 .. 9 and two bits of 10). Bits 96 .. 223 stay as the game's own sets with
     * items off have them (all on but one bit, 0x7f at byte 26): probably not items (MEDIUM: likely the stage list). */
    [CR_ITEMLIST + 12] = 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x7f, 0xff,
};

/* the match block's rule header as the rule gives it, written at the match set-up (the header is built from the copies
 * before the player records; Arena's SSBU_ONLINE_RULES writes the same values) */
#define CR_MB_KIND   1u                 /* match block + 5: rule kind 1 (stock) */
#define CR_MB_TIME   (420u * 60u)       /* + 0x48: the time limit in frames */
#define CR_MB_STOCK  3u                 /* + 0x4c */
#define CR_MB_ITEMS  0u                 /* + 0x54: item frequency, none */
#define CR_HAZ       0u                 /* the hazards switch (13.0.4 0x7105309985: copy 1's + 0x61) */
/* each player's panel state, which the record builder reads: + 5 rule kind, + 8 time (u16, seconds), + 0xa stocks */
#define CR_PANEL_KIND  1u
#define CR_PANEL_TIME  420u
#define CR_PANEL_STOCK 3u

typedef struct {
    uint8_t copy[3][CR_LEN];            /* the three rule copies' + 0x50 .. + 0x87, as read back */
    uint8_t mb_kind; uint32_t mb_time, mb_stock, mb_items; uint8_t hazards;
} CrPlayed;

static inline uint32_t cr_fnv(uint32_t h, const void *p, size_t n) {
    const uint8_t *b = (const uint8_t *)p;
    for (size_t i = 0; i < n; i++) { h ^= b[i]; h *= 0x01000193u; }
    return h;
}
static inline uint32_t cr_fnv_u32(uint32_t h, uint32_t v) { uint8_t b[4] = {(uint8_t)v, (uint8_t)(v >> 8), (uint8_t)(v >> 16), (uint8_t)(v >> 24)}; return cr_fnv(h, b, 4); }
static inline uint32_t cr_hash(const CrPlayed *p) {
    uint32_t h = 0x811c9dc5u; uint8_t v = CR_VERSION;
    h = cr_fnv(h, &v, 1);
    for (int i = 0; i < 3; i++) h = cr_fnv(h, p->copy[i], CR_LEN);
    h = cr_fnv(h, &p->mb_kind, 1);
    h = cr_fnv_u32(h, p->mb_time); h = cr_fnv_u32(h, p->mb_stock); h = cr_fnv_u32(h, p->mb_items);
    h = cr_fnv(h, &p->hazards, 1);
    return h;
}
static inline void cr_official(CrPlayed *p) {
    memset(p, 0, sizeof *p);
    for (int i = 0; i < 3; i++) memcpy(p->copy[i], CR_IMAGE, CR_LEN);
    p->mb_kind = CR_MB_KIND; p->mb_time = CR_MB_TIME; p->mb_stock = CR_MB_STOCK; p->mb_items = CR_MB_ITEMS; p->hazards = CR_HAZ;
}
static inline uint32_t cr_official_hash(void) { CrPlayed p; cr_official(&p); return cr_hash(&p); }
/* the official rule's hash, pinned (rbnettest checks cr_official_hash() against it; Arena's RR_OFFICIAL_HASH, the value its
 * server compares) */
#define CR_OFFICIAL_HASH 0xedc75c77u

/* The hello's profile hash: the profile's version, each value it enforces (the block `img`, the match block's and the
 * panels' values) and `integrity` (hle_competitive.c comp_integrity; 0 before it is known). A different number, any
 * different value or another integrity gives another hash, so the handshake pairs only games that enforce the same rule
 * on the same build and game data. */
static inline uint32_t cr_profile_hash(int profile, const uint8_t img[CR_LEN], uint32_t integrity) {
    uint32_t h = 0x811c9dc5u;
    h = cr_fnv(h, "competitive", 11);
    h = cr_fnv_u32(h, (uint32_t)profile);
    h = cr_fnv(h, img, CR_LEN);
    h = cr_fnv_u32(h, CR_MB_KIND); h = cr_fnv_u32(h, CR_MB_TIME); h = cr_fnv_u32(h, CR_MB_STOCK); h = cr_fnv_u32(h, CR_MB_ITEMS);
    h = cr_fnv_u32(h, CR_HAZ);
    h = cr_fnv_u32(h, CR_PANEL_KIND); h = cr_fnv_u32(h, CR_PANEL_TIME); h = cr_fnv_u32(h, CR_PANEL_STOCK);
    h = cr_fnv_u32(h, integrity);
    return h;
}

/* a block's main values, for the log */
static inline int cr_items_off(const uint8_t b[CR_LEN]) { for (int k = 0; k < CR_ITEM_BYTES; k++) if (b[CR_ITEMLIST + k]) return 0; return 1; }
static inline void cr_describe(const uint8_t b[CR_LEN], char *out, size_t n) {
    unsigned t = (unsigned)(b[CR_TIME] | b[CR_TIME + 1] << 8);
    snprintf(out, n, "mode %u, style %u, %u:%02u, %u stocks, launch %u.%ux, FS meter %u, hazards %u, morph %u, pause %u, team attack %u, items %u (list %s)",
             b[CR_MODE], b[CR_STYLE], t / 60, t % 60, b[CR_STOCK], b[CR_LAUNCH] / 10u, b[CR_LAUNCH] % 10u, b[CR_FSMETER], b[CR_HAZARDS],
             b[CR_MORPH], b[CR_PAUSE], b[CR_TEAMATK], b[CR_ITEMFREQ], cr_items_off(b) ? "off" : "on");
}
/* the first offset where two blocks differ (-1: none), for the log */
static inline int cr_first_diff(const uint8_t a[CR_LEN], const uint8_t b[CR_LEN]) { for (int k = 0; k < CR_LEN; k++) if (a[k] != b[k]) return k; return -1; }
