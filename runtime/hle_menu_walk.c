/* Back into the room by itself: after a shared mod came (hle_mod_share.c) the game starts again, and this presses the
 * buttons from the title to the Local Wireless room the player was in - a room of its own for the one who made it, the
 * first of the Rooms List for the others. (No HLE: named hle_ so every build's runtime file pattern takes it.)
 *
 * It goes by the game's own scene names (gpu_news.c game_scene), not by time: a plugin that opens another screen first
 * (Boot to Training) is backed out of, and so is a wrong one the walk itself came to, more slowly the next time. The friend
 * whose room closed because the one who made it starts again goes back in the same way (menu_walk_start). A button of the player's ends it, and so do three minutes. SSBU_SHARE_RETURN=join,
 * =host or =menu (the main menu and no further); its steps are in the log. Tests: SSBU_WALK_ON=<n>: in the room, n more A, 6 s apart (the room's maker: on to the fighters). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "net.h"
#include "swap.h"

#ifndef _WIN32   /* (no mod sharing there, so no way back to take) */
int menu_walk_on(void) { return 0; }
void menu_walk_clock(void) {}
void menu_walk_pad(u64 *buttons, i32 *lx, i32 *ly) { (void)buttons; (void)lx; (void)ly; }
#else

enum { A = 1 << 0, B = 1 << 1, PLUS = 1 << 10, LEFT = 1 << 12, UP = 1 << 13, RIGHT = 1 << 14, DOWN = 1 << 15, CORNER = 1 << 16,   /* (CORNER: the stick up and left) */
       NET_WAIT_MS = 25000 };
typedef struct Press { u32 key; u16 wait, hold; } Press;   /* (wait, then hold: ms) */

/* The main menu to Local Wireless, in its side list: the game's own menu, and the ones menu mods make (Peek's, HDR's: the
 * list opens past the right edge, on its first entry). The one a menu mod is on for first, then the other, in turns. */
static const Press OWN_MENU[] = {{DOWN, 2000, 130}, {DOWN, 250, 130}, {DOWN, 250, 130}, {RIGHT, 250, 130}, {RIGHT, 250, 130}, {RIGHT, 250, 130}, {RIGHT, 250, 130},
                                 {UP, 800, 130}, {UP, 250, 130}, {A, 400, 130}, {A, 1800, 130}, {0, 0, 0}};   /* (the second A: only if the first was lost) */
static const Press MOD_MENU[] = {{RIGHT, 2000, 130}, {RIGHT, 250, 130}, {RIGHT, 250, 130}, {RIGHT, 250, 130}, {RIGHT, 250, 130}, {DOWN, 800, 130}, {A, 400, 130}, {A, 1800, 130}, {0, 0, 0}};
static const Press TO_TOP[] = {{B, 200, 130}, {B, 1200, 130}, {B, 1200, 130}, {0, 0, 0}};
static const Press TITLE[] = {{A, 250, 130}, {0, 0, 0}};
/* (the hand to the arrow in the corner: a plugin may give B another meaning) */
static const Press BACK_OUT[] = {{A, 900, 130}, {CORNER, 1400, 2600}, {A, 150, 130}, {0, 900, 0}};
static const Press MAKE_ROOM[] = {{A, 1500, 130}, {A, 1500, 130}, {0, 0, 0}};
static const Press JOIN_ROOM[] = {{DOWN, 600, 130}, {A, 250, 130}, {0, 0, 0}};   /* (its list: Create a Room, then the rooms) */
static const Press JOIN_AGAIN[] = {{B, 500, 130}, {DOWN, 1500, 130}, {A, 250, 130}, {0, 0, 0}};   /* (the way down was lost: the friend's own Create a Room is open. Else B leaves the list, and it goes in anew) */
/* The same presses at the same moments are lost the same way each time (a slow PC, the list drawn anew at each scan): the
 * next tries go slower, then the other way round the list. */
static const Press JOIN_SLOWLY[] = {{B, 500, 130}, {DOWN, 2300, 230}, {A, 900, 130}, {0, 0, 0}};
static const Press JOIN_ROUND[] = {{B, 500, 130}, {UP, 1900, 180}, {A, 500, 130}, {0, 0, 0}};
static const Press WALK_ON[] = {{A, 6000, 130}, {0, 0, 0}};
static const Press ONE_BACK[] = {{B, 900, 130}, {0, 0, 0}};
static const Press LEAVE[] = {{B, 2500, 130}, {0, 0, 0}};   /* (that message on the Rooms List, then the list itself) */
static const Press CLOSE_IT[] = {{A, 2500, 130}, {0, 0, 0}};   /* (a message: the connection was lost) */

static volatile LONG state = -1;   /* -1: not looked yet, 0: off, 1: walking */
static int host, to_menu, again;   /* (again: this game goes on, no start behind it) */
static volatile LONG fresh = 1;    /* a walk begins */
static volatile LONG clock_again;
void menu_walk_clock(void) { InterlockedExchange(&clock_again, 1); }   /* (hle_swap.c: the time it waited behind a match is not the walk's) */

int menu_walk_on(void) {
    if (state < 0) {
        const char *e = getenv("SSBU_SHARE_RETURN");
        host = e && !strcmp(e, "host");
        to_menu = e && !strcmp(e, "menu");   /* (hle_swap.c: no further than the main menu) */
        int on = e && (host || to_menu || !strcmp(e, "join"));
        if (InterlockedCompareExchange(&state, on, -1) == -1 && on) SetEnvironmentVariableA("SSBU_SHARE_RETURN", NULL);   /* (this start's alone) */
    }
    return state == 1;
}
static void end(const char *why) {
    if (InterlockedExchange(&state, 0) == 1) { fprintf(stderr, "[walk] %s\n", why); fflush(stderr); swap_failed(why); }
}

/* The way back into the room of another player, from wherever this game is now. */
void menu_walk_start(void) {
    if (menu_walk_on()) return;
    host = 0; again = 1;
    InterlockedExchange(&fresh, 1);
    InterlockedExchange(&state, 1);
}

/* Whether a turned-on mod changes the main menu's layout. */
static int menu_mod(void) {
    char path[1200], line[600];
    snprintf(path, sizeof path, "%s/../skyline/mods.txt", rt_data_dir);
    FILE *f = fopen(path, "r");
    int found = 0;
    while (f && !found && fgets(line, sizeof line, f)) {
        line[strcspn(line, "\r\n")] = 0;
        snprintf(path, sizeof path, "%s/../../mods/%s/ui/layout/menu/main_menu", rt_data_dir, line);
        found = *line && GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES;
    }
    if (f) fclose(f);
    return found;
}

void game_scene(char name[32]);
int ldn_scans_found(void);   /* (hle_net.c) */
int ldn_role(void);
void menu_walk_pad(u64 *buttons, i32 *lx, i32 *ly) {
    static SRWLOCK lock = SRWLOCK_INIT;
    static char scene[32];
    static const Press *step, *list, *next;
    static u64 since, looked, began;
    static int menus, seen, titled, held, slow;
    static u64 at_menu;
    u64 t = GetTickCount64();
    if (*buttons & 0xFFFF) { end("the player took over"); return; }
    AcquireSRWLockExclusive(&lock);
    if (InterlockedExchange(&fresh, 0)) { began = t; looked = since = 0; menus = 0; seen = ldn_scans_found(); step = list = next = NULL; strcpy(scene, "?"); }
    if (InterlockedExchange(&clock_again, 0)) began = t;
    if (t - looked >= 50) {
        char now[32];
        looked = t;
        game_scene(now);
        if (strcmp(now, scene)) {
            snprintf(scene, sizeof scene, "%s", now);
            fprintf(stderr, "[walk] %.1f s: \"%s\"\n", (double)(t - began) / 1000, scene);
            fflush(stderr);
            int known = !*scene || !strncmp(scene, "System", 6) || !strcmp(scene, "LocalTopScene");
            list = !strcmp(scene, "MainMenuScene") ? (menu_mod() ? MOD_MENU : OWN_MENU) : !strcmp(scene, "TitleScene") ? TITLE
                 : !strcmp(scene, "CharaSelectScene") && !menus ? BACK_OUT
                 : !strcmp(scene, "StageSelectScene") && !menus ? ONE_BACK
                 : again && !menus && !strcmp(scene, "LocalTopScene") ? LEAVE   /* (in anew by the main menu: no message on top, the list's cursor at its start) */
                 : known ? NULL : menus ? ONE_BACK : again ? CLOSE_IT : NULL;
            if (list == OWN_MENU || list == MOD_MENU) {
                if (menus++) next = menus & 1 ? list == OWN_MENU ? MOD_MENU : OWN_MENU : list;   /* (once more: the same way, then the other) */
                if (menus > 1) { if (titled) list = next; else list = TO_TOP; }   /* (from a wrong screen the list may be open still. B goes on to the title there) */
            }
            if (*scene) titled = !strcmp(scene, "TitleScene");
            step = list;
            since = t;
        }
    }
    if (to_menu && !strcmp(scene, "MainMenuScene") && t - since > 1500 && !mod_share_session_on()) { swap_here(); end("at the main menu"); step = NULL; }
    if ((swap_waiting() || mod_share_session_on()) && !to_menu && !strcmp(scene, "MainMenuScene")) {   /* (as far as it gets behind the other game: Local Wireless closes without the network) */
        if (!held) { held = 1; at_menu = t; }
        if (t - at_menu > 1500) swap_here();
        ReleaseSRWLockExclusive(&lock);
        return;
    }
    /* A game that takes over from another is in the lobby only once that one has closed, a second or more after its turn came.
     * Local Wireless entered before that is the game's "no network" error (2124-0300). */
    static u64 net_wait;
    if (!to_menu && !strcmp(scene, "MainMenuScene") && net_configured() && !net_local_ip()) {
        if (!net_wait) net_wait = t;
        if (t - net_wait < NET_WAIT_MS) { since = t; ReleaseSRWLockExclusive(&lock); return; }
    } else if (net_wait) {
        fprintf(stderr, "[walk] in the lobby after %llu ms\n", (unsigned long long)(t - net_wait));
        net_wait = 0;
    }
    if (held) { held = 0; slow = 2; began = since = t; menus = 1; seen = ldn_scans_found(); step = list = menu_mod() ? MOD_MENU : OWN_MENU; }   /* (its turn. The window, the sound and the prepared shaders come in these seconds: slower presses, none lost) */
    if (step && !step->key && t - since > (list == TO_TOP ? 600 : 5000)) {   /* (still the main menu: the other way) */
        if (list == OWN_MENU || list == MOD_MENU) { next = list == OWN_MENU ? MOD_MENU : OWN_MENU; step = list = TO_TOP; since = t; }
        else if (list == TO_TOP) { step = list = next; since = t; }
    }
    if (ldn_scans_found() < seen) seen = 0;
    static int on = -1;
    if (on < 0) on = getenv("SSBU_WALK_ON") ? atoi(getenv("SSBU_WALK_ON")) : 0;
    if (ldn_role() && on > 0) {
        if (!strcmp(scene, "LocalTopScene")) step = list = NULL;   /* (the friend, until the maker says yes) */
        else if (list != WALK_ON) { step = list = WALK_ON; since = t; }
        else if (!step->key) { on--; step = list; }
    }
    else if (ldn_role()) { end("in the room"); step = NULL; }   /* (the one who made it: at its stages or fighters by now) */
    else if (!strcmp(scene, "LocalTopScene") && list != LEAVE) {
        if (!step && (host || ldn_scans_found() - seen >= 3)) {   /* (the friend's room is on the list) */
            step = list = host ? MAKE_ROOM : list == JOIN_ROOM || list == JOIN_ROUND ? JOIN_AGAIN
                 : list == JOIN_AGAIN ? JOIN_SLOWLY : list == JOIN_SLOWLY ? JOIN_ROUND : JOIN_ROOM;
            since = t;
        } else if (step && !step->key && t - since > 8000) step = NULL;   /* (it did not take: once more) */
    }
    if (step && step->key) {
        u64 at = t - since, wait = (u64)step->wait * (menus > 4 ? 4 : menus > slow ? menus : slow ? slow : 1);   /* (a press was lost: a game that stutters) */
        if (at >= wait && at < wait + step->hold) {
            *buttons |= step->key & 0xFFFF;
            if (step->key & CORNER) { *lx = -32767; *ly = 32767; }
        }
        else if (at >= wait + step->hold) {
            fprintf(stderr, "[walk] %.1f s: pressed %#x\n", (double)(t - began) / 1000, step->key);
            since = t;
            step++;
            if (!step->key && (list == TITLE || list == BACK_OUT || list == ONE_BACK || list == CLOSE_IT || list == LEAVE)) step = list;   /* (until the scene changes) */
        }
    }
    ReleaseSRWLockExclusive(&lock);
    if (t - began > 180000) end("it takes too long: the player's turn");
}
#endif
