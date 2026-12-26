/* A recorded match as the game plays it back (hle_replay.c): the file, and what follows from two of its frames. Without the
 * game, so that tests/test_replay_script.py can run it. */
#pragma once
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { REPLAY_PLAYERS = 4, REPLAY_READY = 473 /* ENTRY: until the game says go */, REPLAY_THROW = 64, REPLAY_THROWN = 70,
       REPLAY_SHOWN = 160 /* a fighter's frame lines until the game is shown (display_hide): a second before its go, in line 219 */ };

/* One fighter as they are at the start of a frame, before the game moves them on. */
typedef struct ReplayStep {
    uint64_t motion;                                  /* hash40 */
    float x, y, motion_frame, damage, shield;
    int16_t status;
    int8_t facing;
    uint8_t situation, stocks, there, unused[6];
} ReplayStep;
_Static_assert(sizeof(ReplayStep) == 40, "ReplayStep is the file's");

/* (version 2) A projectile or an item of the match, from the frame it was first there in on, and where it was in each. */
typedef struct ReplayThing { uint16_t kind; uint8_t category, owner; uint32_t first, count, at; } ReplayThing;     /* owner: the player; at: its first ReplaySpot */
typedef struct ReplaySpot { float x, y; int8_t facing; uint8_t unused[3]; } ReplaySpot;
_Static_assert(sizeof(ReplayThing) == 16 && sizeof(ReplaySpot) == 12, "ReplayThing and ReplaySpot are the file's");

typedef struct ReplayScript { uint32_t players, frames, things, spots; ReplayStep *step; ReplayThing *thing; ReplaySpot *spot; } ReplayScript;

static inline const char *replay_things(ReplayScript *s, FILE *f) {
    uint32_t n[2];
    if (fread(n, 4, 2, f) != 2) return "is cut short";
    if (n[0] > 1u << 16 || n[1] > 1u << 24) return "is damaged";
    s->thing = malloc(((size_t)n[0] + 1) * sizeof *s->thing);
    s->spot = malloc(((size_t)n[1] + 1) * sizeof *s->spot);
    if (!s->thing || !s->spot) return "is too large";
    if (fread(s->thing, sizeof *s->thing, n[0], f) != n[0] || fread(s->spot, sizeof *s->spot, n[1], f) != n[1]) return "is cut short";
    for (uint32_t i = 0; i < n[0]; i++)
        if (!s->thing[i].count || s->thing[i].at > n[1] || s->thing[i].count > n[1] - s->thing[i].at) return "is damaged";
    s->things = n[0];
    s->spots = n[1];
    return NULL;
}

/* NULL, or why it can't be played. */
static inline const char *replay_read(ReplayScript *s, const char *file) {
    uint32_t head[4];
    memset(s, 0, sizeof *s);
    FILE *f = fopen(file, "rb");
    if (!f) return "can't be opened";
    const char *why = NULL;
    if (fread(head, 4, 4, f) != 4 || memcmp(head, "OSRP", 4)) why = "is no recorded match";
    else if (head[1] != 1 && head[1] != 2) why = "is of another version";
    else if (head[2] < 1 || head[2] > REPLAY_PLAYERS || head[3] < 1 || head[3] > 60 * 60 * 60) why = "is damaged";
    else {
        size_t n = (size_t)head[2] * head[3];
        s->step = malloc(n * sizeof *s->step);
        if (!s->step) why = "is too large";
        else if (fread(s->step, sizeof *s->step, n, f) != n) { free(s->step); s->step = NULL; why = "is cut short"; }
        else if (head[1] == 2 && (why = replay_things(s, f))) {
            free(s->step); free(s->thing); free(s->spot);
            memset(s, 0, sizeof *s);
        } else { s->players = head[2]; s->frames = head[3]; }
    }
    fclose(f);
    return why;
}

/* frame: from 1, as the fighter's frame line counts. NULL: not in the recording */
static inline const ReplayStep *replay_step(const ReplayScript *s, int player, long long frame) {
    return player < 0 || player >= (int)s->players || frame < 1 || frame > s->frames ? NULL : &s->step[(size_t)(frame - 1) * s->players + (size_t)player];
}

/* What a game that waits is told (SSBU_REPLAY_WAIT): three lines, the recording's file, the match (SSBU_DEBUG_MATCH) and its end
 * (SSBU_DEBUG_END). 0: not all of it is there. The lines are cut apart in text. */
static inline int replay_told(char *text, char *line[3]) {
    for (int i = 0; i < 3; i++) {
        char *end = strchr(text, '\n');
        if (!end || end == text) return 0;
        *end = 0;
        if (end[-1] == '\r') end[-1] = 0;
        line[i] = text;
        text = end + 1;
    }
    return 1;
}

/* NULL: not there in this frame */
static inline const ReplaySpot *replay_spot(const ReplayScript *s, int thing, long long frame) {
    if (thing < 0 || thing >= (int)s->things) return NULL;
    const ReplayThing *t = &s->thing[thing];
    return frame < t->first || frame - t->first >= t->count ? NULL : &s->spot[t->at + (uint32_t)(frame - t->first)];
}
/* Which of the recorded projectiles and items the game's own one is, that is there at x, y since the frame born: of the same kind and
 * player, not another one's (taken), and there since about the same time. The recording knows no player for most items: then the nearest
 * in time and place. -1: none, or not yet. */
#define REPLAY_BORN 45
#define REPLAY_NOBODY 255
#define REPLAY_ASTRAY 0.75f     /* so far from where it was it goes another way (they are recorded to a sixteenth) */
static inline int replay_which(const ReplayScript *s, const uint8_t *taken, int category, int kind, int owner, long long born, long long frame, float x, float y) {
    int found = -1;
    float nearest = 1e9f;
    for (uint32_t i = 0; i < s->things; i++) {
        const ReplayThing *t = &s->thing[i];
        long long off = (long long)t->first - born;
        if (off < 0) off = -off;
        if (taken[i] || off > REPLAY_BORN || t->category != category || t->kind != kind || (t->owner != owner && t->owner != REPLAY_NOBODY) || frame >= (long long)t->first + t->count) continue;
        const ReplaySpot *at = &s->spot[t->at + (uint32_t)(frame > t->first ? frame - t->first : 0)];
        float dx = at->x - x, dy = at->y - y, apart = (float)off + sqrtf(dx * dx + dy * dy) / 2;     /* (two units weigh as much as a frame) */
        if (apart < nearest) { nearest = apart; found = (int)i; }
    }
    return found;
}

/* FIGHTER_STATUS_KIND_..., by their numbers in 13.0.5. DEAD, and STANDBY, the second until the platform comes */
static inline int replay_away(int status) { return status == 181 || status == 470; }
/* Whether a status can be asked for of one fighter alone. Not what needs the other fighter's part in it (the pulling after a grab, being
 * grabbed, thrown, hit, buried, a Final Smash's victims), a ledge or a wall, nor the return on the platform. */
static inline int replay_own(int status) {
    if (status == 56 || status == 58 || (status >= 60 && status <= 64)) return 0;     /* CATCH_PULL, CATCH_DASH_PULL, CATCH_WAIT..THROW */
    return (status >= 0 && status <= 59) ||                                            /* WAIT..CATCH_TURN: moving, shield, dodges, attacks */
           (status >= 80 && status <= 90) || status == 103 || status == 104 ||         /* DOWN..DOWN_DAMAGE, PASSIVE, PASSIVE_FB */
           status == 116 || (status >= 126 && status <= 128) || status == 181 ||       /* PASS, OTTOTTO..MISS_FOOT, DEAD */
           status == 471 || status == 472 || status >= 476;                            /* APPEAL, SMASH_APPEAL, the specials and each fighter's own */
}

/* Whether they hold somebody or hang on a ledge (`status` is the game's): what comes after that can then be asked for too. */
static inline int replay_after_hold(int to, int status) {
    if (to == 60 || to == 61 || to == 64) return status == 56 || status == 58 || status == 60 || status == 61;       /* CATCH_WAIT, CATCH_ATTACK, THROW */
    return to >= 120 && to <= 123 && (status == 118 || status == 119);                                               /* CLIFF_ATTACK, _CLIMB, _ESCAPE, _JUMP1 */
}
/* Whether the game itself holds them in their place, by the hand of another fighter or on a ledge, as in the recording: whoever moved
 * them then would shake them, or shake them off. */
static inline int replay_held(int now, int status) {
    return (now >= 65 && now <= 70 && status >= 65 && status <= 70) || (now >= 117 && now <= 119 && status >= 117 && status <= 119);
}

/* Whether a fighter is too far from where they have to be to have walked, been hit or been moved there in a frame. */
static inline int replay_far(float x, float y, const ReplayStep *to) { x -= to->x; y -= to->y; return x * x + y * y > 12 * 12; }

/* Whether a jump begins or ends in this frame, so that their speed changes at once. Not a launch: the game gives that its speed within
 * the frame, on top of where they are put. */
static inline int replay_sudden(const ReplayStep *before, const ReplayStep *now, const ReplayStep *next) {
    if (!before || !before->there || !now->there || !next->there || (now->status != 10 && now->status != 11 && next->status != 11)) return 0;   /* JUMP_SQUAT, JUMP */
    float x = (next->x - now->x) - (now->x - before->x), y = (next->y - now->y) - (now->y - before->y);
    return x * x + y * y > 1.5f * 1.5f;
}

/* Whether the recorded motion of a status the game is not in can be set. A fighter who is thrown plays a motion through the one who
 * throws them, and without that one the game reads nothing at its address: they keep the pose they were held in. The same for what
 * other fighters' moves do to them, whose statuses come after CLIFF_ESCAPE. */
static inline int replay_bare(int status) {
    return replay_own(status) || status == 143 /* throwing an item, which they may not have here */ || (status >= 56 && status <= 64) || (status >= 65 && status <= 69) || (status >= 71 && status <= 79) || (status >= 91 && status <= 125);
}

enum { REPLAY_ITEM_THROW = 143 };   /* (only with an item in the hand) */
typedef enum ReplayWant { REPLAY_KEEP, REPLAY_ASK, REPLAY_LEAVE } ReplayWant;
enum { REPLAY_OWN = 3, REPLAY_HOLDS = 5, REPLAY_HITS = 3 };
/* What to do with a fighter who is in `status` at the start of this frame. since: frames since a status was asked for. */
static inline ReplayWant replay_want(const ReplayStep *now, const ReplayStep *next, int status, long long since, int plain) {
    if (plain || !now->there || !next->there) return REPLAY_KEEP;
    if (next->status == 181 && replay_away(status)) return REPLAY_KEEP;   /* (knocked out a frame or two early here: once is enough) */
    if (next->status != now->status) return (replay_own(next->status) || replay_after_hold(next->status, status)) && next->status != status ? REPLAY_ASK : REPLAY_KEEP;
    /* the game went elsewhere by itself: asked for again, not in every frame */
    if (status != now->status && now->status != 181 && (replay_own(now->status) || replay_after_hold(now->status, status)) && since > REPLAY_OWN * 2) return REPLAY_ASK;
    return since < 1 ? REPLAY_LEAVE : REPLAY_KEEP;
}
/* Whether a change of status the game's own scripts ask for is left out. Nobody holds a button here, so what is held (a shield, a grenade in
 * the hand, a charge) would be let go of at once, and also a frame before the recorded end, in place of what is asked for. So only a
 * recorded status can follow, also where the game is a little behind and in another one: a shield goes through several. Being hit and
 * the like is not theirs to choose. */
static inline int replay_stops(const ReplayStep *now, const ReplayStep *next, int status, int to) {
    if (!now->there || !next->there || to == next->status || to == now->status || !replay_own(to)) return 0;
    if (status != now->status && !replay_own(now->status)) return 0;
    return next->status == now->status || replay_own(next->status);
}
/* Whether a motion that is not the recorded one is replaced: not while the status that was just asked for sets its own. wrong: for how
 * many frames the game has had another status. A grab may get hold a frame or two later here, which it can't once its motion is gone. */
static inline int replay_other_motion(const ReplayStep *now, int status, long long since, int wrong) {
    /* (the game throws forward, as nobody presses a direction; which throw it was is said by the motions of both) */
    if (status == now->status && (status == REPLAY_THROW || status == REPLAY_THROWN)) return since >= 1;
    if (wrong <= REPLAY_HOLDS && ((now->status >= 56 && now->status <= 70) || (now->status >= 117 && now->status <= 119))) return 0;
    if (replay_held(now->status, status)) return 0;
    if (status != now->status && !replay_bare(now->status)) return 0;
    return since >= REPLAY_OWN || (status == now->status && since >= 2) || !replay_own(now->status);
}
/* Whether the game's motion (it is at frame `at`) goes on in the recorded one: a special move that began in the air and lands has another
 * motion on the ground, and the recording lands a few frames before or after, or not at all before the move ends (situation: whether the
 * game's fighter is on the ground or in the air). Started anew in its middle, all that the move did until
 * there would be done again at once, and a second grenade be in the hand. Any other motion is started anew: an item is only let go of then. */
#define REPLAY_LANDS 8
static inline int replay_goes_on(const ReplayScript *s, int player, long long frame, int status, int situation, uint64_t motion, float at) {
    const uint64_t mask = 0xffffffffffull;
    const ReplayStep *now = replay_step(s, player, frame);
    if (!now || status != now->status || status < 476 || now->motion_frame < 1.5f || fabsf(now->motion_frame - at) >= 4) return 0;
    if (!situation != !now->situation) return 1;   /* (0: on the ground) */
    for (int way = -1; way <= 1; way += 2)
        for (int i = 1; i <= REPLAY_LANDS; i++) {
            const ReplayStep *other = replay_step(s, player, frame + way * i);
            if (!other || !other->there || other->status != status) break;
            if (other->situation != now->situation && (other->motion & mask) == (motion & mask)) return 1;
        }
    return 0;
}
/* Whether the damage is set to the recorded one. off: for how many frames it has been another one; game, recorded: how many frames ago it
 * changed in the game and in the recording. A hit may land a few frames before or after the recorded one: it is not to count twice, nor
 * to be taken back before its time. Once it has landed in both, only the amount can be wrong. */
static inline int replay_damage(int off, long long game, long long recorded) {
    return off > REPLAY_HITS || (off > 0 && game <= REPLAY_HITS && recorded <= REPLAY_HITS);
}
/* Whether there is nothing more to watch. line: the frame of the recording the fighters are in; off: for how many frames the game's match
 * has been over, which it may be before the recording is ("GAME!" is still seen). */
#define REPLAY_AFTER 45
#define REPLAY_GAME 180
static inline int replay_over(long long line, long long frames, long long off) { return line > frames + REPLAY_AFTER || off > REPLAY_GAME; }
/* How fast a motion has to run in this frame to be where the recording is in the next one: at most a frame is made up for. */
static inline float replay_rate(float at, float now, float next) {
    float goes = next - now, behind = now - at;
    if (goes < 0 || goes > 8) return 1.0f;     /* (it began again) */
    if (behind > 4 || behind < -4) behind = 0;
    float rate = goes + (behind > 1 ? 1 : behind < -1 ? -1 : behind);
    return rate < 0 ? 0 : rate;
}
