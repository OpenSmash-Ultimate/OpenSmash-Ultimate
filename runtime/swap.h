/* The game changed for one with other mods while it runs (hle_swap.c). Windows; elsewhere nothing waits and none begins. */
#pragma once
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
void swap_name(const char *what, float from);   /* what the next swap_begin's progress is called, and how much of it is done by then (0..1) */
int swap_can(void);                        /* whether swap_begin would */
int swap_on(void);                         /* one gets ready behind this game */
void swap_watch_start(const char *root);   /* (hle_mod_switch.c) mods put in the folder while the game runs are offered */
