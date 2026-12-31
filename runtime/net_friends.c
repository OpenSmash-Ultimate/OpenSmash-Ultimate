/* The OpenSmash account's friends in the game (net_friends.h): one thread that tells the friends server where this player
 * is and reads the list back, as often as the server asks for, and at once after something was asked of it, when the player
 * gets into or out of an arena or a match, or opens the list. The requests are docs/FRIENDS.md's.
 * The account's lobby ticket is the proof (X-OpenSmash-Ticket). SSBU_FRIENDS_URL=http(s)://host:port names the server;
 * without it, friends are off and nothing is sent. The ticket is a credential: it goes over https, or to this PC. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "net.h"
#include "net_friends.h"
#include "hle_arena.h"
#include "gpu_friends.h"
#include "gpu_menu.h"   /* (menu_text) */

#ifdef _WIN32
#include <winhttp.h>
#pragma comment(lib, "winhttp.lib")
#include "net_discord_core.h"   /* (discord_lobby_ticket) */

int game_fight_on(void);                 /* (hle_fight_test.c) */
int game_scene_now(char name[32]);       /* (gpu_news.c) */

#define SOONEST_MS 2000   /* (between two syncs, whatever happens here) */
#define ANSWER_MAX (256 * 1024)
#define JOBS 16

static SRWLOCK lock = SRWLOCK_INIT;
static Friends list;
static unsigned version;
static int state = FRIENDS_OFF, at;
static char at_id[8];
static volatile LONG looked;   /* (friends_look) */
static HANDLE wake;
static struct { char what[16], to[48], arena[8]; } jobs[JOBS];
static int njobs;
static wchar_t host[256];
static INTERNET_PORT port;
static int secure;

static int server(void) {
    const char *u = getenv("SSBU_FRIENDS_URL");
    char h[200];
    if (!u || !*u) return 0;
    if (!strncmp(u, "https://", 8)) { secure = 1; u += 8; }
    else if (!strncmp(u, "http://", 7)) u += 7;
    else return 0;
    snprintf(h, sizeof h, "%s", u);
    h[strcspn(h, "/")] = 0;
    char *colon = strrchr(h, ':');
    int p = colon ? atoi(colon + 1) : secure ? 443 : 80;
    if (colon) *colon = 0;
    if (!h[0] || p <= 0 || p > 65535) return 0;
    if (!secure && strcmp(h, "127.0.0.1") && strcmp(h, "localhost")) {
        fprintf(stderr, "[friends] SSBU_FRIENDS_URL: http only for this PC (the account's ticket is a credential)\n");
        return 0;
    }
    port = (INTERNET_PORT)p;
    return MultiByteToWideChar(CP_UTF8, 0, h, -1, host, 256) != 0;
}

/* POST body to path: the answer (malloc'd, its status in *status), or NULL when none came. */
static char *post(HINTERNET c, const char *path, const char *body, const char *ticket, DWORD *status) {
    wchar_t wpath[64], head[700];
    char h[640], *buf = NULL;
    snprintf(h, sizeof h, "Content-Type: application/json\r\nX-OpenSmash-Ticket: %s\r\n", ticket);
    if (!MultiByteToWideChar(CP_UTF8, 0, path, -1, wpath, 64) || !MultiByteToWideChar(CP_UTF8, 0, h, -1, head, 700)) return NULL;
    HINTERNET r = WinHttpOpenRequest(c, L"POST", wpath, NULL, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, secure ? WINHTTP_FLAG_SECURE : 0);
    DWORD n = (DWORD)strlen(body), sl = sizeof *status, never = WINHTTP_OPTION_REDIRECT_POLICY_NEVER;
    if (r) WinHttpSetOption(r, WINHTTP_OPTION_REDIRECT_POLICY, &never, sizeof never);   /* (the ticket goes to no other server) */
    *status = 0;
    if (r && WinHttpSendRequest(r, head, (DWORD)-1L, (void *)body, n, n, 0) && WinHttpReceiveResponse(r, NULL) &&
        WinHttpQueryHeaders(r, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, status, &sl, WINHTTP_NO_HEADER_INDEX) &&
        (buf = malloc(ANSWER_MAX + 1))) {
        size_t got = 0;
        while (got < ANSWER_MAX && WinHttpReadData(r, buf + got, (DWORD)(ANSWER_MAX - got), &n) && n) got += n;
        buf[got] = 0;
    }
    if (r) WinHttpCloseHandle(r);
    return buf;
}

const char *friends_region(void) {
    const char *relay = net_relay_address();
    int r = relay ? net_region_of_lobby(relay) : -1;
    return r >= 0 ? NET_REGIONS[r].id : "";
}

/* Where the player is, by the game's scene (this thread only). An arena lasts from its scene to the arenas' first screen or
 * the menus: its fighter select and its matches have scenes of their own. */
static int where_now(void) {
    static int in_arena;
    char name[32];
    if (game_scene_now(name)) {
        if (!strcmp(name, "OnlineMeleeRoomScene")) in_arena = 1;
        else if (!strcmp(name, "MainMenuScene") || !strcmp(name, "TitleScene") || !strcmp(name, "OnlineMeleeRoomTopScene")) in_arena = 0;
    }
    return game_fight_on() ? AT_MATCH : in_arena ? AT_ARENA : !strcmp(name, "MainMenuScene") ? AT_MENU : AT_ELSEWHERE;
}

static void set_state(int to) {
    AcquireSRWLockExclusive(&lock);
    if (state != to) { state = to; version++; }
    ReleaseSRWLockExclusive(&lock);
}
/* An answer: 1 the server is there and knows the player, 0 it is not, or does not. */
static int took(char *json, DWORD status, int asked, char *rev, size_t cap, int *next) {
    static Friends f;   /* (this thread's) */
    int what = status == 200 && json ? friends_parse(json, &f, next) : FRIENDS_NO_ANSWER;
    if (what == FRIENDS_LIST) {
        AcquireSRWLockExclusive(&lock);
        list = f;
        state = FRIENDS_ON;
        version++;
        ReleaseSRWLockExclusive(&lock);
        snprintf(rev, cap, "%s", f.rev);
        return 1;
    }
    if (what == FRIENDS_SAME && rev[0]) { set_state(FRIENDS_ON); return 1; }
    if (status == 401) { set_state(FRIENDS_SIGNED_OUT); rev[0] = 0; return 0; }
    if (asked && status >= 400 && status < 500 && status != 429 && json) {   /* (this request only: the list is as it was) */
        char line[200] = "";
        const char *e = strstr(json, "\"error\"");
        if (e && (e = strchr(e + 7, '"'))) { snprintf(line, sizeof line, "%s", e + 1); line[strcspn(line, "\"\\")] = 0; }
        friends_ui_say(line[0] ? line : menu_text("The friends server refused that"), 0);
        return 1;
    }
    rev[0] = 0;
    set_state(FRIENDS_UNREACHABLE);
    if (asked) friends_ui_say(menu_text("Can't reach the friends server"), 0);
    return 0;
}

static DWORD WINAPI friends_thread(void *unused) {
    (void)unused;
    HINTERNET s = NULL, c = NULL;
    static const char *const WHERE[] = {"busy", "menus", "arena", "match"};
    char rev[40] = "";
    int fails = 0, next = FRIENDS_NEXT, told = -1;   /* (told: where the server last heard this player is) */
    char told_id[ARENA_ID_LEN + 1] = "";
    unsigned dice = (unsigned)rt_now_ns() | 1;
    for (;;) {
        char ticket[400], body[400], region[80], path[40], q[100];
        char id[ARENA_ID_LEN + 1] = "";
        int w = where_now();
        if (w == AT_ARENA || w == AT_MATCH) arena_own_id(id);
        AcquireSRWLockExclusive(&lock);
        at = w;
        snprintf(at_id, sizeof at_id, "%s", id);
        int job = njobs > 0;
        char what[16] = "", to[48] = "", arena[8] = "";
        if (job) {
            memcpy(what, jobs[0].what, sizeof what); memcpy(to, jobs[0].to, sizeof to);
            memcpy(arena, jobs[0].arena, sizeof arena);
            memmove(jobs, jobs + 1, sizeof jobs[0] * (size_t)--njobs);
        }
        ReleaseSRWLockExclusive(&lock);
        if (!discord_lobby_ticket(ticket, sizeof ticket)) { set_state(FRIENDS_SIGNED_OUT); rev[0] = 0; fails = 0; next = FRIENDS_NEXT; }
        else {
            if (!s && (s = WinHttpOpen(L"OpenSmash", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0)))
                WinHttpSetTimeouts(s, 5000, 5000, 5000, 10000);
            if (s && !c) c = WinHttpConnect(s, host, port, 0);
            friends_quote(friends_region(), region, sizeof region);
            if (job) {
                friends_quote(to, q, sizeof q);
                snprintf(path, sizeof path, "/friends/%s", what);
                snprintf(body, sizeof body, "{\"to\":\"%s\",\"arena\":\"%s\",\"region\":\"%s\"}", q, arena, region);
            } else {
                friends_quote(rev, q, sizeof q);
                snprintf(path, sizeof path, "/friends/sync");
                snprintf(body, sizeof body, "{\"state\":\"%s\",\"arena\":\"%s\",\"region\":\"%s\",\"rev\":\"%s\"}", WHERE[w], id, region, q);
            }
            DWORD status = 0;
            char *json = c ? post(c, path, body, ticket, &status) : NULL;
            fails = took(json, status, job, rev, sizeof rev, &next) ? 0 : fails + 1;
            if (!job) { told = w; memcpy(told_id, id, sizeof id); }
            free(json);
        }
        dice = dice * 1664525u + 1013904223u;
        ULONGLONG start = GetTickCount64(), until = start + friends_wait(next, fails, dice >> 8);
        for (;;) {   /* (a change of place is looked for a few times a second) */
            AcquireSRWLockShared(&lock);
            int more = njobs > 0;
            ReleaseSRWLockShared(&lock);
            ULONGLONG now = GetTickCount64();
            if (more || now >= until) break;
            char id_now[ARENA_ID_LEN + 1] = "";
            int w_now = where_now();
            if (w_now == AT_ARENA || w_now == AT_MATCH) arena_own_id(id_now);
            int moved = w_now != told || strcmp(id_now, told_id);
            if (w_now != w || strcmp(id_now, id)) {   /* (the screen shows it at once, whatever the server does) */
                AcquireSRWLockExclusive(&lock);
                at = w_now;
                memcpy(at_id, id_now, sizeof id_now);
                ReleaseSRWLockExclusive(&lock);
            }
            if (now - start >= SOONEST_MS && ((moved && !fails) || InterlockedExchange(&looked, 0))) break;
            WaitForSingleObject(wake, 250);
        }
    }
}

void friends_start(void) {
    static volatile LONG started;
    if (InterlockedExchange(&started, 1)) return;
    if (!server() || !(wake = CreateEventW(NULL, FALSE, FALSE, NULL))) return;
    state = FRIENDS_WAITING;
    CreateThread(NULL, 0, friends_thread, NULL, 0, NULL);
}
int friends_state(void) { return state; }
int friends_get(Friends *out, unsigned *seen) {
    int newer = 0;
    AcquireSRWLockShared(&lock);
    if (version != *seen) { *out = list; *seen = version; newer = 1; }
    ReleaseSRWLockShared(&lock);
    return newer;
}
void friends_do(const char *what, const char *to, const char *arena) {
    AcquireSRWLockExclusive(&lock);
    if (njobs < JOBS) {
        snprintf(jobs[njobs].what, sizeof jobs[0].what, "%s", what);
        snprintf(jobs[njobs].to, sizeof jobs[0].to, "%s", to);
        snprintf(jobs[njobs].arena, sizeof jobs[0].arena, "%s", arena ? arena : "");
        njobs++;
    }
    ReleaseSRWLockExclusive(&lock);
    if (wake) SetEvent(wake);
}
void friends_look(void) { InterlockedExchange(&looked, 1); if (wake) SetEvent(wake); }
int friends_at(char id[8]) {
    AcquireSRWLockShared(&lock);
    int w = at;
    memcpy(id, at_id, 8);
    ReleaseSRWLockShared(&lock);
    return w;
}
#else
void friends_start(void) {}
int friends_state(void) { return FRIENDS_OFF; }
int friends_get(Friends *out, unsigned *seen) { (void)out; (void)seen; return 0; }
void friends_look(void) {}
void friends_do(const char *what, const char *to, const char *arena) { (void)what; (void)to; (void)arena; }
const char *friends_region(void) { return ""; }
int friends_at(char id[8]) { id[0] = 0; return AT_ELSEWHERE; }
#endif
