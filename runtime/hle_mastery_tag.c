/* OpenSmash mastery points on the Online results' tag, the game's side (mastery_tag.h; the numbers: net_mastery_tag.c).
 *
 * The Online results show a tag per player with its Global Smash Power, before and after the match (the page a player
 * opens with A on the winner screen; SSBU Arena found it on 13.0.4 and it is at the same place in 13.0.5): the page,
 * main+0x1d5aa30 (its object: + 4 the player's slot, + 0x80 its fighter's ui_chara), asks main+0x17d1480 (the rating ->
 * the number shown, category 0x15 the fighter GSP) for the "before" number at main+0x1d5add0 and for the "after" one at
 * main+0x1d5ae10, from its table at main+0x5313f78 / + 0x7c (0xb0 a player), and counts from one to the other.
 * OpenSmash has no GSP any more: each fighter's MASTERY POINTS, counted by the lobbies (they only go up). So that
 * function is wrapped: asked from those two calls for this game's player (its slot and fighter), it answers the player's
 * mastery points of that fighter before the match and those plus what the match should earn (mastery_tag_estimate, the
 * lobbies' formula without the first win of the day and the caps) - the tag counts up to it. Everything else - the other
 * players' tags, every other caller, a match the lobbies do not count, points not known (no account ticket, no answer,
 * a server of the player's own) - gets the game's own number, as before.
 * The points before: GET /mastery/me on the official lobbies with the account's ticket (net_discord.c
 * discord_mastery_fetch, summed as the launcher and Rich Presence sum them), asked on a thread when an Online match's
 * first fight starts (hle_rb_core.c ms_fight_start). The match: what hle_rb_core.c saw of it, the report's
 * (online_report_match, hle_online_delay.c online_match_over), one line in the log "[mastery] tag: ...".
 * SSBU_MASTERY_TAG=0: the game's own numbers (as 0.5.x). Nothing of the fight or of the game's records is written: the
 * numbers shown only. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "mastery_tag.h"
#include "net_discord.h"

#define TAG_BEFORE_RET 0x7101d5add4ull   /* (the page's "before" call's return address) */
#define TAG_AFTER_RET  0x7101d5ae14ull   /* (its "after" one) */
#define TAG_TABLE 0x71052C5180ull         /* (the results table both calls index: x8 = its row of the player's slot, x10 = it) */
#define TAG_ROW 0xb0ull                  /* (a row: one player) */
#define TAG_SLOTS 8
#define TAG_CATEGORY_FIGHTER 0x15

int mastery_tag_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_MASTERY_TAG"); on = !(e && *e == '0'); }
    return on;
}

#ifdef _WIN32
static SRWLOCK tag_lock = SRWLOCK_INIT;
static struct {
    int pending;                 /* a match's end said who and what (pending until the points before are here) */
    int me, gained;
    char key[24];
    int fetched;                 /* the lobbies' answer of this match's start is here */
    DiscordMastery points;       /* (that answer) */
    unsigned gen;                /* (a match start: an older fetch's answer is not this match's) */
} tag;
static volatile LONG tag_fetching;

static DWORD WINAPI tag_fetch(LPVOID arg) {
    unsigned gen = (unsigned)(uintptr_t)arg;
    static DiscordMastery got;   /* (one fetch at a time: tag_fetching) */
    int ok = discord_mastery_fetch(&got);
    AcquireSRWLockExclusive(&tag_lock);
    if (ok && gen == tag.gen) { tag.points = got; tag.fetched = 1; }
    ReleaseSRWLockExclusive(&tag_lock);
    fprintf(stderr, "[mastery] tag: the player's points %s\n", ok ? "came from the lobbies" : "are not known (no ticket, or no lobby answered): the tag shows the game's own number");
    InterlockedExchange(&tag_fetching, 0);
    return 0;
}
void mastery_tag_match_start(void) {
    if (!mastery_tag_on()) return;
    AcquireSRWLockExclusive(&tag_lock);
    tag.pending = 0; tag.fetched = 0; tag.gen++;
    unsigned gen = tag.gen;
    ReleaseSRWLockExclusive(&tag_lock);
    if (InterlockedCompareExchange(&tag_fetching, 1, 0) != 0) return;   /* (one asking already: its answer is dropped, gen) */
    HANDLE th = CreateThread(NULL, 0, tag_fetch, (LPVOID)(uintptr_t)gen, 0, NULL);
    if (th) CloseHandle(th);
    else InterlockedExchange(&tag_fetching, 0);
}
void mastery_tag_match_over(const MatchPlayed *m) {
    if (!mastery_tag_on() || !m || !m->mastery.have) return;
    const MatchMastery *x = &m->mastery;
    if (x->me < 0 || x->me >= x->n || x->me >= MASTERY_PLAYERS || !x->p[x->me].fighter[0]) return;
    int gained = mastery_tag_estimate(x, m->mode, m->players, m->seconds);
    AcquireSRWLockExclusive(&tag_lock);
    tag.pending = 1; tag.me = x->me; tag.gained = gained;
    snprintf(tag.key, sizeof tag.key, "%s", x->p[x->me].fighter);
    int fetched = tag.fetched;
    unsigned gen = tag.gen;
    ReleaseSRWLockExclusive(&tag_lock);
    /* (a match of the game's own netcode - Quickplay of 3-4, a 1v1 with rollback off - has no rollback fight start, so no
     * one asked the points before: asked now, the results page comes seconds later. Its estimate is 0 (the lobbies count
     * only 2-player matches), so points the lobby may already have counted are not shown twice.) */
    if (!fetched && InterlockedCompareExchange(&tag_fetching, 1, 0) == 0) {
        HANDLE th = CreateThread(NULL, 0, tag_fetch, (LPVOID)(uintptr_t)gen, 0, NULL);
        if (th) CloseHandle(th);
        else InterlockedExchange(&tag_fetching, 0);
    }
    fprintf(stderr, "[mastery] tag: this match, player %d (%s): +%d points by the lobbies' formula (mode %d, %d players, %d s)%s\n",
            x->me + 1, x->p[x->me].fighter, gained, m->mode, m->players, m->seconds, fetched ? "" : "; the points before not here yet");
}
/* the tag of this match, 1 when it can be shown (the points before here) */
static int tag_now(MasteryTag *t) {
    memset(t, 0, sizeof *t);
    AcquireSRWLockShared(&tag_lock);
    if (tag.pending && tag.fetched) {
        long long pts = 0;
        int kind = discord_fighter_of_key(tag.key);
        if (kind >= 0 && discord_mastery_of(&tag.points, kind, &pts)) {
            t->ready = 1; t->me = tag.me; t->before = pts; t->gained = tag.gained;
            snprintf(t->key, sizeof t->key, "%s", tag.key);
        }
    }
    ReleaseSRWLockShared(&tag_lock);
    return t->ready;
}
#else   /* (Linux, macOS: no rollback, so no match read and no mastery data: the game's own numbers) */
void mastery_tag_match_start(void) {}
void mastery_tag_match_over(const MatchPlayed *m) { (void)m; }
static int tag_now(MasteryTag *t) { memset(t, 0, sizeof *t); return 0; }
#endif

/* (table, u16 category, u32 rating) -> u32 the number shown */
/* signature: 16 words, sha256 aa80ed7ff7dc1fb2 */
HLE_WRAP(71017d1480) {
    u64 ret = c->x[30];
    if ((c->x[1] & 0xffff) != TAG_CATEGORY_FIGHTER || (ret != TAG_BEFORE_RET && ret != TAG_AFTER_RET) || !mastery_tag_on()) {
        f_71017d1480_orig(c);
        if ((c->x[1] & 0xffff) == TAG_CATEGORY_FIGHTER) {   /* (the other places that ask a fighter's GSP: once each in the log) */
            static u64 seen[24]; static int nseen;
            int k = 0; while (k < nseen && seen[k] != ret) k++;
            if (k == nseen && nseen < 24) {
                seen[nseen++] = ret;
                fprintf(stderr, "[mastery] a fighter's GSP asked from %llx: %u (kept)\n", (unsigned long long)ret, (u32)c->x[0]);
            }
        }
        return;
    }
    /* The player's slot: both calls get it in x8 as the results table's row, 0x71052C5180 + slot * 0xb0 (x10 the table),
     * when the page's slot (its object + 4) is 0..7; else x8 is the slot itself and the rating 0. NOT x20 (the page's
     * object): the generated C keeps x19..x28 in its locals and never writes them to the context at a call, so c->x[20]
     * there is a stale value - reading through it crashed both games on the page of a game-netcode match (11/12 test). */
    u64 row = c->x[8];
    int slot = c->x[10] == TAG_TABLE && row >= TAG_TABLE && (row - TAG_TABLE) % TAG_ROW == 0 && (row - TAG_TABLE) / TAG_ROW < TAG_SLOTS
             ? (int)((row - TAG_TABLE) / TAG_ROW) : -1;
    int after = ret == TAG_AFTER_RET;
    u32 game_rating = (u32)c->x[2];
    f_71017d1480_orig(c);   /* (the game's own number, kept when the tag is not this game's player's) */
    MasteryTag t;
    u32 shown;
    /* (the fighter: the match's own, read by hle_rb_core.c - the page's object, with its ui_chara, is not reachable here) */
    int mine = slot >= 0 && tag_now(&t) && mastery_tag_panel(&t, slot, t.key, after, &shown);
    static int said;
    if (said < 12) {
        said++;
        fprintf(stderr, "[mastery] tag: the results' %s number of player %d: the game's %u (rating %u)%s\n", after ? "after" : "before",
                slot + 1, (u32)c->x[0], game_rating, mine ? "" : " - kept (not this game's player, or its points not known)");
        if (mine) fprintf(stderr, "[mastery] tag: shown as %u mastery points (%s, %lld before, +%d)\n", shown, t.key, t.before, t.gained);
    }
    /* a tag that is not this game's player's (the opponent's) or whose points are not known: its "after" number is its
     * "before" one, so the game's Global Smash Power never moves (it went down after a win: the game's own estimate) */
    static u32 last_before[TAG_SLOTS]; static unsigned char have_before[TAG_SLOTS];
    if (mine) c->x[0] = shown;
    else if (after && slot >= 0 && have_before[slot]) c->x[0] = last_before[slot];
    if (!after && slot >= 0) { last_before[slot] = (u32)c->x[0]; have_before[slot] = 1; }
}
