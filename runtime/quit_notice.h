/* The opponent-quit notice (hle_rb_core.c quit_watch): after an online 1-on-1 rollback fight that ended normally,
 * the other game closing (a crash, its window closed, a rage quit) at or right after the last KO left the game's own
 * results waiting for a player whose game is gone: the other player's card stays blank, then the game's connection
 * error. A message of ours says why first. Kept apart, with no runtime, so tests/test_quit_notice.py can build it alone.
 *
 * quit_notice_step: one look, all times in ms on one clock. end: the fight's end; last: when anything of the other game
 * (its game's own traffic or rollback's messages) last came, <= 0 never; now; link_ago: ms since this game's own relay link last
 * answered, < 0 unknown or not joined. Rules:
 *   - not heard within before_ms before the end: it went before the fight was over (the fight's own "Lost player" box
 *     says that one, or it never was there): stop, nothing shown;
 *   - silent quiet_ms or more, the silence begun no later than late_ms after the end, and this game's own link alive (answered
 *     within QUIT_NOTICE_LINK_MS): show; own link in doubt: wait (a drop of THIS game's connection is not the other's leaving);
 *   - heard later than late_ms after the end (it is up, the results go on), or max_ms past the end: stop, nothing shown;
 *   - else: look again. */
#pragma once

enum { QUIT_NOTICE_WAIT = 0, QUIT_NOTICE_SHOW = 1, QUIT_NOTICE_STOP = 2 };
#define QUIT_NOTICE_LINK_MS 2500.0    /* this game's own relay link: answered within this, else it is the one in doubt */
#define QUIT_NOTICE_DROP_MS 120000.0  /* the game's error dropped up to this long after the match's end */

static int quit_notice_step(double end, double last, double now, double quiet_ms, double late_ms, double before_ms, double max_ms,
                            double link_ago) {
    if (last <= 0 || last < end - before_ms) return QUIT_NOTICE_STOP;
    if (now - last >= quiet_ms && last <= end + late_ms) {
        if (link_ago >= 0 && link_ago <= QUIT_NOTICE_LINK_MS) return QUIT_NOTICE_SHOW;
        return now - end > max_ms ? QUIT_NOTICE_STOP : QUIT_NOTICE_WAIT;   /* (this game's own link in doubt: not the other's leaving) */
    }
    if (last > end + late_ms || now - end > max_ms) return QUIT_NOTICE_STOP;
    return QUIT_NOTICE_WAIT;
}

/* SSBU_QUIT_NOERR: the game's connection error after that end. The fight netcode's end (13.0.5 main+0x16cced0; 13.0.4
 * 0x71016cd070: the net object's state + 0x62 -> 6, its end reason's countdown over or the other station lost) queues it with
 * main+0x167ebf0 (codes -0x3e1 / -0x3de; its station handler, the other station gone: -0x3dd); that queue opens the game's "connection error" dialog. Dropped (1) only when it comes
 * from there, the notice was shown for this match's end (gone_end > 0) and at most QUIT_NOTICE_DROP_MS after it. */
static int quit_notice_drop_error(double now, double gone_end, int code, int from_fight_end) {
    if (gone_end <= 0 || !from_fight_end) return 0;
    if (code != -0x3e1 && code != -0x3de && code != -0x3dd) return 0;
    return now - gone_end <= QUIT_NOTICE_DROP_MS;
}

/* SSBU_QUIT_NOERR, the hold (10/12 night): the game's station handler queues its error AT ONCE when the other station is
 * already gone, ~0.45 s after the fight's end (OpenSmash run qn_key_rb), long before 3 s of silence can decide the notice.
 * Such an error (those callers, those codes), coming before the decision, within QUIT_HOLD_WINDOW_MS of the fight's end and
 * with this game's own relay link alive, is held (1) instead of queued; else (0) it goes on as before. decided: the watch has
 * decided (shown or given up) - then quit_notice_drop_error says. */
#define QUIT_HOLD_WINDOW_MS 20000.0   /* (as the notice's late_ms: the silence must begin by then) */
#define QUIT_HOLD_HEARD_MS 500.0      /* (the other game heard this long after the hold: it is up, the error goes back) */
#define QUIT_HOLD_EXTRA_MS 3000.0     /* (not decided quiet_ms + this after the hold: queued after all) */
static int quit_notice_hold(double now, double end, int decided, int code, int from_fight_end, double link_ago) {
    if (end <= 0 || decided || !from_fight_end) return 0;
    if (code != -0x3e1 && code != -0x3de && code != -0x3dd) return 0;
    if (now < end || now - end > QUIT_HOLD_WINDOW_MS) return 0;
    return link_ago >= 0 && link_ago <= QUIT_NOTICE_LINK_MS;   /* (this game's own link in doubt: its error is a real one) */
}
/* A held error, looked at on the game's thread: QUIT_HELD_KEEP (still held), QUIT_HELD_DROP (the notice was shown for its
 * match: never queued), QUIT_HELD_QUEUE (queued now, as the game would have: the notice given up, the other game heard
 * after the hold, or no decision in time). decision: the watch's (QUIT_NOTICE_WAIT / SHOW / STOP; STOP also for a watch
 * ended); last: when the other game was last heard (<= 0 never). */
enum { QUIT_HELD_KEEP = 0, QUIT_HELD_DROP = 1, QUIT_HELD_QUEUE = 2 };
static int quit_notice_held(double now, double held_at, double last, int decision, double quiet_ms) {
    if (decision == QUIT_NOTICE_SHOW) return QUIT_HELD_DROP;
    if (decision == QUIT_NOTICE_STOP) return QUIT_HELD_QUEUE;
    if (last > held_at + QUIT_HOLD_HEARD_MS) return QUIT_HELD_QUEUE;
    if (now - held_at > quiet_ms + QUIT_HOLD_EXTRA_MS) return QUIT_HELD_QUEUE;
    return QUIT_HELD_KEEP;
}

/* (0.6.2) Where the watch is armed at all: only a Quickplay (Online, melee mode 14) 1-on-1. In a Battle Arena (melee mode
 * 20) and a Local Wireless room the match's own session ends a moment after the fight - both games go back to the room,
 * whose traffic is not the match's - so both games fell silent to each other ~0.5 s after every normal end and BOTH
 * showed "Opponent disconnected" (0.6.0 player logs, a 2-player Battle Arena: "nothing from the other game for 3.0 s,
 * last heard 0.6 s after the fight's end" on each game, at the same match). Silence there says nothing of a quit.
 * mode: the set-up's melee mode; room: a Local Wireless room's match. */
#define QUIT_NOTICE_ONLINE_MELEE 14
static int quit_notice_armed_for(int mode, int room) { return !room && mode == QUIT_NOTICE_ONLINE_MELEE; }

/* (0.6.2) The silence of a fight of the game's own netcode (#686, no rollback): it must begin within this of the fight's
 * end. Its results are not mirrored between the games, so the other game leaving its results first (its player pressed on)
 * ended its session: a 0.6.0 Quickplay log shows the notice for a silence begun 11.5 s after the end, the other game up and
 * this one already back on character select. A game closed at the last KO falls silent within ~0.5 s. */
#define QUIT_NOTICE_LATE_GN_MS 5000.0

/* (0.6.2) A Battle Arena's rollback 1-on-1: as the fight ends, each game's own netcode ends the match's session on its own
 * clock (rollback ends the fight on each game at its own moment, ~a round trip apart), and the later game's station
 * handler (13.0.5 main+0x16b3bc0: the other station left while this one's arena state is not yet 7 or 8) queues -984
 * (-0x3d8) from main+0x16b3d18: the game's communication error, and it leaves the arena (0.6.0 logs: one game of the
 * pair queued it 0.5 s after the fight's end and was back on the main menu 20 s after the results; the other, whose
 * session ended first, queued nothing and stayed in the arena). Dropped (1) only from that caller, that code, within
 * QUIT_ROOM_END_MS after such a fight's normal end (room_end > 0) and with this game's own relay link alive. */
#define QUIT_ROOM_END_MS 10000.0
static int quit_notice_room_end_drop(double now, double room_end, int code, int from_room_end, double link_ago) {
    if (room_end <= 0 || !from_room_end || code != -0x3d8) return 0;
    if (now < room_end || now - room_end > QUIT_ROOM_END_MS) return 0;
    return link_ago >= 0 && link_ago <= QUIT_NOTICE_LINK_MS;
}

/* The message: only this, only when the other game really went (English: the source of the interface's catalogs, ui_text) */
#define QUIT_NOTICE_TEXT "Opponent disconnected"
