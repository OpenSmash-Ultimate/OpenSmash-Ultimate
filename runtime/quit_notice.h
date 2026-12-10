/* The opponent-quit notice (hle_rb_core.c quit_watch): after an online 1-on-1 rollback fight that ended normally,
 * the other game closing (a crash, its window closed, a rage quit) at or right after the last KO left the game's own
 * results waiting for a player whose game is gone: the other player's card stays blank, then the game's connection
 * error. A message of ours says why first. Kept apart, with no runtime, so tests/test_quit_notice.py can build it alone.
 *
 * quit_notice_step: one look, all times in ms on one clock. end: the fight's end; last: when anything of the other game
 * (its game's own traffic or rollback's messages) last came, <= 0 never; now. Rules:
 *   - not heard within before_ms before the end: it went before the fight was over (the fight's own "Lost player" box
 *     says that one, or it never was there): stop, nothing shown;
 *   - silent quiet_ms or more, the silence begun no later than late_ms after the end: show;
 *   - heard later than late_ms after the end (it is up, the results go on), or max_ms past the end: stop, nothing shown;
 *   - else: look again. */
#pragma once

enum { QUIT_NOTICE_WAIT = 0, QUIT_NOTICE_SHOW = 1, QUIT_NOTICE_STOP = 2 };

static int quit_notice_step(double end, double last, double now, double quiet_ms, double late_ms, double before_ms, double max_ms) {
    if (last <= 0 || last < end - before_ms) return QUIT_NOTICE_STOP;
    if (now - last >= quiet_ms) return last <= end + late_ms ? QUIT_NOTICE_SHOW : QUIT_NOTICE_STOP;
    if (last > end + late_ms || now - end > max_ms) return QUIT_NOTICE_STOP;
    return QUIT_NOTICE_WAIT;
}

/* The message (English: the source of the interface's catalogs, ui_text) */
#define QUIT_NOTICE_TEXT "The other player's game closed (or lost its connection) at the end of the match: they left the match.\n" \
                         "If the game now shows a connection error, that is why: your game is fine."
