/* Netplay: the game's own Local Wireless mode, on a virtual LAN carried through a relay.
 *
 * Each player's game gets an address in 10.13.0.0/16 from the relay; local wireless
 * (runtime/hle_net.c emulates nn::ldn) and the game's sockets live in that network, and their
 * datagrams - broadcasts included - travel to the other players through the relay
 * (runtime/net_relay.c), or straight to them once the online lobby has introduced the players
 * of a room to each other and their games have punched through their routers. Clients only
 * send to the relay (and those players), so no player needs port forwarding. The relay is
 * either the online lobby (tools/ssbu_relay.py on a server: it lists every player's Local
 * Wireless rooms to the others and carries each room's traffic between its players only) or a
 * private room's relay inside the host player's game (its port opened with UPnP).
 *
 * Configured by the launchers (Play SSBU.bat, launchers\Host/Join SSBU Netplay.bat) through the environment:
 *   SSBU_NET_HOST=1         run the relay here and join it (port SSBU_NET_PORT, 39420)
 *   SSBU_NET_RELAY=addr     join the lobby or relay at addr[:port]; "lan": a private room on this network,
 *                           found by its host's beacon (no address or code to type; online_server.txt "lan")
 *   SSBU_NET_ROOM           the lobby code (a relay's room); smash, the default, is the public lobby
 *   SSBU_NET_NAME           player name
 *   SSBU_NET_DIRECT=0       no direct connections: all of a room's traffic through the lobby, and the
 *                           lobby gives this player's internet address to nobody
 *   SSBU_NET_ROOMS_RELAY=1  with the official lobby: Local Wireless rooms and Battle Arenas through its relay alone, nobody
 *                           is given this player's internet address (so does online_rooms_relay.txt, unless it says "off"; 0: straight)
 *   SSBU_NET_LOG=1          log every socket/network call (debugging)
 *   SSBU_NET_PROTOCOL=3     (being tried out) join the lobby in protocol version 3, which has a room browser
 *                           and matchmaking; a lobby or a private room's relay of version 2 says no, and the
 *                           game joins it in version 2 at once. 2, the default: version 2 only, as before.
 *                           Without it, online_protocol.txt says the same (3 or 2; the settings menu's Online
 *                           > Netplay version writes it), whatever names the lobby; hosting is version 2.
 * With neither set the game stays offline, as before. */
#pragma once
#include "recomp.h"
#include "net_backend.h"

#define NET_SUBNET      0x0A0D0000u   /* 10.13.0.0 */
#define NET_MASK        0xFFFF0000u
#define NET_GATEWAY     0x0A0D0001u   /* 10.13.0.1: the relay's own address */
#define NET_BROADCAST   0x0A0DFFFFu
#define NET_DEFAULT_PORT 39420
#define NET_PROTOCOL    2             /* a private room's relay speaks it, and a game falls back to it */
#define NET_PROTOCOL_V3 3             /* the online lobby's version 3 (tools/ssbu_relay.py): version 2 and more */
#define NET_PROTOCOL_DEFAULT NET_PROTOCOL   /* what a game asks for without SSBU_NET_PROTOCOL (3 once played with) */
/* (v0.5.0) the game's online level, "CV" after its JOIN's mod set: the official lobby tells games below its
 * minimum (tools/ssbu_relay.py --min-client-level) to update. Raise it when online play changes for every game.
 * 2 = 0.6.0 (the forced update): the official lobby turns away the builds before it with "update OpenSmash".
 * 3 = 0.6.4 (SIM_VERSION 2): the same again, once the lobbies run with --min-client-level 3; until then a player of 0.6.3
 * only meets others of 0.6.3 there, and nothing says why. */
#define NET_CLIENT_LEVEL 3
#define NET_LDN_PORT    65511         /* local wireless's own messages (hle_net.c): always through the relay */

int net_configured(void);            /* netplay asked for (host or join) */
int net_log(void);                   /* SSBU_NET_LOG */
u32 net_local_ip(void);              /* this player's virtual address (host order), 0 until the relay gives one */
/* The compatibility client exposes the room-assigned addresses to the game. */
static inline u32 net_broadcast_ip(void) { return net_backend ? 0xffffffffu : NET_BROADCAST; }
static inline u32 net_gateway_ip(void) { return net_backend ? (net_local_ip() & NET_MASK) | 1u : NET_GATEWAY; }
static inline int net_address_allowed(u32 ip) { return (ip & NET_MASK) == (net_backend ? net_local_ip() & NET_MASK : NET_SUBNET); }
const char *net_player_name(void);
/* The lobby or relay this game joins (host[:port]): SSBU_NET_RELAY's, else online_server.txt's
 * with --online; NULL when it hosts a private room or plays offline. */
const char *net_relay_address(void);
const char *net_lobby_code(void);    /* the lobby code it joins with ("smash": the public lobby) */
/* OpenSmash's official lobby (relay only, a signed-in player's ticket in every JOIN): always a DNS name, never an
 * address in numbers, so the server behind it can move. One port: UDP for play, TCP for the read-only pages
 * (/status.json, /leaderboard.json, /gsp/me: plain HTTP, the lobby has no TLS). The launchers' copy of the name:
 * OpenSmash.Core/OfficialLobby.cs, tools/weblauncher/launcher.py, tools/launcher.ps1 (tests/test_launcher_defaults.py
 * compares them). */
#define NET_OFFICIAL_LOBBY_HOST "eu.lobby.opensmashultimate.com"
#define NET_OFFICIAL_LOBBY_PORT 39421
#define NET_OFFICIAL_LOBBY NET_OFFICIAL_LOBBY_HOST ":39421"
/* The official lobbies, one a region (net_region.c): the same setup and the same accounts on each (one lobby ticket
 * works on all), but rooms and matchmaking are a lobby's own: players on another region are not listed. The first is
 * the fallback (no answer from any). The launchers' copy of the table: OpenSmash.Core/ServerRegion.cs,
 * tools/weblauncher/server_region.py, tools/launcher.ps1 (tests/test_launcher_defaults.py compares them).
 * Each row: the id config/server_region.txt says, the name shown, the lobby (a DNS name and its port). */
#define NET_REGION_TABLE {"eu", "EU", NET_OFFICIAL_LOBBY}, {"na-east", "NA East", "na.lobby.opensmashultimate.com:39421"}, \
                         {"sa", "South America", "sa.lobby.opensmashultimate.com:39421"}
#define NET_REGION_COUNT 3
typedef struct NetRegion { const char *id, *label, *lobby; } NetRegion;
extern const NetRegion NET_REGIONS[NET_REGION_COUNT];
/* config/server_region.txt (the settings menu's and the launcher's Online > Server region): "auto" (the default: the
 * region whose lobby answers soonest) or a region's id. */
#define NET_REGION_FILE "config/server_region.txt"
/* config/server_region_auto.txt: Auto's last pick, "<id> <ms> <unix time>" (the game and the launcher write it after
 * measuring, and start from it the next time without waiting). */
#define NET_REGION_AUTO_FILE "config/server_region_auto.txt"
int net_region_index(const char *id);          /* a region's row by its id (any case); -1: none ("auto" too) */
int net_region_of_lobby(const char *lobby);    /* the row whose lobby this is ("host:port", or the host alone); -1 */
int net_region_median(const int *ms, int n);   /* the median of the samples that are >= 0; -1: none */
/* The row with the lowest time (ms[i] < 0: no answer), the earlier of two the same; `kept` (Auto's last pick, -1
 * none) stays unless another answers NET_REGION_KEEP_MS sooner (two close regions: no hopping). -1: none answered. */
#define NET_REGION_KEEP_MS 10
int net_region_pick(const int *ms, int n, int kept);
int net_region_auto_parse(const char *line, int *ms);   /* NET_REGION_AUTO_FILE's line: the row (-1: not one), its ms */
/* Each region's lobby asked a few times at once (a JOIN no lobby lets in: the time to its answer), at most wait_ms
 * in all: ms[i] the median, -1 no answer. (tests) SSBU_REGION_TEST_PINGS="eu=30,na-east=-1": these times, nothing sent. */
void net_region_measure(int ms[NET_REGION_COUNT], int wait_ms);
/* What this start plays on, decided once: SSBU_OFFICIAL_LOBBY, else config/official_lobby.txt (the launcher writes a
 * release's) - an override: that server, no regions; else the region of config/server_region.txt; else (auto) the last
 * pick, measured again in the background for the next start, or with none the pick measured now (under a second);
 * no answer from any: the first region. */
const char *net_region_lobby(void);
int net_region_override(char *out, int cap);   /* the override's server (1: there is one); read, nothing decided */
void net_region_use(int region);               /* this start only: that region (a friend's Join from Discord) */
/* For the settings menu: the saved choice (-1 auto, else a row; `override` 1 when an override decides instead), and
 * Auto's pick (-1 not known yet: asked for in the background) with its time in ms (-1 not measured). */
int net_region_setting(int *override);
int net_region_auto(int *ms);
int net_region_save(int region);               /* -1 auto; written to NET_REGION_FILE (the next start plays there) */
/* The official lobby this game uses (net_region_lobby). */
const char *net_official_lobby(void);
/* online_server.txt's first word means the official lobby: "auto", a region's lobby, or an older public lobby's. */
int net_means_official_lobby(const char *host);
void net_mods_changed(void);         /* mods went into this game while it is open (hle_swap.c) */
long net_mods_change(void);          /* how often that was */
void net_part_key(char *out, size_t n);   /* who may meet whom: build, lobby code, sim version, mods (net_relay.c) */
int net_unreachable(void);           /* asked for, but the relay has not answered for a while: offline */
/* The launcher's Host / Join, and what its notices need (net_relay.c). */
int net_private_play(void);          /* 0 none, 1 Host, 2 Join (SSBU_PRIVATE_PLAY: host, or a room code) */
int net_peer_name(char *out, size_t cap);   /* first other player's name in the private room (1 if known) */
int net_share_code(char out[12]);    /* a hosted room's code: 0 none yet, 1 for the internet, 2 for this network only */
enum { NET_JOIN_TRYING, NET_JOIN_JOINED, NET_JOIN_UNREACHABLE, NET_JOIN_REFUSED };
int net_join_state(char *why, size_t n);
int net_too_old(char *why, size_t n);   /* not in, for this game is older than the lobby or the host takes: their words in why */
int net_sign_in_first(char *why, size_t n);   /* the lobby refused this game: its player is not signed in */
/* Rollback netplay on by default (kernel.c's kernel_rb_switch when SSBU_RB is not set): started with
 * --online, with a lobby or a private room to play in (SSBU_NET_HOST, SSBU_NET_RELAY, else
 * online_server.txt not "off"), and online_rollback.txt (the settings menu's Online > Rollback
 * netcode) not "off". Read from the files and variables alone, so it may be asked before main. */
int net_rollback_default(void);
/* (hle_online_delay.c) The game's own netcode's online input delay: the setting (-1 auto, else 0-25 frames,
 * config/online_delay.txt) and the game's own choice at the last match set-up (-1 none yet). */
int online_delay_setting(void);
int online_delay_last_auto(void);

/* LAN discovery: a game hosting a private room announces it on the local network (multicast
 * 239.255.13.13 and broadcast, UDP NET_LAN_PORT, every second; not while direct connections are off
 * or with SSBU_NET_LAN=0), and a game whose relay is "lan" joins the first one of its own build and
 * simulation version it hears (net_relay.c "LAN discovery"). net_lan says how this game stands:
 * rooms, the rooms on this network it can join; others, those of another version (both heard lately,
 * counted in LAN mode only). */
#define NET_LAN_PORT 39501
enum { NET_LAN_OFF, NET_LAN_LOOKING, NET_LAN_NONE, NET_LAN_FOUND, NET_LAN_ANNOUNCING, NET_LAN_QUIET };
int net_lan(int *rooms, int *others);

/* The online lobby: rooms are listed by the lobby, not found by their broadcasts. */
int net_lobby(void);                 /* joined to a lobby (not a private room's relay) */
void net_lobby_list(u32 seq);        /* ask for the rooms; they come back through ldn_listing, then ldn_list_end */
/* (hle_net.c) One room of the list asked for as seq (owner: its host's address), and the list's end. */
void ldn_listing(u32 seq, u32 owner, const u8 *info);
void ldn_list_end(u32 seq);

/* A datagram from one of this player's sockets to another player (or the room: NET_BROADCAST). */
void net_send(u32 src_ip, u16 src_port, u32 dst_ip, u16 dst_port, const void *data, u32 len);
/* (hle_net.c) A datagram for this player's sockets, from the relay, another player directly, or looped back. */
void vsock_deliver(u32 src_ip, u16 src_port, u32 dst_ip, u16 dst_port, const void *data, u32 len);
/* (hle_net.c) ms since the address ip last sent this player a datagram (vsock_deliver), 1e12: never */
double net_heard_ago(u32 ip);
/* (net_relay.c) ms since the relay last answered this game (its PONG), -1: not joined or another backend */
double net_link_heard_ms(void);
/* (hle_net.c) Whether this player is in a local wireless network now, the player at ip one of its
 * nodes: only then do that player's direct packets reach the game. */
int ldn_in_network(u32 ip);
int ldn_room_peers(u32 *out, int max);
int ldn_active(void);   /* (hle_net.c) this game is in Local Wireless: its room list, or a room */

/* ---- rollback netplay's messages (SSBU_RB_NET=relay, runtime/hle_rb_relay.c) -----------------
 * The rollback link's messages travel as datagrams between the virtual port NET_RB_PORT of two
 * players: straight to a player of this player's Local Wireless room while a direct path works,
 * else through the relay that has them both (a private room's relay, or the lobby, which carries
 * game datagrams within a Local Wireless room only). To a player of the same lobby code who is not
 * in this player's room, a lobby of version 3 with rollback (WELCOME flag 16) carries them as RB
 * messages. With no sink set, datagrams to NET_RB_PORT reach the game's sockets as before. */
#define NET_RB_PORT 7701
typedef void (*NetRbSink)(u32 src_ip, const void *data, u32 len);   /* (the client's thread) */
void net_rb_sink(NetRbSink sink);
void net_rb_send(u32 dst_ip, const void *data, u32 len);   /* dst 0: every player of the room (or the lobby code) */
/* This player's room, itself included, lowest address first: a private room's members, or this
 * player and the players of its Local Wireless room in the lobby. 0 until joined. */
int net_room_members(u32 *out, int max);
/* The players this game's sockets sent datagrams to lately (hle_net.c notes each one; the lobby's
 * own addresses left out): in the game's Online mode, the players of its match (Pia talks to them
 * straight). Most recent first, those of the last `within_ms` only. */
void net_note_peer(u32 ip);
int net_recent_peers(u32 *out, int max, u32 within_ms);
/* Mod sharing's messages (hle_mod_share.c), carried as the rollback's, on a port of their own. While a sink is set, and
 * the players know each other (a private room, LAN, a lobby code: not the public lobby), this game's mods no longer say who
 * it may meet: the room compares them itself, and offers the ones a player lacks. */
#define NET_SHARE_PORT 7703   /* (7702: an older feature's, thrown away in net_relay.c) */
void net_share_sink(NetRbSink sink);   /* (before the game goes online) */
int net_share_on(void);                /* this start's rooms take players with other mods */
int net_share_fast(u32 ip);            /* no server of others' carries what goes to this player (a private room's own relay, or a direct connection): no speed limit to keep to */
void net_share_send(u32 dst_ip, const void *data, u32 len);   /* dst 0: every player of the room */
u32 net_mod_folder_hash(const char *dir);   /* a mod's hash in the mod set: its files' names and sizes */
typedef struct NetRbCounts { long long out_data, out_lobby, in_direct, in_relayed, in_lobby; } NetRbCounts;
void net_rb_counts(NetRbCounts *out);
/* (0.6.4, rooms and Battle Arenas on the official lobby) how the game's datagrams to other players went since the last call:
 * 0 not known (hardly any), 1 straight, 2 through the relay, 3 some each way. */
int net_path_since(void);
/* How many times a direct path in use was lost: from then on rollback's messages take the relay's longer way. */
long net_rb_path_losses(void);
int net_rb_straight_now(void);   /* 1: some player's rollback messages go straight now */

/* One line about the connection for the overlay (empty when netplay is off). */
void net_status(char *out, size_t n);

/* The other players of this player's room, for the ping badge (gpu_overlay.c, after saad-script's
 * ssbu-online-deluxe idea): name, round trip in ms (-1 not known: relayed), relayed, and the quality
 * 0 good (green), 1 so-so (yellow), 2 poor (red). Returns how many (0 when not in a room). */
typedef struct NetPeerQ { char name[40]; int rtt_ms, relayed, quality; } NetPeerQ;
int net_peer_quality(NetPeerQ *out, int max);

/* ---- version 3: the room browser and matchmaking, for a menu page ---------------------------
 * A lobby of version 3 has them when its WELCOME says so; with a lobby of version 2 or a private
 * room's relay, both say NET_*_OFF. Nothing here blocks: the client thread asks the lobby and
 * reads its answers. */

/* The netplay version this game asks for first (SSBU_NET_PROTOCOL, else online_protocol.txt; 2 when
 * it hosts), and the one it speaks now: the lobby's answer once joined (2 after a REJECT of version
 * 2's), 0 before. */
int net_protocol_wanted(void);
int net_protocol_spoken(void);

/* The room browser: every room of this lobby code, whatever its game's build, simulation version
 * (sim_version.h) or mods, the rooms of this game's own key (those three) first; a room of another
 * key comes with why this game cannot join it (the game's own Rooms List, in Local Wireless, keeps
 * to the ones it can). net_rooms_ask asks the lobby again (answered within a moment); net_rooms_get
 * copies the last answer, at most max rooms (asking itself the first time), and says how it stands. */
enum { NET_ROOMS_OFF, NET_ROOMS_ASKING, NET_ROOMS_NO_ANSWER, NET_ROOMS_LISTED };
enum { NET_WHY_NONE, NET_WHY_BUILD, NET_WHY_SIM, NET_WHY_MODS };   /* the first of the three that differs */
typedef struct NetRoom {
    u32 host;                      /* its host's address (10.13.x.y) */
    char name[33], build[41];      /* its host's name; its game's build id */
    u32 sim;                       /* its game's simulation version */
    int players, most, open, mine; /* mine: this game's own room */
    int joinable;                  /* of this game's build, simulation version and mods: it can join */
    int nmods;
    char mods[256];                /* its mods' names, ", " between them ("" for none) */
    char why[256];                 /* not joinable: why, in one line or more */
    char details[640];             /* its game (build, OpenSmash, netplay version) and mods, each against this game's (mod_diff.h) */
    int why_kind;                  /* not joinable: NET_WHY_* (another build, simulation version or mods) */
} NetRoom;
void net_rooms_ask(void);
int net_rooms_get(NetRoom *out, int max, int *state);   /* the rooms copied; state: NET_ROOMS_* */
/* The game's Rooms List (24 rooms): net_rooms_pick puts that host's room first (0: none),
 * net_rooms_page shows the page-th 24 of the others. */
void net_rooms_pick(u32 host);
u32 net_rooms_picked(void);
void net_rooms_page(int page);
int net_rooms_page_get(void);

/* Matchmaking: the lobby pairs two players of the same build, simulation version, mods and lobby
 * code who search, and says which one hosts. The host makes the room (Local Wireless > Create
 * Room, or keeps its open one); the other finds it first in its Rooms List. net_match_find starts
 * a search (a new one in place of the last), net_match_cancel ends it or leaves the match (the
 * other player is told), net_match_get says how it stands. */
enum { NET_MATCH_IDLE, NET_MATCH_SEARCHING, NET_MATCH_MATCHED,   /* (the lobby's states, then how a search ended:) */
       NET_MATCH_TIMEOUT, NET_MATCH_LEFT, NET_MATCH_TOGETHER, NET_MATCH_EXPIRED,   /* no opponent in time, the other
                                    cancelled or left, both in one room, matched but not in one room in time */
       NET_MATCH_ASKING, NET_MATCH_OFF };   /* asked, no answer yet; not joined, or the lobby has no matchmaking */
enum { NET_MATCH_HOST = 1, NET_MATCH_JOIN = 2 };
typedef struct NetMatch {
    int state, role;               /* NET_MATCH_*; matched (and how it ended): NET_MATCH_HOST or NET_MATCH_JOIN */
    int room_open;                 /* matched: the host's room is open, and listed */
    u32 peer;                      /* matched: the other player's address, and its name */
    char peer_name[33];
    int waited_s;                  /* seconds searching, or since matched */
    int players, searching;        /* of this game's key and lobby code: players, and of them searching (-1: not known) */
    int code_players;              /* players of this lobby code, of every key (-1: not known) */
} NetMatch;
void net_match_find(void);
void net_match_cancel(void);
void net_match_get(NetMatch *out);
