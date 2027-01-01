/* The game changed for one with other mods while it runs (hle_swap.c). Windows; elsewhere nothing waits and none begins. */
#pragma once
#include <stddef.h>
int swap_waiting(void);                    /* this game is the one getting ready behind another: no window, sound, pads, network or save yet */
void swap_wait_turn(void);                 /* (a thread of such a game) returns once the other one is gone; at once in any other */
void swap_child_start(void);               /* (host.c, first of all) */
void swap_save_turn(void);                 /* (hle_fs.c) such a game's save is read once the player is in the menus: it waits here till then */
int swap_holds(void);                      /* (hle_hid.c) the played game's pads rest: the next one is on in seconds */
void swap_here(void);                     /* (hle_menu_walk.c) this one is where it goes on from */
void swap_failed(const char *why);
/* back: "menu" the main menu, "host" a room of its own, "join" the room of another. 1: one gets ready, and takes over by itself;
 * 0: not on this PC now (memory), and the caller starts the game again instead. Any thread. */
int swap_begin(const char *back);
int swap_session(const char *back);        /* the same for a session copy (hle_mod_share.c): never into this game, and never given up for a restart but for memory */
int swap_at_save(void);                    /* the game that waits has its mods in, and stands before the save */
void mod_share_carry(int on);              /* (hle_mod_share.c) the session copies go along to the game started next */
void mod_share_carry_failed(void);
int mod_share_session_on(void);            /* (hle_mod_share.c) those are still to go into this game */
int mod_share_session_making(void);
void swap_name(const char *what, float from);   /* what the next swap_begin's progress is called, and how much of it is done by then (0..1) */
int swap_can(void);                        /* whether swap_begin would */
int swap_may_go(void);                     /* the player is where mods can go on: in no match, on a screen nothing is lost from */
/* Mods put in the game that is open, without a second one (hle_open_add.c; hle_swap.c asks it first). names: their folders, a line
 * each. 1: they are in; 0: they need a game started with them, and nothing was changed that matters to it. */
int open_add_can(void);
int open_add_ready(void);
int open_add_now(void);                    /* they go in this very moment: the buttons rest */
int swap_borrow(const char *name);
int open_add_try(const char *names, void (*progress)(float part, const char *detail));
int select_again(void);                    /* (hle_select_again.c; not the game's thread) the fighter select screen, if it is up, opens anew: 1, it did */
const char *mods_root(void);               /* (hle_mod_switch.c) the port's folder */
int mods_tools_ready(void);
int mods_run_script(const char *script, const char *args, unsigned wait_ms, void (*tick)(unsigned ms));
int mods_apply_now(void);
int mods_new(char *names, size_t size);
void mods_are_in(int n);
int swap_on(void);                         /* one gets ready behind this game */
int swap_covered(void);                    /* this one took over and goes back to the room under the last picture of the one before: no sound yet */
void swap_watch_start(const char *root);   /* (hle_mod_switch.c) mods put in the folder while the game runs are offered */
