/* The friends list's data, without the game or the network (net_friends_core.c): what the friends server's answer means. */
#pragma once

#define FRIENDS_MAX 100
#define FRIENDS_NEXT 30                   /* seconds between two syncs when the server names no other number */
#define FRIENDS_INVITES 8
enum { FRIEND_OFFLINE, FRIEND_LAUNCHER, FRIEND_BUSY, FRIEND_MENUS, FRIEND_ARENA, FRIEND_MATCH };
typedef struct Friend { char id[40], name[40], arena[8], region[16]; int state; } Friend;
typedef struct FriendInvite { char id[40], from[40], name[40], arena[8], region[16]; int left; } FriendInvite;   /* (left: seconds) */
typedef struct Friends {
    char me[40], rev[40];                 /* (rev: the server's mark for this list, sent back with the next sync) */
    int nfriends, nrequests, nblocked, nsent;
    Friend friends[FRIENDS_MAX], requests[FRIENDS_MAX], blocked[FRIENDS_MAX], sent[FRIENDS_MAX];
    int ninvites;
    FriendInvite invites[FRIENDS_INVITES];
    char note[160];                       /* what just happened to something this player sent ("Mossy declined"), or "" */
    int note_id;                          /* (another number: another note) */
} Friends;

/* The server's JSON (docs/FRIENDS.md): 1 a whole list, into out, friends online first, then by name; 2 "same", the list it
 * gave before still holds (out untouched); 0 no such answer (out untouched). *next (NULL: not wanted): seconds to the next
 * sync, FRIENDS_NEXT when it names none. */
enum { FRIENDS_NO_ANSWER, FRIENDS_LIST, FRIENDS_SAME };
int friends_parse(const char *json, Friends *out, int *next);
/* Milliseconds to the next sync: next's seconds, or after fails tries in a row without an answer twice as long each time,
 * up to 5 minutes. random (any number) spreads those, so that clients a server lost together do not return together. */
unsigned friends_wait(int next, int fails, unsigned random);
int friends_online(const Friends *f);
/* s as a JSON string's inside (quotes, backslashes and control characters escaped), cut to fit. */
void friends_quote(const char *s, char *out, int cap);
/* A player's name as the account has it, "Name#1234": 1 when s is one. */
int friends_name_ok(const char *s);
