/* Automatic Private Room host/join & return-to-room via native scene transitions.
 *
 * Launcher Private Room (SSBU_PRIVATE_PLAY=host / host:<code> / <code>):
 *   - Skips TitleScene and jumps natively from MainMenuScene straight into LocalSequenceScene -> LocalTopScene
 *     using the game's own sidebar transition (0x71017f4bb0 + scene vtable+0x40 + 0x71025d2490), independent
 *     of menu layout mods or controller timing.
 *   - Host: transitions LocalTopScene natively into State 3 (Create a Room, Rules focused) and stops before
 *     confirming anything, so the player picks their rules and confirms OK when ready.
 *   - Guest: waits in LocalTopScene State 2 with a live status notice ("Waiting for <host> to create the room...")
 *     and as soon as a joinable room appears in the native room list, selects it and enters State 4 (Join Room),
 *     landing straight in Character Selection. Pressing B (or any button) cancels cleanly.
 *
 * Post-mod-restart return (SSBU_SHARE_RETURN=host|join|menu, or menu_walk_start() after host restarts):
 *   Uses the same native transitions; host confirms OK to reopen its room, and SSBU_WALK_ON=<n> remains
 *   available for automated tests. SSBU_PRIVATE_AUTO=0 disables automatic launch on SSBU_PRIVATE_PLAY. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "frame_hooks.h"
#include "gpu_menu.h"
#include "host.h"
#include "net.h"
#include "swap.h"

#ifndef _WIN32
int menu_walk_on(void) { return 0; }
void menu_walk_clock(void) {}
void menu_walk_pad(u64 *buttons, i32 *lx, i32 *ly) { (void)buttons; (void)lx; (void)ly; }
#else

#define MAIN              0x7100000000ull
#define LAYERS            (MAIN + 0x523cd78ull)
#define SCENE_CTX_TAG     (MAIN + 0x523cd18ull)
#define MAKE_SCENE_MSG    (MAIN + 0x17f4bb0ull)
#define AFTER_SCENE_MSG   (MAIN + 0x25d2490ull)
#define LOCAL_UI_VT       (MAIN + 0x50ac320ull)
#define LOCAL_INNER_VT    (MAIN + 0x50ac358ull)
#define LOCAL_INNER_UPD   (MAIN + 0x1bd3100ull)
#define ROOM_ENTRY_SIZE   0x320ull

static u64 r64(u64 a) { return *P(u64, a); }
static u32 r32(u64 a) { return *P(u32, a); }
static void w64(u64 a, u64 v) { *PW(u64, a) = v; }
static void w32(u64 a, u32 v) { *PW(u32, a) = v; }

enum { A = 1 << 0, B = 1 << 1, PLUS = 1 << 10, CORNER = 1 << 16 };
typedef struct Press { u32 key; u16 wait, hold; } Press;

static const Press TITLE[]    = {{A | PLUS, 200, 220}, {0, 0, 0}};
static const Press BACK_OUT[] = {{A, 900, 130}, {CORNER, 1400, 2600}, {A, 150, 130}, {0, 900, 0}};
static const Press ONE_BACK[] = {{B, 900, 130}, {0, 0, 0}};
static const Press LEAVE[]    = {{B, 1800, 130}, {0, 0, 0}};
static const Press CLOSE_IT[] = {{A, 1800, 130}, {0, 0, 0}};
static const Press OK_ROOM[]  = {{A, 600, 130}, {0, 0, 0}};
static const Press WALK_ON[]  = {{A, 1700, 150}, {0, 0, 0}};

static volatile LONG state = -1;     /* -1: uninitialized, 0: off, 1: active */
static int host, to_menu, again, private_launch;
static volatile LONG fresh = 1;
static volatile LONG clock_again;
static volatile LONG local_state;    /* LocalTopSceneInner state observed by game thread */
static volatile LONG waiting_host;   /* 1 while guest is waiting in LocalTopScene for host */
static volatile LONG in_local_once;  /* 1 once LocalTopScene was entered cleanly */

void menu_walk_clock(void) { InterlockedExchange(&clock_again, 1); }

static int walk_on_count(void) {
    static int on = -1;
    if (on < 0) on = getenv("SSBU_WALK_ON") ? atoi(getenv("SSBU_WALK_ON")) : 0;
    return on;
}

int menu_walk_on(void) {
    if (state < 0) {
        const char *e = getenv("SSBU_SHARE_RETURN");
        const char *auto_env = getenv("SSBU_PRIVATE_AUTO");
        int ret_host = e && !strcmp(e, "host");
        int ret_join = e && !strcmp(e, "join");
        int ret_menu = e && !strcmp(e, "menu");
        int on = 0;
        if (ret_host || ret_join || ret_menu) {
            host = ret_host;
            to_menu = ret_menu;
            private_launch = 0;
            on = 1;
        } else if (!(auto_env && *auto_env == '0')) {
            int pp = net_private_play();
            if (pp == 1 || pp == 2) {
                host = (pp == 1);
                to_menu = 0;
                private_launch = 1;
                on = 1;
            }
        }
        if (InterlockedCompareExchange(&state, on, -1) == -1 && on) {
            if (ret_host || ret_join || ret_menu) SetEnvironmentVariableA("SSBU_SHARE_RETURN", NULL);
            fprintf(stderr, "[walk] auto-launch active: %s (%s)\n",
                    to_menu ? "menu" : host ? "host" : "join",
                    private_launch ? "private room" : "share return");
            fflush(stderr);
        }
    }
    return state == 1;
}

static void end(const char *why) {
    if (InterlockedExchange(&state, 0) == 1) {
        InterlockedExchange(&waiting_host, 0);
        fprintf(stderr, "[walk] %s\n", why);
        fflush(stderr);
        if (!private_launch) swap_failed(why);
    }
}

void menu_walk_start(void) {
    if (menu_walk_on()) return;
    host = 0; to_menu = 0; again = 1; private_launch = 0;
    InterlockedExchange(&in_local_once, 0);
    InterlockedExchange(&fresh, 1);
    InterlockedExchange(&state, 1);
}

static void fill_named(u64 dst, const char *s) {
    u32 len = (u32)strlen(s);
    if (len > 63) len = 63;
    u32 h = 0x811c9dc5u;
    for (u32 i = 0; i < len; i++) h = h * 0x89u ^ (u8)s[i];
    w32(dst, h);
    w32(dst + 4, len);
    memcpy(G2W(dst + 8, len + 1), s, len);
    *PW(u8, dst + 8 + len) = 0;
}

/* Exact native transition from MainMenuScene -> LocalSequenceScene / LocalTopScene (main 0x32ed6f8). */
static int enter_local_wireless(Cpu *c) {
    Cpu was = *c;
    u64 sp = (c->sp - 0x220) & ~0xfull;
    c->sp = sp;
    u64 msg = sp;
    u64 s1  = sp + 0x100;
    u64 s2  = sp + 0x150;
    u64 ctx = sp + 0x1a0;
    memset(G2W(msg, 0x100), 0, 0x100);
    fill_named(s1, "LocalSequenceScene");
    fill_named(s2, "LocalTopScene");
    c->x[0] = msg; c->x[1] = s1; c->x[2] = s2; c->x[3] = 1;
    rt_call(c, MAKE_SCENE_MSG);
    int sent = 0;
    u64 node = r64(LAYERS + 8);
    int guard = 0;
    while (node && node != LAYERS && ++guard < 32) {
        u64 layer = node - 8;
        u64 scene = r64(layer + 0x38);
        if (scene && !*P(u8, layer + 0x8c)) {
            w64(ctx, SCENE_CTX_TAG);
            w64(ctx + 8, layer);
            u64 vt = r64(scene);
            u64 fn = vt ? r64(vt + 0x40) : 0;
            if (fn) {
                c->x[0] = scene; c->x[1] = ctx; c->x[2] = msg;
                rt_call(c, fn);
                sent = 1;
            }
        }
        node = r64(node + 8);
    }
    if (sent) {
        c->x[0] = 1;
        rt_call(c, AFTER_SCENE_MSG);
    }
    *c = was;
    return sent;
}

static u64 orig_local_upd;

int ldn_role(void);
void game_scene(char name[32]);

static void local_inner_step(u64 inner) {
    static u64 host_state3_at, last_join_at, last_notice_at;
    static int host_opened, refused_once;
    if (!menu_walk_on()) return;
    if (again && !in_local_once) return;   /* leave stale error-dialog LocalTopScene first */
    InterlockedExchange(&in_local_once, 1);
    u64 t = GetTickCount64();
    u32 st = r32(inner + 0x128), stk = r32(inner + 0x124);
    InterlockedExchange(&local_state, (LONG)st);
    if (stk >= 19) return;

    if (host) {
        if (st == 2 && !host_opened) {
            int focus = (private_launch && walk_on_count() <= 0) ? 1 : 2;   /* 1: Rules, 2: OK */
            w32(inner + 0x160, (u32)focus);
            w32(inner + 0xd8 + 4ull * stk, 3);
            host_opened = 1;
            host_state3_at = t;
            fprintf(stderr, "[walk] native transition: LocalTopScene -> Create a Room (focus %s)\n",
                    focus == 1 ? "Rules" : "OK");
            fflush(stderr);
        } else if (st == 3 && private_launch && walk_on_count() <= 0) {
            end("at Create a Room (rules selection)");
        } else if (host_opened && st == 2 && t - host_state3_at > 1500) {
            host_opened = 0;
        }
        return;
    }

    /* Guest flow */
    if (ldn_role()) {
        InterlockedExchange(&waiting_host, 0);
        if (walk_on_count() <= 0) end("joined host's room");
        return;
    }
    if (st != 2) return;

    char why[300] = "";
    int js = net_join_state(why, sizeof why);
    if (js == NET_JOIN_REFUSED) {
        if (!refused_once) {
            refused_once = 1;
            char msg[420];
            snprintf(msg, sizeof msg, "Could not join private room: %s", why[0] ? why : "refused");
            menu_say(msg, 10000);
        }
        end("private room connection refused");
        return;
    }
    refused_once = 0;

    u64 begin = r64(inner + 0x198), end_p = r64(inner + 0x1a0);
    unsigned count = (end_p >= begin && (end_p - begin) % ROOM_ENTRY_SIZE == 0 && (end_p - begin) / ROOM_ENTRY_SIZE <= 64)
                     ? (unsigned)((end_p - begin) / ROOM_ENTRY_SIZE) : 0;

    int best = -1;
    unsigned best_cur = 0, best_max = 0;
    for (unsigned i = 0; i < count; i++) {
        u64 entry = begin + (u64)i * ROOM_ENTRY_SIZE;
        unsigned cur_p = *P(u8, entry + 4) & 0x3fu;
        unsigned max_p = *P(u8, entry + 5) & 0x3fu;
        if (max_p > 0 && cur_p < max_p) { best = (int)i; best_cur = cur_p; best_max = max_p; break; }
    }

    if (best >= 0) {
        InterlockedExchange(&waiting_host, 0);
        if (!last_join_at || t - last_join_at >= 2500) {
            last_join_at = t;
            w32(inner + 0x1b8, (u32)(best + 1));
            w32(inner + 0xd8 + 4ull * stk, 4);   /* State 4: SelectRoom -> exit code 7 -> join */
            menu_say("Joining room...", 3000);
            fprintf(stderr, "[walk] native join: room #%d (%u/%u players)\n", best + 1, best_cur, best_max);
            fflush(stderr);
        }
        return;
    }

    InterlockedExchange(&waiting_host, 1);
    if (!last_notice_at || t - last_notice_at >= 2500) {
        last_notice_at = t;
        char peer[64] = "", msg[180];
        net_peer_name(peer, sizeof peer);
        if (!peer[0]) {
            const char *env_host = getenv("SSBU_PRIVATE_HOST_NAME");
            if (env_host && *env_host) snprintf(peer, sizeof peer, "%s", env_host);
        }
        if (js == NET_JOIN_UNREACHABLE) {
            snprintf(msg, sizeof msg, "Connecting to host... (Press B to cancel)");
        } else if (count > 0) {
            if (peer[0]) snprintf(msg, sizeof msg, "%s's room is full. Waiting for a spot... (Press B to cancel)", peer);
            else snprintf(msg, sizeof msg, "The host's room is full. Waiting for a spot... (Press B to cancel)");
        } else {
            if (peer[0]) snprintf(msg, sizeof msg, "Waiting for %s to create the room... (Press B to cancel)", peer);
            else snprintf(msg, sizeof msg, "Waiting for the host to create the room... (Press B to cancel)");
        }
        menu_say(msg, 3000);
    }
}

static void local_inner_update(Cpu *c) {
    u64 inner = c->x[0];
    if (inner >= 0x6000000000ull && inner < 0x7100000000ull && !(inner & 7))
        local_inner_step(inner);
    rt_call(c, orig_local_upd);
}

static void hook_local_inner_once(void) {
    static int hooked;
    if (hooked) return;
    hooked = 1;
    u64 wrapper = rt_native(local_inner_update, "private room: local top update");
    orig_local_upd = rt_hook_function(LOCAL_INNER_UPD, wrapper);
    if (!orig_local_upd && r64(LOCAL_INNER_VT) == LOCAL_INNER_UPD) {
        orig_local_upd = LOCAL_INNER_UPD;
        w64(LOCAL_INNER_VT, wrapper);
    }
    fprintf(stderr, "[walk] local top hook %s\n", orig_local_upd ? "armed" : "unavailable");
    fflush(stderr);
}

/* Runs on the game thread at frame end so scene transitions are atomic. */
static void walk_frame_end(Cpu *c, const u64 args[8], void *unused) {
    (void)args; (void)unused;
    if (!menu_walk_on()) return;
    static u64 main_since, sent_local_at;
    static int local_tries;
    u64 t = GetTickCount64();

    if (menu_lobby_refused()) {
        end("lobby refused connection");
        return;
    }

    u64 q = r64(LAYERS);
    if (!q || q == LAYERS) return;
    u64 layer = q - 8;
    u64 queue = r64(layer + 0x20), screens = r64(layer + 0x28);
    if (!queue || !screens) return;
    u64 cur = r64(screens + 0x60);
    const char *name = cur ? P(const char, cur + 0x10) : "";

    if (!strcmp(name, "MainMenuScene")) {
        InterlockedExchange(&local_state, 0);
        InterlockedExchange(&waiting_host, 0);
        if (!main_since) main_since = t;
        if (to_menu || swap_waiting() || mod_share_session_on()) return;
        int idle = !r32(layer + 0x30) && !*P(u8, layer + 0x8c) && !r64(queue + 0x10);
        if (idle && t - main_since >= 250 && (!sent_local_at || t - sent_local_at >= 1000)) {
            if (local_tries >= 2) {
                end("Local Wireless bounced back to MainMenuScene");
                return;
            }
            hook_local_inner_once();
            if (enter_local_wireless(c)) {
                local_tries++;
                sent_local_at = t;
                fprintf(stderr, "[walk] native transition: MainMenuScene -> LocalTopScene (try %d)\n", local_tries);
                fflush(stderr);
            }
        }
        return;
    }
    main_since = 0;

    if (!strcmp(name, "LocalTopScene")) {
        hook_local_inner_once();
        return;
    }

    InterlockedExchange(&local_state, 0);
    InterlockedExchange(&waiting_host, 0);
    if (again && !strcmp(name, "")) InterlockedExchange(&in_local_once, 1);
    if (ldn_role() && (!strcmp(name, "CharaSelectScene") || !strcmp(name, "StageSelectScene")) && walk_on_count() <= 0)
        end("in the room");
}

void menu_walk_pad(u64 *buttons, i32 *lx, i32 *ly) {
    static SRWLOCK lock = SRWLOCK_INIT;
    static char scene[32];
    static const Press *step, *list;
    static u64 since, looked, began, at_menu;
    static int held, walk_left = -1;
    u64 t = GetTickCount64();

    if (*buttons & 0xFFFF) {
        if (waiting_host) menu_say("Auto-join cancelled.", 3000);
        end("the player took over");
        return;
    }
    AcquireSRWLockExclusive(&lock);
    if (InterlockedExchange(&fresh, 0)) {
        began = t; looked = since = 0; step = list = NULL; strcpy(scene, "?");
        walk_left = walk_on_count();
    }
    if (InterlockedExchange(&clock_again, 0)) began = t;

    if (t - looked >= 50) {
        char now[32];
        looked = t;
        game_scene(now);
        if (strcmp(now, scene)) {
            snprintf(scene, sizeof scene, "%s", now);
            fprintf(stderr, "[walk] %.1f s: \"%s\"\n", (double)(t - began) / 1000, scene);
            fflush(stderr);
            if (!strcmp(scene, "TitleScene") || !strcmp(scene, "OptionOnlineScene")) list = TITLE;
            else if (again && !in_local_once && !strcmp(scene, "CharaSelectScene")) list = BACK_OUT;
            else if (again && !in_local_once && !strcmp(scene, "StageSelectScene")) list = ONE_BACK;
            else if (again && !in_local_once && !strcmp(scene, "LocalTopScene")) list = LEAVE;
            else if (again && !in_local_once && *scene && strncmp(scene, "System", 6) && strcmp(scene, "MainMenuScene")) list = CLOSE_IT;
            else list = NULL;
            step = list;
            since = t;
        }
    }

    if (to_menu && !strcmp(scene, "MainMenuScene") && t - since > 1500 && !mod_share_session_on()) {
        swap_here(); end("at the main menu"); step = NULL;
    }
    if ((swap_waiting() || mod_share_session_on()) && !to_menu && !strcmp(scene, "MainMenuScene")) {
        if (!held) { held = 1; at_menu = t; }
        if (t - at_menu > 1500) swap_here();
        ReleaseSRWLockExclusive(&lock);
        return;
    }
    if (held) { held = 0; began = since = t; }

    if (ldn_role() && walk_left > 0) {
        if (!strcmp(scene, "LocalTopScene")) step = list = NULL;
        else if (list != WALK_ON) { step = list = WALK_ON; since = t; }
        else if (!step->key) { walk_left--; step = list; }
    } else if (ldn_role()) {
        end("in the room"); step = NULL;
    } else if (!strcmp(scene, "LocalTopScene") && host && local_state == 3 && (!private_launch || walk_left > 0)) {
        /* Mod-restart return or test walk: confirm OK on Create a Room. Never used on normal Private Room Host. */
        if (list != OK_ROOM) { step = list = OK_ROOM; since = t; }
        else if (!step->key && t - since > 4000) { step = list; since = t; }
    }

    if (step && step->key) {
        u64 at = t - since;
        if (at >= step->wait && at < (u64)step->wait + step->hold) {
            *buttons |= step->key & 0xFFFF;
            if (step->key & CORNER) { *lx = -32767; *ly = 32767; }
        } else if (at >= (u64)step->wait + step->hold) {
            fprintf(stderr, "[walk] %.1f s: pressed %#x\n", (double)(t - began) / 1000, step->key);
            since = t;
            step++;
            if (!step->key && (list == TITLE || list == BACK_OUT || list == ONE_BACK || list == CLOSE_IT || list == LEAVE))
                step = list;
        }
    }
    ReleaseSRWLockExclusive(&lock);
    u64 limit = (private_launch && !host && waiting_host) ? 600000 : 180000;
    if (t - began > limit) end("it takes too long: the player's turn");
}

__attribute__((constructor)) static void menu_walk_init(void) {
    frame_hook_add(FRAME_HOOK_END, 515, NULL, walk_frame_end, NULL);
}
#endif
