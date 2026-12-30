/* In-game Friends popup bridge (hle_friend_bridge.c):
 * While the game runs, the launcher's background Friends Bridge polls the account service
 * and writes incoming friend invites or join requests to build/cache/friend_request.txt.
 * Between matches (never interrupting a fight), we prompt the player with the native
 * Smash-styled menu_ask() box (same look as "A new mod is here!").
 *
 * - If the player is already hosting a private room and accepts a join request, the
 *   launcher shares their active room code with the requester (no restart needed).
 * - Otherwise, on Yes, the launcher marks the pairing accepted (requester as Host,
 *   this player as Guest) and writes build/cache/friend_go.txt; we then set
 *   SSBU_PRIVATE_PLAY / SSBU_PRIVATE_HOST_NAME and call settings_restart() so the
 *   game relaunches straight into Local Wireless and joins/waits for the host. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifndef _WIN32
void friend_bridge_start(const char *root) { (void)root; }
#else
#include <windows.h>
#include "gpu_menu.h"
#include "settings.h"
#include "swap.h"

int game_fight_on(void);

static char fb_root[1024];

typedef struct FriendReq {
    int id;
    int hosting;
    char kind[32];
    char from[96];
    char room[32];
} FriendReq;

static void trim_line(char *s) {
    size_t n = strlen(s);
    while (n && (s[n - 1] == '\r' || s[n - 1] == '\n' || s[n - 1] == ' ' || s[n - 1] == '\t')) s[--n] = 0;
}

static int read_req(const char *path, FriendReq *out) {
    memset(out, 0, sizeof *out);
    FILE *f = fopen(path, "rb");
    if (!f) return 0;
    char line[256];
    while (fgets(line, sizeof line, f)) {
        trim_line(line);
        char *eq = strchr(line, '=');
        if (!eq) continue;
        *eq++ = 0;
        if (!strcmp(line, "id")) out->id = atoi(eq);
        else if (!strcmp(line, "hosting")) out->hosting = atoi(eq);
        else if (!strcmp(line, "kind")) snprintf(out->kind, sizeof out->kind, "%s", eq);
        else if (!strcmp(line, "from")) snprintf(out->from, sizeof out->from, "%s", eq);
        else if (!strcmp(line, "room")) snprintf(out->room, sizeof out->room, "%s", eq);
    }
    fclose(f);
    return out->id > 0 && out->from[0] && out->room[0];
}

typedef struct FriendGo {
    int id;
    char role[16];
    char room[32];
    char host[96];
} FriendGo;

static int read_go(const char *path, FriendGo *out) {
    memset(out, 0, sizeof *out);
    FILE *f = fopen(path, "rb");
    if (!f) return 0;
    char line[256];
    while (fgets(line, sizeof line, f)) {
        trim_line(line);
        char *eq = strchr(line, '=');
        if (!eq) continue;
        *eq++ = 0;
        if (!strcmp(line, "id")) out->id = atoi(eq);
        else if (!strcmp(line, "role")) snprintf(out->role, sizeof out->role, "%s", eq);
        else if (!strcmp(line, "room")) snprintf(out->room, sizeof out->room, "%s", eq);
        else if (!strcmp(line, "host")) snprintf(out->host, sizeof out->host, "%s", eq);
    }
    fclose(f);
    return out->id > 0 && out->room[0];
}

static void write_answer(const char *path, int id, int yes) {
    char tmp[1200];
    snprintf(tmp, sizeof tmp, "%s.tmp", path);
    FILE *f = fopen(tmp, "wb");
    if (!f) return;
    fprintf(f, "id=%d\nanswer=%s\n", id, yes ? "yes" : "no");
    fclose(f);
    MoveFileExA(tmp, path, MOVEFILE_REPLACE_EXISTING);
}

static DWORD WINAPI friend_bridge_thread(void *unused) {
    (void)unused;
    swap_wait_turn();
    SetThreadDescription(GetCurrentThread(), L"friends: in-game request bridge");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);

    char req_path[1200], ans_path[1200], go_path[1200];
    snprintf(req_path, sizeof req_path, "%s/build/cache/friend_request.txt", fb_root);
    snprintf(ans_path, sizeof ans_path, "%s/build/cache/friend_answer.txt", fb_root);
    snprintf(go_path, sizeof go_path, "%s/build/cache/friend_go.txt", fb_root);

    int last_id = 0;
    for (;;) {
        Sleep(1000);
        FriendReq r;
        if (!read_req(req_path, &r) || r.id == last_id) continue;
        while (game_fight_on() || swap_on()) Sleep(500);
        /* Re-verify request was not cancelled/expired while waiting for match end. */
        if (!read_req(req_path, &r) || r.id == last_id) continue;
        last_id = r.id;

        int is_join = !strcmp(r.kind, "join_request");
        char q[220];
        const char *detail;
        if (is_join && r.hosting) {
            snprintf(q, sizeof q, "%.80s\nwants to join your room!", r.from);
            detail = "Let them into your current private room?";
        } else if (is_join) {
            snprintf(q, sizeof q, "%.80s\nwants to play!", r.from);
            detail = "Accept to join a private room with them? Your game will restart into it.";
        } else {
            snprintf(q, sizeof q, "%.80s\ninvited you to a room!", r.from);
            detail = "Accept and join their private room? Your game will restart into it.";
        }

        while (game_fight_on() || !menu_ask(q, detail)) Sleep(500);
        int ans;
        while ((ans = menu_ask_answer()) < 0) Sleep(100);
        write_answer(ans_path, r.id, ans > 0);
        fprintf(stderr, "[friends] in-game %s from %s: %s\n",
                is_join ? "join request" : "invite", r.from, ans > 0 ? "accepted" : "declined");
        fflush(stderr);

        if (ans <= 0) continue;
        if (r.hosting) {
            menu_say("Accepted! Your friend can now join your room.", 6000);
            continue;
        }

        menu_say("Pairing room...", 6000);
        FriendGo go;
        int ready = 0;
        for (int tries = 0; tries < 50; tries++) {
            Sleep(200);
            if (read_go(go_path, &go) && go.id == r.id) { ready = 1; break; }
        }
        if (!ready) {
            menu_say("Could not confirm the room with the server. Try again from the launcher.", 7000);
            continue;
        }
        DeleteFileA(go_path);
        char env_val[64];
        if (!strcmp(go.role, "host")) snprintf(env_val, sizeof env_val, "host:%s", go.room);
        else snprintf(env_val, sizeof env_val, "%s", go.room);
        SetEnvironmentVariableA("SSBU_PRIVATE_PLAY", env_val);
        if (go.host[0]) SetEnvironmentVariableA("SSBU_PRIVATE_HOST_NAME", go.host);
        else SetEnvironmentVariableA("SSBU_PRIVATE_HOST_NAME", r.from);
        while (game_fight_on()) Sleep(200);
        settings_restart();
        return 0;
    }
}

void friend_bridge_start(const char *root) {
    if (!root || !root[0] || fb_root[0]) return;
    snprintf(fb_root, sizeof fb_root, "%s", root);
    CloseHandle(CreateThread(NULL, 0, friend_bridge_thread, NULL, 0, NULL));
}
#endif
