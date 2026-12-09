/* OpenSmash mastery points on the Online results' tag: the numbers, without the game (mastery_tag.h). The formula is
 * the lobbies' (OpenSmash's mastery spec, section 2); the game never sends a number, this is only what its own tag shows
 * until the launcher, the site and Rich Presence have the lobby's. */
#include <string.h>

#include "mastery_tag.h"
#include "net_discord_core.h"   /* (discord_fighter_of_key: a fighter's other parts count as it) */

#define MT_BASE 50
#define MT_WIN 50
#define MT_WIN_STOCK 10
#define MT_WIN_STOCK_MAX 30
#define MT_LOSE_STOCK 10
#define MT_LOSE_STOCK_MAX 20

static int mt_min(int a, int b) { return a < b ? a : b; }

int mastery_tag_estimate(const MatchMastery *m, int mode, int players, int seconds) {
    if (!m || !m->have || m->n != 2 || players != 2 || (mode != 14 && mode != 20) || seconds < 60) return 0;
    int me = m->me;
    if (me < 0 || me > 1) return 0;
    if (m->end == MASTERY_END_LEFT) return m->left == me ? 0 : MT_BASE;
    int w = m->p[0].place == 1 && m->p[1].place == 2 ? 0 : m->p[1].place == 1 && m->p[0].place == 2 ? 1 : -1;
    int ss = m->stock_start, p = MT_BASE;
    if (w < 0) return p;                     /* (no winner known: a tie, a time match's) */
    if (w == me) {
        p += MT_WIN;
        if (ss > 0) p += mt_min(MT_WIN_STOCK_MAX, MT_WIN_STOCK * mt_min(m->p[me].stocks, ss));
    } else if (ss > 0) {
        int taken = ss - mt_min(m->p[w].stocks, ss);
        p += mt_min(MT_LOSE_STOCK_MAX, MT_LOSE_STOCK * taken);
    }
    return p;
}

int mastery_tag_panel(const MasteryTag *t, int panel_player, const char *panel_key, int after, uint32_t *out) {
    if (!t || !t->ready || panel_player != t->me || !panel_key || !panel_key[0] || !t->key[0]) return 0;
    if (strcmp(panel_key, t->key)) {
        int a = discord_fighter_of_key(panel_key), b = discord_fighter_of_key(t->key);
        if (a < 0 || a != b) return 0;
    }
    long long v = t->before + (after ? t->gained : 0);
    *out = v < 0 ? 0u : v > 4294967295ll ? 4294967295u : (uint32_t)v;
    return 1;
}
