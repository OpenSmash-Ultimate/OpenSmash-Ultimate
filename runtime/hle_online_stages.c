/* Online in HDR mode, the random stage from HDR's stage pages 1 and 2 and a few of page 3's alone (zigzagulouszagger's
 * request: Quickplay's stage from every stage of the game, in its Battlefield or Omega form, made HDR's competitive ones;
 * the list: tools/hdr.py online_stages).
 *
 * In the game (13.0.5, read off the binary): main+0x3271490 (vector<u64> *out, sorted, kind, form) builds the list of
 * the stages that main+0x32719f0 allows (the stage list's ui_stage_ids, each one's can_select asked with kind 1, its DLC
 * owned with form 1 or 2, its is_usable_flag on one game version), sorted by display order when asked. The random
 * stage's decision, main+0x17934c0, builds one of kind 0 (every stage, can_select not asked) at main+0x1793a70 and
 * draws from it with the game's global generator (main+0x52391c0): that list alone is kept to the list's stages. The
 * game builds kind-0 lists elsewhere too, left as they are: the stage select's squares (main+0x184d1d0, a screen's
 * method, with the Random squares: its list cut, online, HDR's pages lost their Random square and every stage not on
 * the list - the owner's screenshot, 2026-12-14), the most played stage (main+0x2308f28), and two screens' layouts'
 * stage count (main+0x1c2a4b0). Online, those others are said in the log (the first few), should Quickplay draw from one.
 *
 * Here, while the game is connected to the online server and HDR mode wrote its list (tools/hdr.py
 * online_stages: dump/hdr/online_stages.txt, a ui_stage_id a line), the random stage's list keeps only those stages - the game's
 * order, its own checks first (a stage not allowed stays out). Offline, and the stage select anywhere, see every
 * stage, as without it (a mod that takes stages off the stage list takes them off the stage select too).
 * Online, a match's set-up is one game's, sent to the others (each game's generator is its own: two drawing would
 * differ): the match is on the list's stages when this game draws it, and on the other game's pool when that one does.
 * A list none of whose stages is on it is left whole. SSBU_HDR_ONLINE_STAGES=0: off. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"

int online_streams_open(void);   /* (hle_online.c) */

#define POOL_MAX 256
#define RANDOM_CALL 0x7101793a74ull   /* (the return from main+0x17934c0's call at main+0x1793a70: the random stage's list) */
static u64 pool[POOL_MAX];
static int pool_n = -1;

static void pool_load(void) {
    pool_n = 0;
    const char *e = getenv("SSBU_HDR_ONLINE_STAGES");
    if (e && *e == '0') { fprintf(stderr, "[online] HDR stages: off (SSBU_HDR_ONLINE_STAGES=0)\n"); return; }
    FILE *f = fopen("dump/hdr/online_stages.txt", "rb");
    if (!f) return;   /* (not HDR mode: nothing said) */
    char line[256];
    while (fgets(line, sizeof line, f) && pool_n < POOL_MAX) {
        if (line[0] == '#') continue;
        char *end;
        unsigned long long v = strtoull(line, &end, 0);
        if (end != line && v) pool[pool_n++] = v & 0xffffffffffull;
    }
    fclose(f);
    fprintf(stderr, "[online] HDR stages: online, the random stage from HDR's list (%d stages, dump/hdr/online_stages.txt)\n", pool_n);
}

static int in_pool(u64 id) {
    id &= 0xffffffffffull;
    for (int i = 0; i < pool_n; i++)
        if (pool[i] == id) return 1;
    return 0;
}

/* (vector<u64> *out, sorted, kind, form) -> the allowed stages' ui_stage_ids */
/* signature: 16 words, sha256 3311b18e279b3118 */
HLE_WRAP(7103271490) {
    u64 out = c->x[0], from = c->x[30];
    u32 kind = (u32)c->x[2];
    f_7103271490_orig(c);
    if (pool_n < 0) pool_load();
    if (pool_n <= 0 || kind != 0 || !online_streams_open()) return;
    u64 b = ld64(out), e = ld64(out + 8);
    if (from != RANDOM_CALL) {   /* (another kind-0 list: the stage select's, a count...: the game's own) */
        static long other;
        if (other++ < 6) fprintf(stderr, "[online] HDR stages: a list of every stage built online from main+%#llx (%llu stages): left as it is\n",
                                 (unsigned long long)(from - 0x7100000000ull), (unsigned long long)(e >= b ? (e - b) / 8 : 0));
        return;
    }
    if (e < b || (e - b) % 8 || e - b > 8 * 4096) return;
    u64 n = (e - b) / 8, keep = 0;
    for (u64 i = 0; i < n; i++) keep += in_pool(ld64(b + 8 * i));
    static long said;
    if (!keep) {
        if (said++ < 8) fprintf(stderr, "[online] HDR stages: a random stage's list (from main+%#llx) has none of HDR's list: left whole (%llu stages)\n",
                                (unsigned long long)(from - 0x7100000000ull), (unsigned long long)n);
        return;
    }
    u64 w = b;
    for (u64 i = 0; i < n; i++) {
        u64 id = ld64(b + 8 * i);
        if (in_pool(id)) { st64(w, id); w += 8; }
    }
    st64(out + 8, w);
    if (said++ < 8) {
        /* (the stage's form, normal, Battlefield or Omega, comes from the rules' bytes the decision reads, main+0x530a974 to
         * 0x987, next to the chosen stage (rb SEL_CUR, 0x968) and its hazards (SEL_HAZ, 0x985): said with each list, to find
         * which says the form) */
        char rules[3 * 0x20 + 1];
        for (int k = 0; k < 0x20; k++) snprintf(rules + 3 * k, 4, "%02x ", ld8(0x710530a968ull + (u64)k));
        fprintf(stderr, "[online] HDR stages: a random stage's list (from main+%#llx): %llu stages -> %llu, HDR's list (%d of its "
                        "stages; the others not in the game's list); rules main+0x530a968: %s\n", (unsigned long long)(from - 0x7100000000ull),
                (unsigned long long)n, (unsigned long long)keep, pool_n, rules);
        /* (page 4's Training and ShamFight are on the list, but the stage list says neither is usable (is_usable_flag):
         * whether the game's random list has them is said here, the filter only takes stages out) */
        static const u64 page4[2] = {0x116b904091ull, 0x135acf5bcbull};   /* (ui_stage_ids: Training, ShamFight) */
        for (int k = 0; k < 2; k++) {
            int has = 0;
            for (u64 i = 0; i < keep; i++) has |= (ld64(b + 8 * i) & 0xffffffffffull) == page4[k];
            fprintf(stderr, "[online] HDR stages: %s %s in the game's random list\n", k ? "ShamFight" : "Training", has ? "is" : "is not");
        }
    }
}
