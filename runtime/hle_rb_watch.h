/* Delayed spectating in the game: the streams of hle_rb_spec.h carried over the room's network, on a thread of their own, so a
 * match's tail still goes out while the players see their results. hle_rb_core.c says what is played, hle_rb_relay.c hands over
 * what comes. SSBU_RB_SPEC=0: off, and
 * a room with others in it is then left to the game's own netcode as before. */
#ifndef HLE_RB_WATCH_H
#define HLE_RB_WATCH_H
#include "hle_rb_spec.h"
int rbw_on(void);
int rbw_sink(unsigned src, const void *data, unsigned len);      /* (the network's thread) 1: one of these messages, taken */
/* every game: "this game can stay out of your match or watch it late" (with HERE, in the menus) */
void rbw_can_send(unsigned ip);
int rbw_can_said(unsigned ip, double within_ms);
void rbw_name_send(unsigned ip);
void rbw_off_here(void);                                         /* (rollback's start) it is off in this game */
void rbw_off_tick(void);                                         /* (the game's thread) then rbw_say_off, once */
void rbw_say_off(void);                                          /* rollback is off here: the others are told, for their arena's note */
int rbw_off_said(unsigned ip, double within_ms);
int rbw_name_of(unsigned ip, char out[33]);                      /* 1: it has said its player's name */
/* player 1's game */
void rbw_host_open(unsigned key);                                /* this match is agreed: watchers that ask for it are answered */
void rbw_host_blob(int slot, const void *buf, int len);          /* what a watcher needs to set it up: 0 HELLO, 1-6 RULES, 7-8 CHOICE */
void rbw_host_close(void);
void rbw_host_fight(unsigned match, int players);
void rbw_host_put(unsigned frame, const RbnPad *pads);
unsigned rbw_host_have(void);
void rbw_host_check(unsigned frame, unsigned hash);
void rbw_host_end(unsigned frame);
/* a watcher's game */
void rbw_ask(unsigned ip, unsigned key);
void rbw_watch_begin(unsigned ip, unsigned match, int players);
int rbw_watch_can(unsigned frame);                               /* 1: it may run */
int rbw_watch_get(int p, unsigned frame, RbnPad *out);
unsigned rbw_watch_have(void);
unsigned rbw_watch_hold(void);                                   /* the frames it keeps in hand */
int rbw_watch_check(unsigned frame, unsigned *hash);
void rbw_watch_ready(void);
double rbw_watch_quiet_ms(void);                                 /* since the stream was last heard; 0 once all of it is here */
int rbw_watch_past(unsigned frame, unsigned by);                 /* 1: more than `by` frames past the players' last one */
void rbw_watch_end(void);
void rbw_report(void);
#endif
