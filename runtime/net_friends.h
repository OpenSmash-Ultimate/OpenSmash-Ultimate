/* The OpenSmash account's friends in the game (net_friends.c): who is online and where, requests, invites to Battle
 * Arenas. The drawing is gpu_friends.c's. */
#pragma once
#include "net_friends_core.h"

enum { FRIENDS_OFF, FRIENDS_SIGNED_OUT, FRIENDS_WAITING, FRIENDS_ON, FRIENDS_UNREACHABLE };
void friends_start(void);                        /* once; nothing happens while they are off */
int friends_state(void);
int friends_get(Friends *out, unsigned *version);   /* a copy, when newer than *version (then set); 1: copied */
void friends_look(void);                         /* the list is being looked at: ask the server again now */
void friends_do(const char *what, const char *to, const char *arena);   /* "add" (to: a name), "accept", "decline", "remove", "block", "unblock", "invite" (with the arena), "answer-yes", "answer-no" (to: the invite) */
const char *friends_region(void);                /* this lobby's region id, "" when it is none of the project's */
enum { AT_ELSEWHERE, AT_MENU, AT_ARENA, AT_MATCH };
int friends_at(char id[8]);                      /* AT_..., and the arena's ID, as last told to the server */
