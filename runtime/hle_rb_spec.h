/* Delayed spectating of a rollback match. The players keep their rollback and never wait for a watcher: one of them (player 1's
 * game) also sends every watcher both players' FINAL pads, frame by frame, and the watcher's game runs the same fight behind
 * them on those pads alone. It never guesses, so it never rolls back. Plain C, no game and no I/O: tools/dev/rbspectest.c. */
#ifndef HLE_RB_SPEC_H
#define HLE_RB_SPEC_H
#include "hle_rb_net.h"

#define RBS_PLAYERS 4
#define RBS_FRAMES (1u << 17)      /* a match's logic frames at most (36 min) */
#define RBS_WINDOW 1200u           /* frames on their way at most, and how far past a gap the watcher keeps them */
#define RBS_AGAIN 90            /* up to so many unconfirmed frames are said again in every message */
#define RBS_MSG_MAX 1200           /* one datagram */
#define RBS_RESEND_MS 250.0        /* no progress for this long: again from the oldest frame missing */
#define RBS_SILENT_MS 5000.0       /* a watcher not heard for this long gets one message a second */
#define RBS_CHECKS 64
/* type | players | flags (1: the end is known) | runs | match u32 | first u32 | count u16 | 0 u16 | end u32 | check_frame u32 | check u32 |
 * runs x (frames u8 | a pad per player, 20 bytes each) */
enum { RBS_MSG_PADS = 15, RBS_MSG_ACK = 13 };   /* (12 is the mods' message, hle_rb_link.h RBL_MODS_MSG; 14 hle_rb_watch.c's) */
#define RBS_HEAD 28
#define RBS_ACK_BYTES 16           /* type | 0 x3 | match u32 | have u32 | played u32 */

typedef struct RbsCheck { uint32_t frame, hash; } RbsCheck;
/* ---- the player's side: one history, a cursor for each watcher ---- */
typedef struct RbsHost {
    uint32_t match; int n;
    uint32_t have, end;            /* frames 1..have are here; end: the match's last frame, 0 not known yet */
    RbnPad *pads;
    RbsCheck check[RBS_CHECKS];    /* by (frame / 30) */
} RbsHost;
typedef struct RbsCursor {
    uint32_t acked, sent, played; double sent_ms, moved_ms, heard_ms; int up; long long msgs, bytes, again;
} RbsCursor;
int rbs_host_begin(RbsHost *h, uint32_t match, int n);                    /* 1: ready */
int rbs_host_put(RbsHost *h, uint32_t frame, const RbnPad *pads);         /* the next frame only; 1: taken */
void rbs_host_check(RbsHost *h, uint32_t frame, uint32_t hash);           /* that final frame's fight hash */
void rbs_host_end(RbsHost *h, uint32_t frame);
size_t rbs_host_next(RbsHost *h, RbsCursor *c, double now, uint8_t *buf, size_t cap);   /* the next message due for this watcher; 0: none now */
int rbs_host_ack(const RbsHost *h, RbsCursor *c, double now, const uint8_t *buf, size_t len);
int rbs_host_done(const RbsHost *h, const RbsCursor *c);                  /* it has every frame up to the end */
void rbs_host_free(RbsHost *h);

/* ---- the watcher's side ---- */
typedef struct RbsWatch {
    uint32_t match; int n;
    uint32_t have, end, played, hold;
    int open; long long stalls, dup, bad;
    RbnPad *pads; uint8_t *here;
    RbsCheck check[RBS_CHECKS];
} RbsWatch;
int rbs_watch_begin(RbsWatch *w, uint32_t match, int n, uint32_t hold);   /* hold: frames buffered before it starts, and after a stall */
int rbs_watch_take(RbsWatch *w, const uint8_t *buf, size_t len);          /* 1: one of this match's messages */
size_t rbs_watch_ack(const RbsWatch *w, uint8_t *buf, size_t cap);
int rbs_watch_can(RbsWatch *w, uint32_t frame);                           /* may `frame` (the next) run now? */
int rbs_watch_get(const RbsWatch *w, int p, uint32_t frame, RbnPad *out); /* 0: not here (never a guess) */
int rbs_watch_check(const RbsWatch *w, uint32_t frame, uint32_t *hash);   /* the players' hash of that frame, when it came */
int rbs_watch_over(const RbsWatch *w);
void rbs_watch_free(RbsWatch *w);
#endif
