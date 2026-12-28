/* Rollback netplay's links (hle_rb_core.c calls rbl_*): the direct UDP link, hle_rb_link.c, and the
 * link through the netplay relay, hle_rb_relay.c. While the relay's is open, hle_rb_link.c hands
 * every rbl_* call to it through rbl_relay (NULL: the UDP link), so a program with the UDP link
 * alone (tools/dev/rblinktest.c) needs nothing of the relay. */
#ifndef HLE_RB_LINK_H
#define HLE_RB_LINK_H

typedef struct RblOps {
    void (*close)(void);
    void (*players)(int n);
    void (*send_to)(int p, const void *buf, int len);
    void (*send)(const void *buf, int len);
    int (*recv)(void *buf, int cap);
    double (*last_arrival_ms)(void);
    int (*accept)(int p);
    int (*has_peer)(int p);
    int (*who)(void);
    void (*assign)(int p);
    void (*stats)(long long *s, long long *r, long long *e);
    long long (*dropped)(void);
} RblOps;
extern const RblOps *rbl_relay;   /* (hle_rb_link.c) */

/* hle_rb_relay.c. local: this game's player (0 the host), -1 a joiner the host numbers, RBL_AUTO from the
 * room's order; players: how many play. 1: open (rbl_* go through the relay from now on). */
#define RBL_AUTO (-2)
int rbl_open_relay(int local, int players);
int rbl_relay_number(void);    /* (RBL_AUTO) this game's number once the room has every player, else -1 */
/* RBL_ONLINE: the game's Online mode (SSBU_RB_NET=online). No number until a match is set up; then
 * rbl_relay_online gives this game's player and every player's virtual address (ips[local] unused),
 * the match's players being those the game server put together, and rbl_relay_online_end forgets
 * them once the match is over (the next one may have other players). */
#define RBL_ONLINE (-3)
int rbl_relay_online(int local, int players, const unsigned *ips);
void rbl_relay_online_end(void);
void rbl_relay_report(void);   /* (the fight's report) which way the messages went */
/* (RBL_ONLINE) A HERE message to a game this one plays with (a Pia peer, before any match set-up): "this game runs
 * rollback and is up", so a game whose set-up came first waits for this one's (hle_rb_core.c online_setup). Not queued
 * by the receiver; older builds drop it as an unknown message. rbl_relay_heard_ago: ms since that address last sent
 * anything on rollback's port (1e12: never). */
#define RBL_HERE_MSG 9
#define RBL_HERE_BYTES 6   /* (type | "HERE" | rollback's message version, RBN_VERSION) */
void rbl_relay_here(unsigned ip, int version);
double rbl_relay_heard_ago(unsigned ip);
/* the message version that address last named (its HERE, its HELLO) when it is another than this game's, 0 else: no
 * rollback with it, and the player is told which side has the older OpenSmash */
int rbl_relay_other_version(unsigned ip);
/* (RBL_ONLINE) What this game says of the match it sets up, to each address the other player may have (hle_rb_match.h): it
 * waits for rollback, or it leaves the match to the game's own netcode and why, so that the other game does not wait for
 * nothing. Not queued by the receiver. Builds before it (up to 0.6.4-rc.5) take any message they do not know for a sign that the
 * other game's rollback is coming, and hold their set-up up to 45 s: this game's "left", said for 45 s, kept them there 30 s
 * longer than the match's other side, and the match was lost as it began (2026-12-28, a player's log: 2 of 2 against version
 * 14). They get a HERE in its place, which they do not wait for when it names another version. rbl_relay_match_said: ms since that
 * address last said one (1e12: never), and what. */
#define RBL_MATCH_MSG 11
#define RBL_MATCH_SINCE 16   /* (the first RBN_VERSION that knows it) */
#define RBL_MATCH_BYTES 16   /* (type | "MTCH" | rollback's message version | state | reason | players | slot | key u32 | 0 0) */
enum { RBL_MATCH_WAITS, RBL_MATCH_LEFT };
typedef struct RblMatch { int state, reason, players, slot; unsigned key; } RblMatch;   /* (slot: the sender's, 0 player 1; key: rbm_key, 0 not known) */
void rbl_relay_match(unsigned ip, int version, const RblMatch *m);
double rbl_relay_match_said(unsigned ip, RblMatch *m);
/* (RBL_ONLINE) The ping overlay of a fight the game's own netcode plays: rollback's PADS acks are not there to time, so
 * this game sends an ECHO message ('Q', with its own clock) to the other game every 250 ms during the fight, and a game
 * of this build or later answers it at once ('R', the same clock back): the round trip is the answer's arrival less that
 * clock. Neither queued nor counted as heard (rbl_relay_heard_ago: the set-up's wait and the quit notice are as before);
 * an older build drops it as an unknown message, and gives no answer. rbl_relay_echo_ms: that game's ping as the
 * overlay shows it (net_ping.h net_ping_shown), -1 none yet or none for 3 s. */
#define RBL_ECHO_MSG 10
#define RBL_ECHO_BYTES 14   /* (type | "ECHO" | 'Q' asked or 'R' answered | the asker's clock, ms, a double's 8 bytes) */
void rbl_relay_echo(unsigned ip);
int rbl_relay_echo_ms(unsigned ip);
void rbl_relay_echo_counts(long long *asked, long long *answers, long long *answered);

#endif
