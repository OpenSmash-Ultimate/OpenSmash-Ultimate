/* Which of the texture cache's textures are given back (gpu_vk.c, gpu_d3d11.c: textures_give_back, once a frame shown).
 *
 * Every new pair of fighters and stage brought a few hundred textures that nothing let go of until 4,096 were there:
 * after six fights 1.1 GB more on the card (24/12, both renderers). Now a texture goes when no draw has used it
 *  - for SSBU_TEXTURE_KEEP frames shown (3600, a minute; 0: never given back, as before), and
 *  - since the start of the fight before the last one: a rematch, and the way from the fighters' screen through a fight
 *    back to it, find theirs as they left them.
 * Above a budget - an eighth of the card's own memory, 192 MB to 2 GB, SSBU_TEXTURE_BUDGET=<MB> - sooner: those unused for
 * 600 frames and since the last fight's start, and if that is not enough all unused for 600 frames.
 * Only in menus and loading: never while a fight is on or was 120 frames ago (a rollback clears the fight's flag for a
 * frame), never with an online match set up or under way. At most TEX_KEEP_DROPS a frame.
 * One needed again is made from the game's memory before the draw that wants it, as at its first use: no draw is left out.
 * The clock is the cache's own use counter, noted every so many frames: the draws do nothing for this. */
#ifndef GPU_TEXTURE_KEEP_H
#define GPU_TEXTURE_KEEP_H
#include <stdlib.h>
#include <string.h>

#define TEX_KEEP_LOOKS 256   /* textures looked at a frame */
#define TEX_KEEP_DROPS 16
#define TEX_KEEP_MARKS 60
#define TEX_KEEP_QUIET 120
typedef unsigned long long TexKeepU64;
extern TexKeepU64 gfx_stat_tex_back, gfx_stat_tex_back_bytes, gfx_stat_tex_remade;   /* (debug_perf_session.c: the fight's line) */
int game_fight_on(void);
int net_match_now(void);

typedef struct TexKeep {
    int on, level;            /* level: 0 by age, 1 and 2 above the budget */
    TexKeepU64 step, frames;  /* a mark every `step` frames shown */
    TexKeepU64 budget;
    TexKeepU64 mark[TEX_KEEP_MARKS + 1];   /* the use counter then, the newest first */
    TexKeepU64 fight[2];      /* ... at the start of the last fight, and of the one before */
    unsigned quiet, at;       /* frames since a fight; the next texture to look at */
    int fought, fighting;
    TexKeepU64 pass_bytes, bytes;   /* textures' bytes, summed while going round; the last whole round's */
    unsigned pass_drops;
} TexKeep;

static void tex_keep_start(TexKeep *k, TexKeepU64 card_bytes) {
    const char *e = getenv("SSBU_TEXTURE_KEEP"), *b = getenv("SSBU_TEXTURE_BUDGET");
    long long keep = e && *e ? atoll(e) : 3600;
    memset(k, 0, sizeof *k);
    k->on = keep > 0 ? 1 : -1;
    k->step = keep >= 2 * TEX_KEEP_MARKS ? (TexKeepU64)keep / TEX_KEEP_MARKS : 1;
    k->budget = card_bytes / 8;
    if (k->budget < 192ull << 20) k->budget = 192ull << 20;
    if (k->budget > 2048ull << 20) k->budget = 2048ull << 20;
    if (b && atoll(b) > 0) k->budget = (TexKeepU64)atoll(b) << 20;
    k->fight[0] = k->fight[1] = ~0ull;   /* (no fight yet: by age alone) */
    k->quiet = TEX_KEEP_QUIET;
}

/* A frame was shown, the cache's use counter at `tick`. 1: textures may go now. */
static int tex_keep_frame(TexKeep *k, TexKeepU64 tick) {
    if (k->on < 0) return 0;
    if (k->frames++ % k->step == 0) {
        memmove(&k->mark[1], &k->mark[0], sizeof k->mark - sizeof k->mark[0]);
        k->mark[0] = tick;
    }
    if (game_fight_on()) {
        if (!k->fighting) {
            k->fight[1] = k->fought ? k->fight[0] : 0;
            k->fight[0] = tick;
            k->fought = k->fighting = 1;
        }
        k->quiet = 0;
        return 0;
    }
    if (k->quiet < TEX_KEEP_QUIET) { k->quiet++; return 0; }
    k->fighting = 0;
    return !net_match_now();
}

/* May a texture last used at `used` go? */
static int tex_keep_old(const TexKeep *k, TexKeepU64 used) {
    unsigned soon = (unsigned)(600 / k->step) + 1;
    if (soon > TEX_KEEP_MARKS) soon = TEX_KEEP_MARKS;
    if (used < k->mark[TEX_KEEP_MARKS] && used < k->fight[1]) return 1;
    if (k->level >= 1 && used < k->mark[soon] && used < k->fight[0]) return 1;
    return k->level >= 2 && used < k->mark[soon];
}

/* The next texture to look at of `n`, or -1: a round is over (then the budget is looked at again). */
static int tex_keep_next(TexKeep *k, unsigned n) {
    if (k->at < n) return (int)k->at++;
    k->bytes = k->pass_bytes;
    if (k->bytes <= k->budget) k->level = 0;
    else if (!k->pass_drops && k->level < 2) k->level++;
    k->at = 0; k->pass_bytes = 0; k->pass_drops = 0;
    return -1;
}

/* Those given back, remembered by a hash each to count the ones made again. */
static unsigned tex_keep_gone[16384];
static unsigned tex_keep_hash(TexKeepU64 guest, const unsigned *tic) {
    TexKeepU64 h = guest * 0x9E3779B97F4A7C15ull;
    for (int i = 0; i < 8; i++) h = (h ^ tic[i]) * 0x100000001B3ull;
    return (unsigned)(h >> 32) | 1;
}
static void tex_keep_dropped(TexKeep *k, TexKeepU64 guest, const unsigned *tic, TexKeepU64 bytes) {
    unsigned h = tex_keep_hash(guest, tic);
    tex_keep_gone[h >> 1 & 16383] = h;
    k->pass_drops++;
    gfx_stat_tex_back++;
    gfx_stat_tex_back_bytes += bytes;
}
static void tex_keep_made(TexKeepU64 guest, const unsigned *tic) {
    if (!gfx_stat_tex_back) return;
    unsigned h = tex_keep_hash(guest, tic), *g = &tex_keep_gone[h >> 1 & 16383];
    if (*g == h) { *g = 0; gfx_stat_tex_remade++; }
}
#endif
