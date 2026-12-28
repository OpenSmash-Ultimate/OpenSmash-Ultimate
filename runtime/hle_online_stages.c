/* The stages of online matches: Omega stages as Final Destination alone, and the stages this game draws from in Quickplay.
 *
 * In the game (13.0.5, read off the binary): main+0x3271490 (vector<u64> *out, sorted, kind, form) builds the list of the stages that
 * main+0x32719f0 allows (the stage list's ui_stage_ids, each one's can_select asked with kind 1, its DLC owned with form 1 or 2, its
 * is_usable_flag on one game version), sorted by display order when asked. A match's set-up is one game's, sent to the others (each
 * game's generator is its own: two drawing would differ): a stage is out of these when this game draws it. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "display.h"
#include "host.h"

int online_streams_open(void);   /* (hle_online.c) */

/* ---- Omega stages online: Final Destination alone (display.ini online_omega_fd, the settings menu's Online > Omega stages) ----
 * With Omega form in the online preferences, Final Destination instead of the other stages'
 * Omega forms. In the game (13.0.5, read off the binary) a random stage of any mode comes from a "bag" of stages, one
 * for each form (0 normal, 1 Battlefield, 2 Omega): vectors of ui_stage_ids at the bag's + 8, + 0x20 and + 0x38.
 * main+0x17a91b0 (bag, form, stages switched on) fills an empty one from the list of the allowed stages
 * (main+0x3271490, its call at main+0x17a9208), takes out those switched off and shuffles it; main+0x17a96c0 (bag, form) and main+0x17a97a0 (which fills it
 * first) take its last one; the online match set-ups draw with them too (main+0x16c62e0, 0x16c7254, 0x16fa630...).
 * Final Destination is in the Omega bag as every stage is: the game draws it there by itself, now and then.
 * Here, connected to the online server and the setting on, the Omega bag is made to hold Final Destination alone. It is
 * a draw this game makes that changes, and what is drawn is sent to the other game as always: both play on the same
 * stage. The other game's draws, and the normal and Battlefield bags, are the game's own. A stage list without Final
 * Destination (a mod's) leaves the bag whole. */
#define FD_ID 0xc40bf5050ull   /* (hash40 "ui_stage_end") */
#define ID_TAG 0x69ull         /* (a ui_stage_id's top byte) */
#define FORM_OMEGA 2
#define FILL_CALL 0x71017a920cull   /* (the return from main+0x17a91b0's call at main+0x17a9208) */
static _Thread_local int omega_fill, omega_fd_allowed;   /* (an Omega bag is being filled on this thread; its list has Final Destination) */

static int omega_fd_on(void) { return display_online_omega_fd() && online_streams_open(); }
static void omega_say(const char *what, u64 from) {
    static long said;
    if (said++ < 200) fprintf(stderr, "[online] Omega stages: %s (from main+%#llx)\n", what, (unsigned long long)(from - 0x7100000000ull));
}

/* ---- the stages of Quickplay (Settings > Online > Quickplay stages; the list: hle_select_screens.c sel_online_*) ---------------
 * A match on a stage tournaments play on, without a mod that takes the others off the game's stage
 * list - they stay to be played offline. Each game draws a stage for the match as it sets its own rules up (main+0x1792240, from
 * main+0x1791c60, form 0: hle_online_delay.c quickplay_rules), and one of the two games' is played, as with the rules. It draws out of
 * a bag filled by main+0x17a91b0: the list of the allowed stages it is filled from keeps the list's alone. None of them allowed, or
 * nothing left in the bag: filled as the game does. */
#include "select_screens.h"
int quickplay_now(void);   /* (hle_online_delay.c) */
static _Thread_local int list_fill;   /* (a bag of Quickplay's is being filled on this thread) */
int online_stages_listed(void) {
    return sel_online_mode() != SEL_ONLINE_ALL;
}
static void list_keep(u64 out) {   /* (the game's vector: what is not on the list out of it) */
    u64 b = ld64(out), e = ld64(out + 8), w = b, n = 0;
    if (e < b || (e - b) % 8 || e - b > 8 * 4096) return;
    for (u64 a = b; a < e; a += 8) n += sel_online_has(ld64(a));
    static long said;
    if (said++ < 40) fprintf(stderr, "[online] Quickplay stages: %llu allowed, %llu of them on the list%s\n", (unsigned long long)((e - b) / 8), (unsigned long long)n, n ? "" : ": left whole");
    if (!n) return;
    for (u64 a = b; a < e; a += 8) { u64 id = ld64(a); if (sel_online_has(id)) { st64(w, id); w += 8; } }
    st64(out + 8, w);
}

/* (bag, form, stages switched on): the form's vector of the bag filled, shuffled */
/* signature: 16 words, sha256 fd4f3bbae08d9659 */
HLE_WRAP(71017a91b0) {
    u64 bag = c->x[0], from = c->x[30];
    if (!(u32)c->x[1] && quickplay_now() && online_streams_open() && online_stages_listed()) {
        Cpu was = *c;
        list_fill = 1;
        f_71017a91b0_orig(c);
        list_fill = 0;
        if (ld64(bag + 8) == ld64(bag + 0x10)) { *c = was; f_71017a91b0_orig(c); }   /* (the only ones were switched off) */
        return;
    }
    if ((u32)c->x[1] != FORM_OMEGA || !omega_fd_on()) { f_71017a91b0_orig(c); return; }
    omega_fill = 1; omega_fd_allowed = 0;
    f_71017a91b0_orig(c);
    omega_fill = 0;
    u64 v = bag + 0x38, b = ld64(v), e = ld64(v + 8);
    if (!omega_fd_allowed) { omega_say("Final Destination is not in the game's stage list: left as they are", from); return; }
    if (!b || e <= b || (e - b) % 8) return;   /* (empty: nothing to draw, as the game left it) */
    st64(b, ID_TAG << 56 | FD_ID);
    st64(v + 8, b + 8);
}

/* (bag, form) -> the stage drawn: the form's vector's last one. A bag filled before the game went online still holds the
 * other stages. */
/* signature: 16 words, sha256 f83014b18e0b2b8b */
HLE_WRAP(71017a96c0) {
    u64 from = c->x[30];
    int omega = (u32)c->x[1] == FORM_OMEGA && omega_fd_on();
    f_71017a96c0_orig(c);
    if (!omega || c->x[0] >> 56 != ID_TAG || !(c->x[0] & 0xffffffffffull)) return;   /* (none left: the game fills it and draws again) */
    c->x[0] = ID_TAG << 56 | FD_ID;
    omega_say("this game draws one: Final Destination", from);
}

/* (bag, form, stages switched on) -> the stage drawn, the bag filled first: what the wrap above left in it */
/* signature: 16 words, sha256 a4cbeb38a63cae10 */
HLE_WRAP(71017a97a0) {
    u64 from = c->x[30];
    int omega = (u32)c->x[1] == FORM_OMEGA && omega_fd_on();
    f_71017a97a0_orig(c);
    if (omega && (c->x[0] & 0xffffffffffull) == FD_ID) omega_say("this game draws one: Final Destination", from);
}

/* (vector<u64> *out, sorted, kind, form) -> the allowed stages' ui_stage_ids */
/* signature: 16 words, sha256 3311b18e279b3118 */
HLE_WRAP(7103271490) {
    u64 out = c->x[0], from = c->x[30];
    f_7103271490_orig(c);
    if (list_fill && from == FILL_CALL) { list_keep(out); return; }
    if (omega_fill && from == FILL_CALL) {   /* (an Omega bag's list: whether Final Destination is on it) */
        u64 lb = ld64(out), le = ld64(out + 8);
        if (le > lb && (le - lb) % 8 == 0 && le - lb <= 8 * 4096)
            for (u64 a = lb; a < le; a += 8) omega_fd_allowed |= (ld64(a) & 0xffffffffffull) == FD_ID;
    }
}
