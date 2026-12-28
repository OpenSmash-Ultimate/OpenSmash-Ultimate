/* The online input delay of the game's own netcode, chosen by hand (the settings menu's Online >
 * Input delay, config/online_delay.txt: "auto" or 0-25 frames). Idea from saad-script's
 * ssbu-online-deluxe "latency slider" (AGPL-3.0); reimplemented here from its description, no
 * code taken.
 *
 * FUN 0x71016cc940 sets a match's online delay: from the connection's quality it works out a
 * number of frames, stores it at this+0x41 and caps it at 25 (0x19), the store at 0x71016ccab8
 * that the mod's inline hook rewrites. Wrapped here: after the game's own call the byte holds the
 * game's choice ("auto"); a number chosen by hand replaces it. The game reads it from there for
 * the match, so a change counts from the next match set-up. Rollback netplay (SSBU_RB) has its own
 * delay and does not use this one. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "config_folder.h"
#include "settings.h"
#include "net_backend.h"
#include "display.h"
#include "net.h"
#include "net_results.h"   /* (the lobby's count of matches played) */

#define DELAY_MAX 25

static volatile LONG last_auto = -1;   /* the game's own choice at the last set-up, for the menu */

/* -1: auto (the game's), else 0..25 */
int online_delay_setting(void) {
    char line[32] = "";
    if (!settings_line_read(config_path(CONFIG_ONLINE_DELAY), line, sizeof line) || !line[0]) return -1;
    if (line[0] < '0' || line[0] > '9') return -1;
    int v = atoi(line);
    return v < 0 ? -1 : v > DELAY_MAX ? DELAY_MAX : v;
}

int online_delay_last_auto(void) { return (int)last_auto; }

/* signature: 16 words, sha256 c50efee7642ad370 */
HLE_WRAP(71016cc940) {
    u64 self = c->x[0];
    f_71016cc940_orig(c);
    u8 game = ld8(self + 0x41);
    InterlockedExchange(&last_auto, game);
    int want = online_delay_setting();
    if (want >= 0 && want != game) st8(self + 0x41, (u8)want);
    /* (a line when the choice changes, not at every call) */
    static int logged_game = -1, logged_want = -2;
    static long calls;
    calls++;
    if (game != logged_game || want != logged_want) {
        logged_game = game; logged_want = want;
        if (want < 0) fprintf(stderr, "[net] online input delay: %u frame%s, the game's choice (auto; call %ld)\n", game, game == 1 ? "" : "s", calls);
        else fprintf(stderr, "[net] online input delay: %d frame%s, the setting (the game chose %u; call %ld)\n", want, want == 1 ? "" : "s", game, calls);
    }
}

/* Rollback's Online matches (hle_rb_core.c online_setup): every player is a local one on both games, its pads read
 * from the controller of its number (rb_pad, by logic frame). The game's own netcode still ran beside it: the pad
 * frame controller (main+0x52c50f0, the one the main loop main+0x135f570 asks each frame) stayed in its online mode
 * (+0x8 = 1), whose handler main+0x17547f0 gives a logic frame only when every player of its mask (+0xd) has a pad in
 * its queue (+0x308 + 0x48 * player), the queues this step fills from what the other game's step sends over Pia, with
 * its own input delay (8). Under loss that lockstep stood still for seconds and ran in bursts (18 logic frames at a
 * time, 60 ms one way and 1 % lost), rollback holding the other game meanwhile ("frame advantage ours -10"); its
 * frame count (+0x14) climbed while it stood, and a Battle Arena match was cancelled ("INCONTRO ANNULLATO", the step's
 * state 4 -> 6) after 20-36 s. And the fight read the other player's pads from that queue, not from rollback: a pad
 * the two games' queues held differently (a rollback's load put a queue back, the game's own netcode had moved on)
 * made the games apart with every rollback pad alike (Quickplay, 60 ms + 1 %: a desync at a KO, 6599).
 * So while such a match is rollback's, the controller is put in the local mode a local melee uses (+0x8 = 0, handler
 * main+0x1754650: each player's pad from its controller, +0x298 + 4 * player) and every player mapped to the
 * controller of its number, as rollback reads it; put back as the match ends (its results run on the game's own
 * set-up). The step itself still runs: the Pia session, the results and the next search need it.
 * SSBU_RB_FC_LOCAL=0: left in the online mode, as before. */
#define PAD_CTRL 0x71052C50F0ull
/* (after: 0 before the step runs, 1 after it. The local mode and the mapping are in place only from the step's end to
 * the next step's start - across the main loop's pad handler, which runs between main+0x16d5e50 and this step - and
 * the step sees the game's own: with the players mapped here while the step ran, the step's pads and its checks told
 * the other game's step a station's players were not its own, and a Quickplay match was cut short, code 2, a few
 * frames after its state 4) */
static int pads_switched;   /* (the controller put in its local mode for rollback's match now: online_pads_local) */
/* (hle_rb_core.c's GO! line, #181) 1: the game's pad lockstep is switched off for rollback's Online match now */
int online_pads_local_now(void) { return pads_switched; }
static void online_pads_local(u64 self, int after) {
    int rb_online_match_now(void);   /* (hle_rb_core.c: the players of rollback's Online match now, else 0) */
    static int on = -1, switched;
    static u64 fc_was;
    static u32 map_was[8], mode_was;
    if (on < 0) { const char *e = getenv("SSBU_RB_FC_LOCAL"); on = !(e && *e == '0'); }
    if (!on) return;
    u64 fc = ld64(PAD_CTRL);
    int n = rb_online_match_now();
    if (switched && fc == fc_was && fc) {   /* (the game's own, for the step - and for good once the match is over) */
        st32(fc + 8, mode_was);
        for (u32 i = 0; i < 8; i++) st32(fc + 0x298 + 4 * i, map_was[i]);
    }
    if (switched && (n <= 0 || fc != fc_was)) {
        switched = 0; pads_switched = 0;
        fprintf(stderr, "[net] rollback's Online match over: the game's pad lockstep back (online mode %u)\n", mode_was);
        return;
    }
    if (!after || n <= 0 || !fc || ld8(self + 0x62) != 4) return;   /* (from the step's match state on, after the step) */
    if (!switched) {
        if (ld32(fc + 8) != 1) return;   /* (not the online mode: nothing to do) */
        fc_was = fc; mode_was = ld32(fc + 8);
        char m[120]; size_t k = 0;
        for (u32 i = 0; i < 8; i++) { map_was[i] = ld32(fc + 0x298 + 4 * i); k += snprintf(m + k, sizeof m - k, " %d", (int)map_was[i]); }
        switched = 1; pads_switched = 1;
        fprintf(stderr, "[net] rollback's Online match: the game's pad lockstep off (online mode 1 -> local 0, mask %02x), "
                        "players 1-%d on controllers 1-%d (were%s)\n", ld8(fc + 0xD), n, n, m);
    }
    st32(fc + 8, 0);
    for (int i = 0; i < n && i < 8; i++) st32(fc + 0x298 + 4ull * i, (u32)i);
}

/* A sudden death's hold (hle_rb_core.c sd_hold_begin): the step's own end of its session, asked as the game asks it at
 * a tie - kind 2 with code 0, from the Online melee scene's main+0x15693d0 - is not taken back but ended as the step's
 * tail ends it (below), once per hold. */
#define STEP_END 0x71016cced0ull   /* (the step's end of its session: (step, kind) - the scene's callback, state 6) */
static int sd_ended;   /* (this hold's end done: no second one) */
/* (SSBU_RB_OVER_LATE, below: the step moved to state 5 or 6 by the other game's end while rollback still plays the match
 * here; kept out of the step for at most LATE_HOLD calls meanwhile, so it asks no end of its own before this fight's end) */
#define LATE_HOLD 600
static int late_moved;
static long late_held;
static u64 late_self;
/* The end of a Battle Arena match that rollback played, asked as the game asks it. Without rollback the Online melee scene
 * ends its step itself, main+0x16ce7c0 (step, 1): kind 2, code 1 (#686, gn_match_end below); the other game is sent
 * message 7 and its session ends the same way, and both go back to the arena's room. After a rollback fight OpenSmash
 * wrote "over" (kind 1) instead, before the scene could ask: message 6, and a session's end (main+0x16cced0) that always
 * takes bit 22 out of the session's flags (+0x26a90), where kind 2 leaves it while the stations are still the match's.
 * After the results the game then left the arena, every time. So in a Battle Arena (melee mode 20), when the fight decided
 * the match (rb_online_arena_decided: nobody left or was lost), the scene's own end is asked here, at the moment "over" was
 * and over it. Quickplay keeps "over": the scene's end there brings an error (-989) at the next search. A Local Wireless
 * room's match and one that somebody left keep theirs too. SSBU_RB_ARENA_END=0: "over" in an arena too, as up to
 * 0.6.4-rc.5. */
#define SCENE_END 0x71016ce7c0ull   /* (step, code): nothing when an end is asked already (+0x63) */
static void arena_scene_end(Cpu *c, u64 self) {
    int rb_online_arena_decided(void);
    int rb_online_match_reported(void);
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_ARENA_END"); on = !(e && *e == '0'); }
    if (ld8(0x71052C51B0ull) != 20) return;
    if (!on || !rb_online_arena_decided()) {
        fprintf(stderr, "[net] online step: a Battle Arena's match: its end stays \"over\" (%s)\n", on ? "the fight did not decide it" : "SSBU_RB_ARENA_END=0");
        return;
    }
    u8 state = ld8(self + 0x62);
    st8(self + 0x63, 0); st16(self + 0x64, 0); st16(self + 0x66, 0);   /* ("over" taken back: the call does nothing over an end asked) */
    static Cpu keep_c;
    keep_c = *c;
    c->x[0] = self; c->x[1] = 1;
    rt_call(c, SCENE_END);
    *c = keep_c;
    if (ld8(self + 0x63) != 2 || ld16(self + 0x64) != 1) {
        fprintf(stderr, "[net] online step: a Battle Arena's match: the scene's end was not taken (end %u/%u, state %u): \"over\" as before\n",
                ld8(self + 0x63), ld16(self + 0x64), ld8(self + 0x62));
        st16(self + 0x64, 0); st16(self + 0x66, 0x1E); st8(self + 0x63, 1);
        return;
    }
    rb_online_match_reported();   /* (reported at the fight's end; "over" took this, online_match_over) */
    fprintf(stderr, "[net] online step: a Battle Arena's match: ended as the game's scene ends it (kind 2, code 1; state %u, logic frame %u)\n",
            state, ld32(0x71052c5184ull));
}
static int rb_sd_end_let(u64 self) {
    int rb_sd_hold_now(void);
    if (!rb_sd_hold_now()) { sd_ended = 0; return 0; }
    return !sd_ended && ld8(self + 0x63) == 2 && ld16(self + 0x64) == 0;
}

/* The Online step's "over" (a match's end, not a cut short): a match played with the game's own netcode goes to the
 * public lobby's count of matches played (net_results.c). It has no seed both games share, so its id is its players'
 * virtual addresses and the mode, the same on every game of it (and for the same players' next match: the lobby takes
 * reports of one id a minute apart as one match). A match rollback played was reported as its fight ended, with its
 * seed (hle_rb_core.c online_report_match), and is not reported again here. */
int net_recent_peers(u32 *out, int max, u32 within_ms);   /* (net.h) */
u32 net_local_ip(void);
static void online_match_over(void) {
    int rb_online_match_reported(void);
    if (rb_online_match_reported()) return;
    u32 ips[9];
    int n = net_recent_peers(ips, 8, 30000);
    if (n <= 0) return;   /* (no other game heard: nothing to count) */
    ips[n] = net_local_ip();
    MatchPlayed m = {0};
    m.mode = ld8(0x71052C51B0ull);   /* (the match block's melee mode: 14 Quickplay, 20 Battle Arena) */
    m.id = results_match_id_addresses(ips, n + 1, m.mode);
    m.players = n + 1;
    m.seconds = (int)(ld32(0x71052c5184ull) / 60);   /* (the logic frame) */
    {   /* (OpenSmash mastery points: what this game saw of it - hle_rb_core.c's reading of the fight, this game's player
         * the human panel the game built as its own; nothing when that is not known) */
        int rb_mastery_take(MatchMastery *out, int me);
        rb_mastery_take(&m.mastery, -1);
        void mastery_tag_match_over(const MatchPlayed *m);   /* (hle_mastery_tag.c: the results' tag) */
        mastery_tag_match_over(&m);
    }
    results_match_played(&m);
    fprintf(stderr, "[net] online step: the match goes to the lobby's count of matches played (%d players, the game's own netcode)\n", n + 1);
}

/* (#686) The end of a match the game's own netcode played. In the game, the Online melee scene ends its step itself when
 * the match is done: main+0x15696e0 (and main+0x15687f0, the scene's exit) call main+0x16ce7c0 (step, 1) - "kind 2, code
 * 1" in the line below. Code 1 comes from the scene only: each of the step's own network checks (stations apart, the
 * 31 s quiet check, a station gone) asks code 2. And "over" (kind 1) is asked by main+0x16d5e50 only when the penalty
 * evaluator, main+0x16acd30, names a penalty kind (its first non-zero count of +0x1c..+0x3c: a player idle, ...): 0 in a
 * clean match. So a clean match of the game's own netcode never gets "over": the scene's code 1 is its normal end, and
 * the game goes on as after any match (its results, the next search: #686, results and rematch on screen; the players'
 * logs, the next Quickplay match right after; a Battle Arena of three, code 1 on all three games at the same logic
 * frame). OpenSmash took only kind 1 as the end of a match played (online_match_over), so those matches - Quickplay of
 * 3-4, Battle Arenas and rooms of 3 or more, a 1v1 with rollback off - never went to the lobby's count, nor gave mastery
 * points (2026-12-09: 15 of 15 in the players' logs). Now that end counts as over when rollback did not play this match,
 * the step was at its match state (4), the stations are not apart, the others' games were heard in the last 5 s, and the
 * end is the scene's (code 1). Where this game read the fight (hle_rb_core.c, rollback on in the game), its mastery goes
 * with it. The game's own end is left as it is. SSBU_NET_GAME_OVER=0: not counted, as 0.5.8. */
static int gn_rb_played;   /* (rollback played this match: its step left out at state 4; cleared at the next set-up) */
static int gn_match;       /* (the step at its match state, the game's own netcode playing the match) */
int online_gn_match_now(void) { return gn_match; }   /* (hle_rb_core.c: the fight's reading for mastery) */
static int gn_over_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_NET_GAME_OVER"); on = !(e && *e == '0'); }
    return on;
}
static void gn_match_end(u64 self, u8 state) {
    int rb_online_match_now(void);
    int rb_gn_fight_over(void);   /* (hle_rb_core.c: -1 not read, 1 decided or the time limit, 0 not decided) */
    if (!gn_over_on()) return;
    u16 code = ld16(self + 0x64);
    const char *no = code != 1 ? NULL : gn_rb_played || rb_online_match_now() > 0 ? "rollback played it"
                   : state != 4 ? "not at the step's match state" : ld8(self + 0x5F) & 1 ? "the stations apart" : NULL;
    u32 ips[9];
    int heard = code == 1 && !no ? net_recent_peers(ips, 8, 5000) : 0;
    if (code == 1 && !no && heard <= 0) no = "no other game heard in the last 5 s";
    if (code != 1) return;
    if (no) {
        fprintf(stderr, "[net] online step: the scene's end of the match (code 1) not counted as over: %s\n", no);
        return;
    }
    int fight = rb_gn_fight_over();
    fprintf(stderr, "[net] online step: the game's own netcode's match ended by its scene (code 1: the match done; %d other game%s heard, "
                    "the fight %s): counted as over\n", heard, heard == 1 ? "" : "s",
            fight < 0 ? "not read here" : fight ? "decided or timed out" : "read, not decided");
    online_match_over();
}

/* The game's online penalty (the "unsporting behaviour or disconnected ... temporarily banned" message): a list of
 * records kept by its online manager, main+0x52c4c58 -> +8 -> +0xa8 (P below): 100 of {i64 network time, u8 kind} at
 * P+0xd30, newest first. main+0x1705170 (P, kind, replace) drops the expired ones, then writes the record over the
 * newest one (slot 0, replace 1) or over the last slot (P+0x1360, replace 0: a record added), and sorts the list. The
 * ban's end, main+0x1705d60, weighs the list's kinds by the game's parameters and adds the minutes to the newest
 * record's time; main+0x33470f0's popup kind 0x18 shows it. A record's kind is what main+0x16acd30 reads off the
 * match's penalty evaluator (main+0x52c3940 -> its object: +0x1c 1 idle, +0x20 2, +0x24 3, ... +0x3c 9; main+0x158db70
 * counts some of them each frame). Logged as they change (SSBU_NET_PENALTY_LOG=0: not).
 *
 * OpenSmash turns that penalty off: nobody is ever banned, whatever happened - a disconnection, a match cut short, a
 * player who left (#709, #686, #640). The ban came after matches finished normally too: a match's provisional kind 6
 * record ("disconnected", below) was not always settled at its end - rollback's early "over" (#481's penalty_settle),
 * a Quickplay of three on the game's own netcode cut short, two records of the same time (while an online match is
 * set up or played the network clock is one fixed time on every PC, hle_env.c NET_FIXED_TIME, hle_rb_core.c
 * rb_net_fixed_clock: every record has that time, so none ever expires in a session, and the sort can put a settled
 * record before the kind 6 one). With that fixed clock a ban, once there, never ran out either: asked with the clock
 * fixed (the next search), its end was 30-40 minutes past a "now" that never moved, until the game was closed (the
 * list lives in memory only: empty at every start, none in the saves looked at). So:
 *  - the ban check, main+0x1705be0 (the online manager's +0xa0: 1 banned; six callers, the online menus' - and the
 *    only caller of the ban's end besides the ban message's popup), answers "not banned", and the ban's end, main+0x1705d60, is 0
 *    (what an empty list gives); both wrapped below;
 *  - the list is kept empty: each record is dropped as soon as it is seen (the menus every 30 frames, each call of
 *    the Online step, each ban check), with a line in the log.
 * SSBU_NET_PENALTY=game: the game's own penalty, as before (with #481's settling of a rollback match's record).
 * SSBU_NET_PENALTY_TEST=<n>[,<frames>[,<kind>]] (tests): n records of that kind (default 6, a match left "disconnected")
 * added once, <frames> (1800) menu frames on, then the game's own check and OpenSmash's are asked and logged
 * (online_penalty_test, the menus of an online start). 2026-12-03, 90 records of kind 2: SSBU_NET_PENALTY=game BANNED
 * for 12500 minutes; by default "not banned", the ban's end 0, the list emptied. */
#define PENALTY_MGR 0x71052C4C58ull
#define PENALTY_EVAL 0x71052C3940ull
#define PENALTY_LIST 0xd30ull   /* (P+: 100 records of 16 bytes, {i64 time, u8 kind}) */
#define PENALTY_RECORDS 100
static u64 penalty_mgr(void) {   /* (the online manager's object: +0xa0 the penalty's, +0xa8 P) */
    u64 g = ld64(PENALTY_MGR);
    return g ? ld64(g + 8) : 0;
}
static u64 penalty_obj(void) {
    u64 x = penalty_mgr();
    return x ? ld64(x + 0xa8) : 0;
}
static int penalty_log_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_NET_PENALTY_LOG"); on = !(e && *e == '0'); }
    return on;
}
/* 1: the game's own penalty (SSBU_NET_PENALTY=game); 0: off, the default */
static int penalty_game(void) {
    static int game = -1;
    if (game < 0) {
        const char *e = getenv("SSBU_NET_PENALTY");
        game = e && !strcmp(e, "game");
        fprintf(stderr, game ? "[net] penalty: the game's own online penalty and its temporary bans (SSBU_NET_PENALTY=game)\n"
                             : "[net] penalty: the game's online ban is off: no player is ever banned, its records are dropped "
                               "(SSBU_NET_PENALTY=game: the game's own)\n");
    }
    return game;
}
/* (the ban off) the list emptied: the records dropped as the game drops an expired one (time 0, kind 0). The number
 * there was. */
static int penalty_clear(u64 p, const char *where) {
    int n = 0, by[16] = {0};
    for (int i = 0; i < PENALTY_RECORDS; i++) {
        u64 r = p + PENALTY_LIST + 16ull * i;
        u64 rt = ld64(r);
        u8 rk = ld8(r + 8);
        if (!rt && !rk) continue;
        if (rt && rk) { n++; by[rk & 15]++; }
        st64(r, 0); st8(r + 8, 0);
    }
    if (n && penalty_log_on()) {
        char s[160]; size_t m = 0;
        s[0] = 0;
        for (int i = 1; i < 16 && m < sizeof s; i++) if (by[i]) m += (size_t)snprintf(s + m, sizeof s - m, " kind %d x%d", i, by[i]);
        fprintf(stderr, "[net] penalty: %d record%s dropped (%s):%s - the online ban is off, no ban\n", n, n == 1 ? "" : "s", where, s);
    }
    return n;
}
static int penalty_session_state(void) {   /* (the online session's state; 2 while the game is in its gathering) */
    u64 g = ld64(PENALTY_MGR), x = g ? ld64(g + 8) : 0, ss = x ? ld64(x + 0x88) : 0;
    return ss ? (int)ld32(ss + 0x74) : -2;
}
int online_session_state(void) { return penalty_session_state(); }   /* (gpu_menu.c's Leave online play: what it left) */
static u64 penalty_match_k6;   /* (the time of the kind 6 record this online session added: penalty_settle replaces only it) */
void online_penalty_watch(const char *where) {
    int on = penalty_log_on();
    int st = penalty_session_state();
    {   /* (the session state the match's end checks before it settles the record: main+0x16acbe0 needs 2) */
        static int st_was = -1;
        if (on && st != st_was) fprintf(stderr, "[net] penalty: the online session's state %d (was %d; %s)\n", st, st_was, where);
        st_was = st;
    }
    u64 p = penalty_obj();
    if (!p) return;
    if (!penalty_game()) { penalty_clear(p, where); return; }   /* (the ban off: no record kept) */
    static u64 last_p, t0_was;
    static u8 k0_was;
    static long calls;
    u64 t0 = ld64(p + 0xd30);
    u8 k0 = ld8(p + 0xd38);
    int changed = p != last_p || t0 != t0_was || k0 != k0_was;
    if (changed && k0 == 6 && t0 && t0 != t0_was && st == 2) penalty_match_k6 = t0;   /* (a match's start: its provisional record) */
    t0_was = t0; k0_was = k0; last_p = p;
    if (!on || (!changed && ++calls % 30)) return;
    static int n_was = -1;
    static u64 newest_was;
    int n = 0, by[16] = {0};
    u64 newest = 0;
    u8 newest_k = 0;
    for (int i = 0; i < 100; i++) {
        u64 rt = ld64(p + 0xd30 + 16ull * i);
        u8 rk = ld8(p + 0xd38 + 16ull * i);
        if (!rt || !rk) continue;
        n++; by[rk & 15]++;
        if (rt >= newest) { newest = rt; newest_k = rk; }
    }
    if (changed || n != n_was || newest != newest_was) {
        char s[160]; size_t m = 0;
        s[0] = 0;
        for (int i = 1; i < 16 && m < sizeof s; i++) if (by[i]) m += (size_t)snprintf(s + m, sizeof s - m, " kind %d x%d", i, by[i]);
        fprintf(stderr, "[net] penalty: %d records in the list%s; newest kind %u at %llu (%s)\n", n, s, newest_k,
                (unsigned long long)newest, where);
        n_was = n; newest_was = newest;
    }
}
/* A match's penalty record, settled at its end (rollback's Online match). At a match's start the game adds a
 * provisional record of kind 6 - the "disconnected" one; at the match's end the results flow's main+0x16acbe0 writes
 * over it what the evaluator says, main+0x16acd30 (0: a clean match, no record), but only while the online session's
 * state is 2. Rollback asks the step's "over" at the fight's end (below); the step's state 6 then leaves the gathering,
 * the session's state drops to 0, and on a slow link that came before the results flow got there: the kind 6 record
 * stayed, one for every clean match, and after a few the game banned the player for "disconnecting" (v0.4.1, 3-player
 * Quickplay; r1 2026-11-18: 4293 hashes 0 DIFFERENT, the record left). So it is settled here as main+0x16acbe0 settles
 * it, when "over" is asked - only the kind 6 record this session added, still the newest (no other one written over),
 * and not on a game cut off from the others in the fight (hle_rb_core.c net_all_gone: its record stays, as the game
 * keeps it for the one who dropped). The results flow's own settling, if it still runs, writes the same.
 * SSBU_RB_PENALTY_SETTLE=0: not (as before). Only with the game's own penalty (SSBU_NET_PENALTY=game): with the ban
 * off (the default) the match's end only empties the list, as the watch does. */
#define PENALTY_ADD  0x7101705170ull   /* (P, kind, replace the newest) */
#define PENALTY_KIND 0x71016acd30ull   /* (): the evaluator's kind, 0 a clean match */
static void penalty_settle(Cpu *c) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_PENALTY_SETTLE"); on = !(e && *e == '0'); }
    online_penalty_watch("the match's end");
    u64 p = penalty_obj(), k6 = penalty_match_k6;
    penalty_match_k6 = 0;
    if (!on || !p || !penalty_game()) return;
    int rb_online_self_cut(void);
    u64 e = ld64(PENALTY_EVAL), o = e ? ld64(e) : 0;
    u64 t0 = ld64(p + 0xd30);
    u8 k0 = ld8(p + 0xd38);
    int st = penalty_session_state();
    if (!k6 || k0 != 6 || t0 != k6 || !o || rb_online_self_cut()) {
        fprintf(stderr, "[net] penalty: the match's record left as it is (newest kind %u at %llu, this match's kind 6 at %llu%s%s; "
                        "the session's state %d)\n", k0, (unsigned long long)t0, (unsigned long long)k6, o ? "" : ", no evaluator",
                rb_online_self_cut() ? ", this game cut off in the fight" : "", st);
        return;
    }
    Cpu keep = *c;
    rt_call(c, PENALTY_KIND);
    u32 kind = (u32)(c->x[0] & 0xff);
    *c = keep;
    c->x[0] = p; c->x[1] = kind; c->x[2] = 1;
    rt_call(c, PENALTY_ADD);
    u32 ok = (u32)(c->x[0] & 1);
    *c = keep;
    fprintf(stderr, "[net] penalty: the match's record %s at its end: kind %u%s (the session's state %d)\n", ok ? "settled" : "NOT settled",
            kind, kind ? "" : " (clean: the provisional record dropped)", st);
    online_penalty_watch("settled");
}

/* The ban check: the online manager's penalty (+0xa0) -> 1 banned now. With the ban off, "no" - and the list emptied,
 * for a player whose records came while nothing watched them (the game's own netcode, rollback off). */
/* signature: 16 words, sha256 48d077dac9b83857 */
HLE_WRAP(7101705be0) {
    if (penalty_game()) {
        f_7101705be0_orig(c);
        static u64 was = 2;
        if ((c->x[0] & 1) != was && penalty_log_on())
            fprintf(stderr, "[net] penalty: the game's ban check says %s (SSBU_NET_PENALTY=game)\n", c->x[0] & 1 ? "BANNED" : "not banned");
        was = c->x[0] & 1;
        return;
    }
    u64 p = ld64(c->x[0] + 8);
    if (p) penalty_clear(p, "the game's ban check");
    static long asked;
    if (++asked <= 3 && penalty_log_on())
        fprintf(stderr, "[net] penalty: the game asked whether this player is banned: no (the online ban is off; %ld so far)\n", asked);
    c->x[0] = 0;
}
/* The ban's end (network time; the popup's minutes are it minus now): 0, as for an empty list, with the ban off. */
/* signature: 16 words, sha256 bceb56e125fe8cf1 */
HLE_WRAP(7101705d60) {
    if (penalty_game()) { f_7101705d60_orig(c); return; }
    c->x[0] = 0;
}

/* SSBU_NET_PENALTY_TEST=<n> (tests, the menus of an online start: hle_rb_core.c's frame end): once the online manager
 * is there, n kind 6 records added with the game's own call (main+0x1705170, as a match's start adds its provisional
 * one), the game's own ban check and ban's end asked (its originals: what the game would do), then the check as every
 * caller reaches it (the wrap above) and the list counted again. Logged as "[net] penalty test: ...". */
void online_penalty_test(Cpu *c) {
    static int n = -1;
    static long wait, frames;
    static u32 kind = 6;
    if (n < 0) {
        const char *e = getenv("SSBU_NET_PENALTY_TEST"), *k = e ? strchr(e, ',') : NULL, *k2 = k ? strchr(k + 1, ',') : NULL;
        n = e && *e ? atoi(e) : 0;
        if (n > PENALTY_RECORDS) n = PENALTY_RECORDS;
        wait = k ? atol(k + 1) : 1800;   /* (,<frames>: that many menu frames after the manager is there - the game's online
                                          * parameters, which weigh the records, are read some seconds after the start) */
        if (k2 && atoi(k2 + 1) >= 1 && atoi(k2 + 1) <= 9) kind = (u32)atoi(k2 + 1);   /* (,<kind>: 1-9, default 6) */
    }
    if (n <= 0) return;
    u64 x = penalty_mgr(), p = penalty_obj();
    if (!x || !p || ++frames < wait) return;
    int want = n;
    n = 0;   /* (once) */
    Cpu keep = *c;
    int added = 0;
    for (int i = 0; i < want; i++) {
        c->x[0] = p; c->x[1] = kind; c->x[2] = 0;
        rt_call(c, PENALTY_ADD);
        added += (int)(c->x[0] & 1);
        *c = keep;
    }
    int in_list = 0;
    for (int i = 0; i < PENALTY_RECORDS; i++) in_list += ld64(p + PENALTY_LIST + 16ull * i) && ld8(p + PENALTY_LIST + 8 + 16ull * i);
    u64 t0 = ld64(p + PENALTY_LIST);
    c->x[0] = x + 0xa0;
    f_7101705be0_orig(c);
    u32 game_banned = (u32)(c->x[0] & 1);
    *c = keep;
    c->x[0] = x + 0xa0;
    f_7101705d60_orig(c);
    i64 game_end = (i64)c->x[0];
    *c = keep;
    fprintf(stderr, "[net] penalty test: %d kind %u records added (%d said done), %d in the list; the game's own check (its code, with the ban's end of this mode): %s, ban's end %lld "
                    "(%lld minutes after the newest record, at %llu)\n", want, kind, added, in_list, game_banned ? "BANNED" : "not banned",
            (long long)game_end, t0 ? ((long long)game_end - (long long)t0) / 60 : 0, (unsigned long long)t0);
    c->x[0] = x + 0xa0;
    rt_call(c, 0x7101705be0ull);   /* (as the game's callers reach it) */
    u32 banned = (u32)(c->x[0] & 1);
    *c = keep;
    c->x[0] = x + 0xa0;
    rt_call(c, 0x7101705d60ull);
    i64 end = (i64)c->x[0];
    *c = keep;
    in_list = 0;
    for (int i = 0; i < PENALTY_RECORDS; i++) in_list += ld64(p + PENALTY_LIST + 16ull * i) && ld8(p + PENALTY_LIST + 8 + 16ull * i);
    fprintf(stderr, "[net] penalty test: OpenSmash's check (%s): %s, ban's end %lld, %d records left in the list\n",
            penalty_game() ? "SSBU_NET_PENALTY=game" : "the ban off", banned ? "BANNED" : "not banned", (long long)end, in_list);
}

static void penalty_eval_log(const char *where) {
    u64 e = ld64(PENALTY_EVAL), o = e ? ld64(e) : 0;
    if (!o) return;
    fprintf(stderr, "[net] penalty evaluator (%s): flags %03llx, +0x18 %u; idle %u, +0x20 %u, +0x24 %u, +0x28 %u, +0x2c %u, +0x30 %u, "
                    "+0x34 %u, +0x38 %u, +0x3c %u; players %02x\n", where, (unsigned long long)(ld64(o) & 0x3ff), ld32(o + 0x18),
            ld32(o + 0x1c), ld32(o + 0x20), ld32(o + 0x24), ld32(o + 0x28), ld32(o + 0x2c), ld32(o + 0x30), ld32(o + 0x34),
            ld32(o + 0x38), ld32(o + 0x3c), ld8(o + 0xc));
}

/* ---- 1-on-1 only (display.ini online_1v1_only, the settings menu's Online > 1-on-1 only) ----
 * Quickplay puts a player in matches of three and four, which rollback does not play, whatever was
 * asked for (the lobby's server takes the nearest open gathering when none fits the rules).
 *
 * Left from the lobby (2026-12-28). Quickplay's rounds are a machine of the game's own, IngameCallSequenceScene: the state at
 * +0x178, its stack at +0x128 (the top's place at +0x174), the frame at +0x17c, the child scenes at +0x188 (the last one's result
 * at +0x40). Its state 3 (main+0x2310570) runs the practice room a player waits in, and goes by how that ended: 3, the players
 * are found: state 4, the match; 4, the player went back: the machine ends with 2 (+0x190), and the sequence above it
 * (main+0x236a578) leaves the gathering and opens the character select. So with more than one other player found the result is
 * made the player's own going back, before anything of the match is set up. State 4 (main+0x23108b0) is looked at too, on its
 * first frame: a round that comes to it without the practice room, after a match. The others see a player who left the room.
 *
 * And from the match, when neither saw it (only_two, below): such a match is cut short as it starts.
 * The way the game has for it: main+0x16ce7c0 (step, 2), the match cut short, which the step calls itself when the stations'
 * games disagree (+0x5f, main+0x16d6ae8). Then 30 frames on its session ends (main+0x16cced0: with +0x5f set the error -0x3de is
 * queued, the game's own message), the scene ends and the game leaves the gathering. Asked at the step's match state (4) alone:
 * before it the call sends the others the end. At 4 the step puts the end into what it sends each frame, so what goes to the
 * others is stopped first (net_quiet_to): they find a player gone and play on. The game's message is answered as after Leave
 * online play. A match still on 10 s later: the connection to the server ended too, as that does. */
void leave_popup_arm(void);   /* (host.c) */
void menu_toast(const char *text);
#define ROUND_WAIT 0x7102310570ull    /* (the machine's state 3, the practice room) */
#define ROUND_MATCH 0x71023108b0ull   /* (its state 4, the match) */
#define ONLINE_KIND 0x71053050f0ull   /* (which online play: 0x07010101 Quickplay, ..102 two at one console, 0x07010200 an arena) */
static GuestFn *round_wait, *round_match;
/* The players of the room now: this game and the others whose own traffic came in the last 2 s. The game's session is asked as
 * well: the stations connected (+0xa000), and those whose player it has (+0xa798 on, a place each 0x1350: main+0x230c3d8). */
static int room_players(const char *where) {
    u32 ips[8];
    int n = net_recent_peers(ips, 8, 5000), heard = 0, joined = 0, known = 0;
    for (int i = 0; i < n; i++) heard += net_heard_ago(ips[i]) <= 2000;
    u64 g = ld64(PENALTY_MGR), x = g ? ld64(g + 8) : 0, ss = x ? ld64(x + 0x88) : 0;
    if (ss) {
        u32 on = ld32(ss + 0xa000) & 0xffff;
        for (int i = 0; i < 16; i++) {
            u64 p = ss + 0xa798 + 0x1350ull * (u64)i;
            u8 id = ld8(p);
            joined += on >> i & 1;
            known += id < 16 && ld8(p + 2) && on >> id & 1;
        }
    }
    int players = heard > 1 ? heard + 1 : joined > 2 && known > 2 && n > 1 ? known : 2;
    fprintf(stderr, "[net] 1-on-1 only: %s: %d other games sent to, %d heard in the last 2 s; the game's session: %d stations, %d players: %s\n",
            where, n, heard, joined, known, players > 2 ? "back to the character select" : "a 1-on-1, played");
    return players;
}
static int only_two_asked(void) { return display_online_only_two() && ld32(ONLINE_KIND) == 0x07010101u; }
/* ---- the preferred rules in Quickplay (2026-12-28) ------------------------------------------------
 * The game keeps them at main+0x5306970, ten bytes: +0 used at all, +1 the format (1 everyone, 2 teams, 3 1-on-1), +2 time, stock
 * or stamina, +3..+5 their numbers, +6 the stages (1 all, 2 hazards off, 3 Battlefield form, 4 Omega, 5 Small Battlefield), +8 the
 * items and the Final Smash Meter. Read out of the save as Quickplay opens (main+0x236b384), changed by its own screen
 * (main+0x1c9c2d8), written back as it closes (main+0x2371c60). What goes by them: the room this game opens (main+0x168ae00: with
 * 1-on-1 for 2 players, else 4), the search's rules (main+0x16963d0) and the match's when this game's are taken (main+0x1791c60).
 * The search itself asks for no size of room, so an open room of 4 may still be joined: 1-on-1 only leaves it, as above.
 * Here, at each picture while Quickplay is on: the format is 1-on-1 with Online > 1-on-1 only, and the stages are "hazards off"
 * with a list of stages for Quickplay (hle_online_stages.c), which the other forms would go past. The rest is the player's. */
#define RULES 0x7105306970ull
int online_stages_listed(void);   /* (hle_online_stages.c) */
int quickplay_now(void) { u32 k = ld32(ONLINE_KIND); return k == 0x07010100u || k == 0x07010101u || k == 0x07010600u; }
void quickplay_rules(void) {   /* (host.c, each picture's end) */
    static int in;
    static u8 saved[10];   /* (as they came out of the save) */
    if (!quickplay_now()) { in = 0; return; }
    int two = display_online_only_two(), list = online_stages_listed();
    u8 now[10], to[10];
    for (int i = 0; i < 10; i++) to[i] = now[i] = ld8(RULES + (u64)i);
    if (!in) memcpy(saved, now, sizeof saved);
    if (two) {
        if (!to[1]) { static const u8 NEW[10] = {1, 3, 1, 2, 2, 2, 1, 0, 0x1e, 0x02}; memcpy(to, NEW, sizeof to); }   /* (never set: the game's own first ones, main+0x1ca3cd4) */
        to[0] = 1; to[1] = 3;
    }
    if (list && to[0]) to[6] = 2;
    if (memcmp(to, now, sizeof to)) {
        for (int i = 0; i < 10; i++) if (to[i] != now[i]) st8(RULES + (u64)i, to[i]);
        static long said;
        if (said++ < 40) fprintf(stderr, "[net] Quickplay's preferred rules: used %d, format %d, stages %d -> %d, %d, %d%s\n", now[0], now[1], now[6], to[0], to[1], to[6],
                                 list ? " (a list of stages is on)" : "");
        if (in && memcmp(now, saved, sizeof now))   /* (changed on the game's screen, not read again out of the save) */
            menu_toast(two && (now[0] != 1 || now[1] != 3) ? "Quickplay stays 1-on-1 (Esc > Online > 1-on-1 only)" : "Quickplay stays on your list of stages (Esc > Online > Quickplay stages)");
    }
    in = 1;
}
static void only_two_said(int players) {
    char t[96];
    snprintf(t, sizeof t, "%d players in this room: back to the character select", players);
    menu_toast(t);
}
static void round_wait_hook(Cpu *c) {
    u64 at = c->x[0], scenes = at ? ld64(at + 0x188) : 0;
    if (scenes && ld32(at + 0x17c) && ld32(scenes + 0x40) == 3 && only_two_asked()) {
        u64 a = ld64(scenes + 0x28), b = ld64(scenes + 0x20);   /* (the practice room is over: as the state itself asks) */
        if (a && b && !ld64(a + 0x60) && ld64(a + 0x30) == ld64(a + 0x38) && !ld64(b + 0x10)) {
            int players = room_players("the players are found");
            if (players > 2) { st32(scenes + 0x40, 4); only_two_said(players); }
        }
    }
    round_wait(c);
}
static void round_match_hook(Cpu *c) {
    u64 at = c->x[0];
    u32 top = at ? ld32(at + 0x174) : 99;
    if (top < 19 && !ld32(at + 0x17c) && ld32(at + 0x178) == 4 && ld32(at + 0x128 + 4ull * top) == 4 && only_two_asked()) {
        int players = room_players("a match is about to be set up");
        if (players > 2) {   /* (as state 3 does for a player who goes back) */
            if (ld8(at + 0x198)) { st8(at + 0x199, 1); st32(at + 0x128 + 4ull * top, 8); }
            else { st32(at + 0x190, 2); st32(at + 0x128 + 4ull * top, 1); }
            only_two_said(players);
            return;
        }
    }
    round_match(c);
}
void only_two_install(void) {   /* (host.c, before the game starts) */
    u64 a = rt_hook_function(ROUND_WAIT, rt_native(round_wait_hook, "Quickplay's room (1-on-1 only)"));
    if (a) round_wait = rt_lookup(a);
    u64 b = rt_hook_function(ROUND_MATCH, rt_native(round_match_hook, "Quickplay's match (1-on-1 only)"));
    if (b) round_match = rt_lookup(b);
    fprintf(stderr, "[net] 1-on-1 only: %s (Online > 1-on-1 only); the room %s, the match %s\n", display_online_only_two() ? "on" : "off",
            a ? "watched" : "NOT watched", b ? "watched" : "NOT watched");
}
static void only_two(Cpu *c, u64 self) {
    int online_quickplay_people(void);   /* (hle_rb_core.c) */
    int rb_online_match_now(void), online_drop_server(void);
    static u64 left_self, left_at;
    static int looked, late;
    u8 state = ld8(self + 0x62);
    if (state != 4) looked = 0;
    if (left_at && (self != left_self || state >= 6 || state < 4)) {
        fprintf(stderr, "[net] 1-on-1 only: the match is left (state %u, %.1f s after)\n", state, (double)(rt_now_ns() - left_at) / 1e9);
        left_at = 0;
    }
    if (left_at && !late && rt_now_ns() - left_at > 10000000000ull) {
        late = 1;
        fprintf(stderr, "[net] 1-on-1 only: the match is still on (state %u, end %u/%u): the connection to the server ended too\n", state, ld8(self + 0x63), ld16(self + 0x64));
        online_drop_server();
        leave_popup_arm();
    }
    if (state != 4 || looked) return;
    looked = 1;   /* (once a match, as it starts: turned on during one, it counts from the next) */
    if (!display_online_only_two()) return;
    u32 ips[8];
    int people = online_quickplay_people(), others = net_recent_peers(ips, 8, 30000);
    if (people <= 2 || others < 2 || rb_online_match_now() > 0 || ld8(self + 0x63)) {
        if (people || others > 1) fprintf(stderr, "[net] 1-on-1 only: not left: melee mode %u, %d people by the game's table, %d other games\n",
                                          ld8(0x71052C51B0ull), people, others);
        return;
    }
    net_quiet_to(ips, others, 20000);
    st8(self + 0x5F, 1);
    static Cpu keep;
    keep = *c;
    c->x[0] = self; c->x[1] = 2;
    rt_call(c, SCENE_END);
    *c = keep;
    left_self = self; left_at = rt_now_ns(); late = 0;
    leave_popup_arm();
    char t[96];
    snprintf(t, sizeof t, "%d players in this match: leaving it (1-on-1 only is on)", people);
    menu_toast(t);
    fprintf(stderr, "[net] 1-on-1 only: a Quickplay match of %d: left as it starts (end %u/%u in %u frames)\n", people, ld8(self + 0x63), ld16(self + 0x64), ld16(self + 0x66));
}

/* FUN 0x71016d7730: the per-frame step of the same object (a state machine at this+0x62, 0..5;
 * it calls 0x71016cc940 itself in one state) that reads the delay at this+0x41 to decide how far
 * the local inputs run ahead of the remote ones. With our servers the setter was never seen to
 * run, so a number chosen by hand is also applied here before every step, and the game's value
 * and state are logged when they change (SSBU_NET_DELAY_LOG=1: every 600 calls too). */
/* signature: 16 words, sha256 7e149cf38a92e47e */
HLE_WRAP(71016d7730) {
    u64 self = c->x[0];
    static int logged_state = -1, logged_delay = -1, verbose = -1;
    static long calls;
    if (verbose < 0) { const char *v = getenv("SSBU_NET_DELAY_LOG"); verbose = v && v[0] == '1'; }
    u8 state = ld8(self + 0x62), game = ld8(self + 0x41);
    int want = online_delay_setting();
    if (want >= 0 && want != game) st8(self + 0x41, (u8)want);
    calls++;
    if (state != logged_state || game != logged_delay || (verbose && calls % 600 == 0)) {
        logged_state = state; logged_delay = game;
        fprintf(stderr, "[net] online step: state %u, delay %u (base %u, flag %u), setting %d, call %ld; relay role %u (mode %u, flag %u), "
                        "station %u, result %u, end %u/%u\n",
                state, game, ld8(self + 0x43), ld8(self + 0x3C), want, calls, ld8(self), ld8(0x71052C51B0ull), ld8(0x71052C51B6ull),
                ld8(self + 1), ld8(self + 0x5E), ld8(self + 0x63), ld16(self + 0x64));
        if (state >= 5) penalty_eval_log(state == 5 ? "state 5" : "state 6");
    }
    online_pads_local(self, 0);
    online_penalty_watch("online step");
    only_two(c, self);
    {   /* (#686: which netcode plays this match - gn_match_end, below) */
        int rb_online_match_now(void);
        if (state < 4) gn_rb_played = 0;
        gn_match = state == 4 && !gn_rb_played && rb_online_match_now() <= 0;
    }
    {   /* (rollback's Online match: the step's own ends of the match. Its end asked is +0x63 - 1 over, main+0x16d5e50 when
         * main+0x16acd30 says so; 2 cut short, main+0x16ce7c0 - counted down at +0x66 to state 6, the step moving on to
         * state 5 at once. Those come from the game's own netcode, each game on its own and at its own logic frame, not
         * from the fight: a Quickplay match ended on one game at its logic frame 3065 and went on to 3466 on the other,
         * the games apart from there (the desync of a Quickplay match at 6599 before, too); the step's check that the
         * stations' games agree (main+0x16cf1d0, +0x5f: with rollback a frame runs first on a guessed pad) cut one short
         * at its logic frame 37, and the game left the gathering. So the step is not run while rollback plays the match
         * (below), and what main+0x16d5e50 asks meanwhile is taken back. Once the fight is over - the same logic frame on
         * both games - the step runs again with "over" asked, the game's own end of a match: its state 5, then 6.
         * "Over" asked, 30 frames on main+0x16cced0 calls the step's +0x68 (main+0x156b860 -> the Online melee scene's
         * main+0x15695a0: its +0x53, the "match over" main+0x156a570 waits for) and the step goes to state 6; the results
         * follow, result mode on 118-137 frames after the fight, and the games pass them (Quickplay and Battle Arena, EOS
         * relay forced, 60 ms + 1 % loss). Run through the fight instead (SSBU_RB_STEP_RUN=1), the step ends rollback's
         * fight at its first frame. SSBU_RB_OVER_AFTER=<frames>: asked that many frames after the fight.)
         * SSBU_RB_STEP_END=1: left as the game does it.) */
        int rb_online_match_now(void);
        static int keep = -1, played, after = -1, since;
        static u64 played_self;
        if (after < 0) { const char *e = getenv("SSBU_RB_OVER_AFTER"); after = e && *e ? atoi(e) : 0; }
        static long undone;
        if (keep < 0) { const char *e = getenv("SSBU_RB_STEP_END"); keep = e && *e == '1'; }
        u8 asked = ld8(self + 0x63);
        {   /* (the sudden death's new session, states 1-3, before the step's match state: the game's check answers "over"
             * again there at once - the first fight's result - and asks it, kind 1, in 30 frames: latch 1 at state 1 in a
             * pair whose states 1-3 took a few calls (wF1). Taken back, the latch with it, as at state 4 below: with more
             * calls in states 1-3 (a slow link) the new session would end there, the sudden death never played. The latch
             * stays set: cleared, the step would ask the game again at every call, main+0x16b9520 with it) */
            int rb_sd_hold_now(void);
            u8 st = ld8(self + 0x62);
            if (!keep && sd_ended && rb_sd_hold_now() && rb_online_match_now() > 0 && st >= 1 && st <= 3 && asked == 1) {
                static long sd_undone;
                if (++sd_undone <= 5)
                    fprintf(stderr, "[net] rollback's Online match, a sudden death's hold: the game's own \"over\" in the new session taken back "
                                    "(state %u, latch %u; %ld so far)\n", st, ld8(self + 0x5E), sd_undone);
                st8(self + 0x63, 0); st16(self + 0x64, 0); st16(self + 0x66, 0);
                asked = 0;
            }
        }
        {   /* (SSBU_RB_OVER_LATE: the other game's end moved this step on while rollback plays the match here) */
            static int late_on = -1;
            if (late_on < 0) { const char *e = getenv("SSBU_RB_OVER_LATE"); late_on = !(e && *e == '0'); }
            u8 st = ld8(self + 0x62);
            if (late_on && !keep && played && self == played_self && rb_online_match_now() > 0 && (st == 5 || st == 6) && !asked && !late_moved) {
                late_moved = 1; late_held = 0; late_self = self;
                fprintf(stderr, "[net] online step: moved to state %u by the other game's end while rollback's fight runs here (logic frame %u): "
                                "left out to this fight's end, then \"over\" asked\n", st, ld32(0x71052c5184ull));
            }
        }
        if (!keep && rb_online_match_now() > 0 && ld8(self + 0x62) == 4 && rb_sd_end_let(self)) {
            /* (the step stays left out; its count down to the end, and the end itself, as its tail does them: +0x66
             * down by one a call, main+0x16cced0 when it reaches 0. The step's state 6 then runs on the next call.) */
            u16 left = ld16(self + 0x66);
            if (left > 1) st16(self + 0x66, (u16)(left - 1));
            else if (left == 1) {
                st16(self + 0x66, 0);
                sd_ended = 1;
                /* (+0x5e: the step's latch of the game's own "the match is over" - main+0x16d5e50 asks main+0x16acd30 while it
                 * is 0 and keeps the answer there. At TIME! of a tie the game sometimes answers "over" before the sudden death
                 * is set up (kind 1 asked at the fight's last logic frame, taken back above, the latch left at 1): the
                 * session then ended with that latch set, the scene took the match as over - no new session, the game left
                 * the gathering, the pad frame controller stayed in its online mode, both games stalled 10 s and split
                 * (wsdB2, sdB1 2026-11-17; every passing tie had 0 there). The sudden death is the match going on: cleared.
                 * SSBU_RB_SD_KEEP_LATCH=1: left set, as before) */
                const char *keep_latch = getenv("SSBU_RB_SD_KEEP_LATCH");
                if (ld8(self + 0x5E) && !(keep_latch && *keep_latch == '1')) {
                    fprintf(stderr, "[net] rollback's Online match, a sudden death's hold: the step's \"match over\" latch (+0x5e = %u) cleared\n",
                            ld8(self + 0x5E));
                    st8(self + 0x5E, 0);
                }
                fprintf(stderr, "[net] rollback's Online match, a sudden death's hold: the step's session ended as the game ends it (kind %u, code %u; "
                                "logic frame %u)\n", asked, ld16(self + 0x64), ld32(0x71052c5184ull));
                static Cpu keep_c;
                keep_c = *c;
                c->x[0] = self; c->x[1] = asked;
                rt_call(c, STEP_END);
                *c = keep_c;
                online_pads_local(self, 1);
                return;
            }
        } else if (!keep && rb_online_match_now() > 0 && ld8(self + 0x62) == 4) {
            played = 1; played_self = self; since = 0; late_moved = 0;
            gn_rb_played = 1; gn_match = 0;
            if (asked) {
                if (++undone <= 5 || undone % 600 == 0)
                    fprintf(stderr, "[net] rollback's Online match: the game's own end of the match taken back (kind %u: %s, code %u%s; logic frame %u; %ld so far)\n",
                            asked, asked == 1 ? "over" : "cut short", ld16(self + 0x64), ld8(self + 0x5F) & 1 ? ", stations apart" : "",
                            ld32(0x71052c5184ull), undone);
                if (asked == 2) { st8(self + 0x5F, ld8(self + 0x5F) & ~1); st8(self + 0x3B, 0); }
                st8(self + 0x63, 0); st16(self + 0x64, 0); st16(self + 0x66, 0);
            }
        } else if (played && rb_online_match_now() <= 0 && self == played_self && ld8(self + 0x62) == 4 && asked != 1 && ++since < after) {
            /* (meanwhile a cut short - the step's checks on what it did not run - is taken back too) */
            if (asked == 2) {
                fprintf(stderr, "[net] online step: a cut short taken back after rollback's fight (code %u, %d frames after)\n", ld16(self + 0x64), since);
                st8(self + 0x5F, ld8(self + 0x5F) & ~1); st8(self + 0x3B, 0); st8(self + 0x63, 0); st16(self + 0x64, 0); st16(self + 0x66, 0);
            }
        } else if (played && rb_online_match_now() <= 0) {
            /* (the other game's end first: with rollback the two games end the fight at the same logic frame but not at
             * the same moment, and the game that ends first asks its "over" at once - its state 5 tells the other game,
             * whose step the game's own netcode then moves to state 6 with no end asked while that game still plays the
             * fight's last frames (the "they left" LEFT and "state 6, end 0/0" together in the logs). At its fight's end
             * the step was no longer at 4, "over" was not asked, and the game's state 6 asked its own end some 30 frames
             * on: kind 2 "cut short", code 1 - the match a disconnection on that game, no results of its own, the
             * provisional penalty record kept (14 of 195 rollback Online matches in the players' logs, 26-30/11). So a
             * step moved to 5 or 6 by the other game while rollback played the match gets the same "over" at the fight's
             * end. The other game's end can also come right AFTER this fight is over and before the step's next call: the
             * step is then found at 5 or 6 here with no end asked (asked 0, "end 0/0") and never seen moved while the fight
             * ran (late_moved 0) - the same "cut short, code 1" otherwise (seen in a 0.5.4 / 0.5.5 pair, 01/12). This
             * game's step is left out through the fight and asks its own end only at state 4 (this branch), so at that
             * moment a step at 5 or 6 with nothing asked was moved by the other game's end: the same "over".
             * SSBU_RB_OVER_LATE=0: as 0.5.4, both) */
            static int late_on = -1;
            if (late_on < 0) { const char *e = getenv("SSBU_RB_OVER_LATE"); late_on = !(e && *e == '0'); }
            u8 st_now = ld8(self + 0x62);
            int moved_at_end = !late_moved && asked == 0;
            if (late_on && self == played_self && (st_now == 5 || st_now == 6) && ((late_moved && asked != 1) || moved_at_end)) {
                fprintf(stderr, "[net] online step: rollback's fight is over, the step moved on by the other game's end%s (state %u, end %u/%u): "
                                "the game's own \"over\" asked as at state 4 (logic frame %u)\n", moved_at_end ? " just after it" : "",
                        st_now, asked, ld16(self + 0x64), ld32(0x71052c5184ull));
                st8(self + 0x5F, ld8(self + 0x5F) & ~1); st16(self + 0x64, 0); st16(self + 0x66, 0x1E); st8(self + 0x63, 1);
                asked = 1;
                penalty_settle(c);
                arena_scene_end(c, self);
            } else if (self == played_self && ld8(self + 0x62) == 4) {
                if (asked != 1) { st8(self + 0x5F, ld8(self + 0x5F) & ~1); st16(self + 0x64, 0); st16(self + 0x66, 0x1E); st8(self + 0x63, 1); }
                fprintf(stderr, "[net] online step: rollback's fight is over: the game's own \"over\" asked (was %u; logic frame %u)\n", asked, ld32(0x71052c5184ull));
                penalty_settle(c);
                arena_scene_end(c, self);
            }
            played = 0; late_moved = 0;
        }
    }
    {   /* (the match's end asked: +0x63 the kind - 1 the game over, as from main+0x16d5e50; 2 cut short, main+0x16ce7c0 -
         * +0x64 its code, +0x66 the frames left before the step ends it, state 6. Said once each time it is set) */
        static u8 end_was;
        u8 end = ld8(self + 0x63);
        if (end != end_was) {
            end_was = end;
            if (end == 1) online_match_over();
            if (end) penalty_eval_log(end == 1 ? "the match over" : "the match cut short");
            if (end) fprintf(stderr, "[net] online step: the match's end asked (kind %u: %s, code %u, in %u frames; state %u, logic frame %u; "
                             "relay role %u, heard %u, quiet check %u/%u, last heard %llu, stations apart %u)\n",
                             end, end == 1 ? "over" : end == 2 ? "cut short" : "?", ld16(self + 0x64), ld16(self + 0x66), state, ld32(0x71052c5184ull),
                             ld8(self), ld16(self + 2), ld8(self + 0x3E), ld8(self + 0x3F), (unsigned long long)ld64(self + 0x98), ld8(self + 0x5F));
            if (end == 2) gn_match_end(self, state);   /* (#686: the scene's end of a match the game's own netcode played) */
        }
        static long heard_log;
        if (verbose && ++heard_log % 600 == 0)
            fprintf(stderr, "[net] online step: relay role %u, heard %u, quiet check %u/%u, last heard %llu, keep-alive sent %llu\n", ld8(self), ld16(self + 2),
                    ld8(self + 0x3E), ld8(self + 0x3F), (unsigned long long)ld64(self + 0x98), (unsigned long long)ld64(self + 0x80));
    }
    {   /* (rollback's Online match: the 31 s quiet check, main+0x16cf320 -> main+0x16cf7c4: +0x98 not renewed for 31 s
         * and +0x3e armed: the match cut short, code 2, on both games - "INCONTRO ANNULLATO" - at logic frame 1700 of a
         * Battle Arena match, every time. +0x98 is renewed by main+0x16d5e50 (main+0x16d75dc) each time a lockstep frame
         * has every station's pads, on a game whose +0x0 is 0; with the step left out (below) no station sends its pads,
         * so it is never renewed. +0x0 is not the arena's host: it is a relay role (a station that plays no pads of its
         * own and passes the others' on, main+0x16cf3e0, its keep-alive once a second, main+0x16d8c48), set when the
         * object is made (main+0x16d5b10 from main+0x134c09c) from the game's mode, main+0x52c51b0 (20 Battle Arena, 14
         * Quickplay: 0 on both games, as it should) and main+0x52c51b6; the gathering's owner and host in the NEX store
         * are the arena's maker, as the game expects. While
         * rollback plays the fight its link hears the other game every frame and says when it is gone (net_gone_check),
         * so the check is marked as already said (+0x3f), through the results to the step's own end (state 5 or 6:
         * "over" is asked in the results, above), and put back then. SSBU_RB_QUIET_CHECK=1: left on.) */
        int rb_online_match_now(void);
        static int keep = -1, marked;
        static u64 marked_self, marked_heard, marked_ns;
        static u8 was;
        if (keep < 0) { const char *e = getenv("SSBU_RB_QUIET_CHECK"); keep = e && *e == '1'; }
        int now = rb_online_match_now() > 0;
        if (marked && (state > 4 || self != marked_self || (state < 4 && !now))) {   /* (kept through the results: "over" is asked there, below the fight) */
            /* (2026-12-11) Its clock renewed as it comes back. +0x98, when the other station was last heard (ns since boot,
             * main+0x16cf7c4: now - +0x98 >= 31 s), was never renewed while the step was left out, so the check put back
             * at the results found the whole fight's quiet and queued -989 at once (main+0x16cfc44: "A connection error
             * has occurred.", 0.04 s after every rollback fight's end in the owner's logs; the popup never closed, and the
             * other game, as it got the same, went silent). It is moved on by the time the check was off: the 31 s count
             * from now, as if heard as the check came back. SSBU_RB_QUIET_RENEW=0: left as it was. */
            static int renew = -1;
            if (renew < 0) { const char *e = getenv("SSBU_RB_QUIET_RENEW"); renew = !(e && *e == '0'); }
            if (self == marked_self) {
                u64 heard = ld64(self + 0x98), moved = marked_heard + (rt_now_ns() - marked_ns);
                if (renew && marked_heard && heard < moved) {
                    st64(self + 0x98, moved);
                    fprintf(stderr, "[net] online step: the quiet check's last heard renewed (%.1f s on, the time it was off)\n", (double)(moved - heard) / 1e9);
                }
                st8(self + 0x3F, was);
            }
            marked = 0;
            fprintf(stderr, "[net] online step: the game's quiet check back (state %u)\n", state);
        }
        if (!keep && now && !ld8(self) && ld8(self + 0x63) == 0 && (state == 4 || (marked && state < 4))) {
            if (!marked) {
                was = ld8(self + 0x3F); marked = 1; marked_self = self; marked_heard = ld64(self + 0x98); marked_ns = rt_now_ns();
                fprintf(stderr, "[net] rollback's Online match: the game's 31 s quiet check off (armed %u, relay role %u)\n", ld8(self + 0x3E), ld8(self));
            }
            if (!ld8(self + 0x3F)) st8(self + 0x3F, 1);
        }
    }
    {   /* (rollback's Online match, from the step's match state on to the fight's end: the step itself is not run. It is
         * the game's own lockstep - each frame its station's pads to the other's step, their checks, its own ends of
         * the match - and with the pads rollback's (above) the fight needs none of it, while each of its decisions,
         * taken on each game apart, could stop one game's fight and not the other's. What it asked meanwhile (taken back
         * above) and the results run on it once the fight is over. The Pia session and the NEX connection live on
         * their own. SSBU_RB_STEP_RUN=1: the step runs all the same.) */
        int rb_online_match_now(void);
        static int run = -1;
        static long skipped;
        if (run < 0) { const char *e = getenv("SSBU_RB_STEP_RUN"); run = e && *e == '1'; }
        if (!run && rb_online_match_now() > 0 && (ld8(self + 0x62) == 4 || (late_moved && self == late_self && late_held++ < LATE_HOLD))) {
            if (!skipped++) fprintf(stderr, "[net] rollback's Online match: the game's own step left out while rollback plays the match (logic frame %u)\n",
                                    ld32(0x71052c5184ull));
            online_pads_local(self, 1);
            return;
        }
        if (skipped) { fprintf(stderr, "[net] online step: run again (left out %ld times; state %u)\n", skipped, ld8(self + 0x62)); skipped = 0; }
    }
    f_71016d7730_orig(c);
    online_pads_local(self, 1);
}
