/* Mods without a restart. Most go into the game that is open (hle_open_add.c, asked first). For the others the game with the new
 * mods gets ready behind the one being played, and takes its place:
 *
 * What a mod changes - the game's file tables, the fighters' list, the code plugins hook - is set up once, as the game starts, by
 * ARCropolis, the CSK Collection, Smashline and the plugins themselves, and none of them can take it back. So nothing is
 * changed in the running game: a second one starts out of sight (swap_begin), with the mods as they are on the disk now. It
 * goes to the main menu, or to Local Wireless, by itself (hle_menu_walk.c) and waits there: no window, no sound, no pads,
 * no network, no save written, the prepared shaders left to the other. Then, in no match and on a screen that nothing is lost
 * from, the first game gives it its window's place and ends. Nothing here knows any plugin: what works at a start works here.
 *
 * The save: every match's end writes it, and the second game must not go on from the one before. So it stops where the game opens
 * its save (swap_save_turn): the long part, the mods, is behind it then. The rest, some seconds, comes once the player is in the menus.
 * If the save was written in those seconds the second game is dropped and another one gets ready, whose last seconds the pads rest.
 *
 * It takes memory for a while (NEED_MB; about 5 GB measured, 23 movesets on): without it, the game starts again as before.
 * SSBU_SWAP_MODS=0: never. Tests: SSBU_SWAP_TEST=<seconds>[,<back>] one begins then; SSBU_SWAP_NEED_MB;
 * SSBU_SWAP_YES=1 or 0 the question answered.
 * (Not an HLE of anything: named hle_ so every build's runtime file pattern takes it.) */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "swap.h"

#ifndef _WIN32
int swap_waiting(void) { return 0; }
void swap_wait_turn(void) {}
void swap_child_start(void) {}
void swap_save_turn(void) {}
int swap_holds(void) { return 0; }
void swap_here(void) {}
void swap_failed(const char *why) { (void)why; }
int swap_begin(const char *back) { (void)back; return 0; }
void swap_name(const char *what, float from) { (void)what; (void)from; }
int swap_can(void) { return 0; }
int swap_session(const char *back) { (void)back; return 0; }
int swap_may_go(void) { return 0; }
int swap_on(void) { return 0; }
int swap_covered(void) { return 0; }
void swap_watch_start(const char *root) { (void)root; }
#else
#include <io.h>
#include "gpu_menu.h"
#include "settings.h"
#include "swap_cover.h"

int game_fight_on(void);
int ldn_role(void);                                /* (hle_net.c) */
int ldn_fight_on(void);                            /* (hle_net.c) a fight, not the stage a room's player waits on */
int menu_walk_on(void);                            /* (hle_menu_walk.c) on its way back to the room */
void game_scene(char name[32]);                    /* (gpu_news.c) */
void *gfx_window_handle(void);
int gfx_window_focused(void);
void display_swap_place(const void *place, int mode, void *other);   /* (gpu_display.c) this game's window where the other's is, behind it */
void display_swap_front(int focus);
int display_mode_now(void);
long fs_save_commits(void);                        /* (hle_fs.c) */
int mods_folders_changed(char *names, size_t n);   /* (hle_mod_switch.c) */
void net_mods_changed(void);                       /* (net_relay.c) */
void mod_share_again(void);                        /* (hle_mod_share.c) */
int mod_share_more(void);                          /* (hle_mod_share.c) another one comes after this: the select screen opens anew once, for all */

#define SAY(...) do { fprintf(stderr, "[swap] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)
enum { NEED_MB = 6500, AGAIN_MAX = 5 };
enum { MAGIC = 0x31505753 };

/* What the two games share: a mapping named in SSBU_SWAP. */
typedef struct Shared {
    u32 magic, old_pid;
    volatile LONG new_pid, at_save, load, ready, failed, go, shown;
    LONG focus, mode;
    u64 window;
    WINDOWPLACEMENT place;
    char why[160], back[8];
} Shared;

/* ---- the one that gets ready ----------------------------------------------------------------------------------------- */
static Shared *mine;            /* (NULL: no such start) */
static HANDLE other;            /* the game before */
static volatile LONG waiting, other_gone = 1, at_save;
static int play_log = -1;       /* (the player's log: this game's lines go there once it is the one played) */
static char own_log[600];

int swap_waiting(void) { return waiting != 0; }
int swap_at_save(void) { return at_save != 0; }
void swap_wait_turn(void) { while (!other_gone) Sleep(15); }

/* Its log until then: beside the player's, whose last lines are of the game being played. */
static void log_apart(void) {
    char at[MAX_PATH];
    DWORD n = GetModuleFileNameA(NULL, at, sizeof at);
    char *s = n && n < sizeof at ? strrchr(at, '\\') : NULL;
    if (!s) return;
    *s = 0;
    snprintf(own_log, sizeof own_log, "%s\\play.next.log", at);
    fflush(stderr);
    int keep = _dup(2);
    FILE *f = keep >= 0 ? fopen(own_log, "wb") : NULL;
    if (!f) { if (keep >= 0) _close(keep); return; }
    _dup2(_fileno(f), 2);
    fclose(f);
    play_log = keep;
}
static void log_back(void) {
    if (play_log < 0) return;
    fflush(stderr);
    FILE *f = fopen(own_log, "rb");
    char b[65536];
    size_t n;
    while (f && (n = fread(b, 1, sizeof b, f))) if (_write(play_log, b, (unsigned)n) < 0) break;
    if (f) fclose(f);
    _dup2(play_log, 2);
    _close(play_log);
    play_log = -1;
}

int swap_covered(void) { return covered != 0; }
/* Back on a select screen in the room (it is drawn by then), or not on the way any more. */
static int cover_done(u64 ms) {
    static u64 there, off;
    char scene[32];
    u64 t = GetTickCount64();
    game_scene(scene);
    if (!ldn_role() || (strcmp(scene, "CharaSelectScene") && strcmp(scene, "StageSelectScene"))) there = 0;
    else if (!there) there = t;
    if (ms < 3000 || ldn_role() || menu_walk_on()) off = 0;
    else if (!off) off = t;
    return (there && t - there > 900) || (off && t - off > 2000);
}
static DWORD WINAPI child_thread(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"swap: waits for its turn");
    while (!mine->go) {
        if (WaitForSingleObject(other, 15) != WAIT_TIMEOUT && !mine->go) {   /* (closed by the player: no game of theirs any more) */
            SAY("the game before has ended: so does this one");
            TerminateProcess(GetCurrentProcess(), 0);
        }
    }
    int back = strcmp(mine->back, "menu") != 0 && cover_take((HWND)(uintptr_t)mine->window);
    display_swap_place(&mine->place, (int)mine->mode, (void *)(uintptr_t)mine->window);
    Sleep(200);   /* (pictures of the window's size first: nothing black in between) */
    InterlockedExchange(&waiting, 0);
    if (back) cover_show((HWND)gfx_window_handle(), "Putting the mod on. Back in the room in a moment...", cover_done);
    display_swap_front((int)mine->focus);
    InterlockedExchange(&mine->shown, 1);
    DWORD w = WaitForSingleObject(other, 20000);
    log_back();
    InterlockedExchange(&other_gone, 1);
    menu_say(strcmp(mine->back, "menu") ? "Installed! Taking you back to the room..." : "Installed!", strcmp(mine->back, "menu") ? 15000 : 4000);
    SAY("this game goes on%s", w == WAIT_OBJECT_0 ? "" : " (the one before is still ending)");
    return 0;
}

void swap_child_start(void) {
    const char *name = getenv("SSBU_SWAP");
    if (!name || !*name) return;
    HANDLE m = OpenFileMappingA(FILE_MAP_ALL_ACCESS, FALSE, name);
    mine = m ? MapViewOfFile(m, FILE_MAP_ALL_ACCESS, 0, 0, sizeof *mine) : NULL;
    if (mine && mine->magic == MAGIC) other = OpenProcess(SYNCHRONIZE, FALSE, mine->old_pid);
    if (!mine || !other) { fprintf(stderr, "[swap] the game before is gone\n"); ExitProcess(0); }
    InterlockedExchange(&mine->new_pid, (LONG)GetCurrentProcessId());
    InterlockedExchange(&other_gone, 0);
    InterlockedExchange(&waiting, 1);
    SetEnvironmentVariableA("SSBU_SWAP", NULL);   /* (this start's alone, not of what it starts) */
    _putenv("SSBU_SWAP=");
    log_apart();
    SAY("getting ready behind process %u", mine->old_pid);
    CloseHandle(CreateThread(NULL, 0, child_thread, NULL, 0, NULL));
}
void swap_save_turn(void) {
    void menu_walk_clock(void), watchdog_pause(int on);
    char scene[32];
    if (!mine || !waiting || mine->load) return;
    game_scene(scene);
    if (strcmp(scene, "SystemLoadSaveScene")) { SAY("the save's language read at \"%s\"", scene); return; }   /* (not the game's own read of it: ARCropolis') */
    SAY("the mods are in at %.1f s: the save once the player is in the menus", rt_now_ns() / 1e9);
    watchdog_pause(1);
    InterlockedExchange(&at_save, 1);
    while (mod_share_session_making() && !mine->failed) Sleep(15);   /* (the long part of the session copies, while the other game is played) */
    InterlockedExchange(&mine->at_save, 1);
    while (!mine->load) Sleep(15);
    watchdog_pause(0);
    menu_walk_clock();
    SetPriorityClass(GetCurrentProcess(), NORMAL_PRIORITY_CLASS);   /* (in no match now: as fast as it goes) */
}
void swap_here(void) {
    if (!mine || mine->ready || mod_share_session_on()) return;
    InterlockedExchange(&mine->ready, 1);
    SAY("ready at %.1f s", rt_now_ns() / 1e9);
}
void swap_failed(const char *why) {
    if (!mine || !waiting || mine->ready) return;
    snprintf(mine->why, sizeof mine->why, "%s", why);
    InterlockedExchange(&mine->failed, 1);
}

/* ---- the one being played --------------------------------------------------------------------------------------------- */
static volatile LONG begun;
static char back_to[8];
static volatile LONG holds;
static volatile LONG session_only;   /* (swap_session) */

/* How far it is. The two parts - the mods, then the save and the way to the menu - take about as long as the last time here
 * (dump/skyline/swap_times.txt); past that the bar goes on ever slower, and never says it is done before it is. */
static char root_at[1024], what_name[120];
static float what_from, most_shown;   /* (another try after a save starts over: the bar waits for it) */
static unsigned took[2] = {25000, 12000};
void swap_name(const char *what, float from) { snprintf(what_name, sizeof what_name, "%s", what); what_from = from; }
static void took_file(int write) {
    char path[1200];
    unsigned a, b;
    if (!root_at[0]) return;
    snprintf(path, sizeof path, "%s/dump/skyline/swap_times.txt", root_at);
    FILE *f = fopen(path, write ? "w" : "r");
    if (!f) return;
    if (write) fprintf(f, "%u %u\n", took[0], took[1]);
    else if (fscanf(f, "%u %u", &a, &b) == 2 && a >= 1000 && a <= 600000 && b >= 1000 && b <= 600000) { took[0] = a; took[1] = b; }
    fclose(f);
}
static float share_done(u64 ms, unsigned whole) {
    float x = (float)ms / (float)whole;
    return x < 0.9f ? x : 1 - 0.1f * 0.9f / x;
}
static const char AT_REST[] = "A few more seconds: the buttons rest until then.", SOON[] = "A few more seconds...";
static void progress(int part, float done, const char *detail) {   /* (part 0: the mods, three quarters of what is left; 1: the rest) */
    char t[200];
    float all = part ? 0.75f + 0.25f * done : 0.75f * done;
    if (what_name[0]) snprintf(t, sizeof t, "Installing %s", what_name);
    else snprintf(t, sizeof t, "Installing your new mods");
    if (all > most_shown) most_shown = all;
    menu_progress(t, detail, what_from + (1 - what_from) * most_shown, 1500);
}

int swap_on(void) { return begun != 0; }
int swap_holds(void) { return covered || ((holds || open_add_now()) && !ldn_fight_on()); }

static int room_for_two(void) {
    const char *off = getenv("SSBU_SWAP_MODS"), *need = getenv("SSBU_SWAP_NEED_MB");
    MEMORYSTATUSEX m = {sizeof m};
    if ((off && *off == '0') || waiting || !GlobalMemoryStatusEx(&m)) return 0;
    u64 mb = need && *need ? strtoull(need, NULL, 10) : NEED_MB;
    return m.ullAvailPhys >> 20 >= mb && m.ullAvailPageFile >> 20 >= mb + mb / 4;
}

int swap_can(void) {
    const char *off = getenv("SSBU_SWAP_MODS");
    return !(off && *off == '0') && !waiting && (open_add_can() || room_for_two());
}

/* A screen the player may be taken from: in no match, not between two screens, nothing on it that is lost. The stage a room's
 * player waits on for the others is one, too: the fight there is none. */
static int may_go(void) {
    static const char *const AT[] = {"MainMenuScene", "LocalTopScene", "CharaSelectScene", "StageSelectScene", "TitleScene"};
    static u64 since;
    char scene[32];
    int ok = 0;
    if (!ldn_fight_on() && (!ldn_role() || strcmp(back_to, "menu"))) {   /* (a room is not left for a mod nobody in it asked for) */
        game_scene(scene);
        ok = game_fight_on();
        for (size_t i = 0; i < sizeof AT / sizeof *AT; i++) ok |= !strcmp(scene, AT[i]);
    }
    u64 t = GetTickCount64();
    if (!ok) since = 0;
    else if (!since) since = t;
    return ok && t - since > 700;
}

int swap_may_go(void) { return may_go(); }

static void end_child(HANDLE process, const Shared *s) {
    HANDLE p = s->new_pid ? OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, (DWORD)s->new_pid) : NULL;   /* (it may have started itself once more: host.c marks_again) */
    if (p) { TerminateProcess(p, 0); WaitForSingleObject(p, 5000); CloseHandle(p); }
    TerminateProcess(process, 0);
    WaitForSingleObject(process, 5000);   /* (its memory is for the next one, and what the two share) */
}

/* One game made ready: 1 it took over (does not come back), 0 failed, -1 the save changed meanwhile. */
static int one(Shared *s, const char *name, int again) {
    PROCESS_INFORMATION pi;
    long saves = 0;
    u64 t0 = GetTickCount64();
    int said = 0, loading = 0;
    memset(s, 0, sizeof *s);
    s->magic = MAGIC;
    s->old_pid = GetCurrentProcessId();
    snprintf(s->back, sizeof s->back, "%s", back_to);
    took_file(0);
    SetEnvironmentVariableA("SSBU_SWAP", name);
    SetEnvironmentVariableA("SSBU_SHARE_RETURN", back_to);
    SetEnvironmentVariableA("SSBU_BENCH", NULL);   /* (a test match, this game's alone: hle_bench.c) */
    mod_share_carry(1);
    int made = game_start_another(BELOW_NORMAL_PRIORITY_CLASS, &pi);
    mod_share_carry(0);
    SetEnvironmentVariableA("SSBU_SWAP", NULL);
    SetEnvironmentVariableA("SSBU_SHARE_RETURN", NULL);
    if (!made) return 0;
    CloseHandle(pi.hThread);
    SAY("process %lu gets ready with the mods as they are now (back to: %s)", pi.dwProcessId, back_to);
    for (u32 tick = 0;; tick++) {
        Sleep(50);
        if (!(tick % 4)) {
            u64 ms = GetTickCount64() - t0;
            if (!said) progress(0, share_done(ms, took[0]), "You can keep playing while it goes on.");
            else if (!loading) progress(0, 1, "Almost there! It goes on once you are back in the menus.");
            else if (loading == 1) progress(1, share_done(ms, took[1]), holds ? AT_REST : SOON);
            else progress(1, 1, "Ready! It goes on once you are back in the menus.");
        }
        HANDLE p = s->new_pid && (DWORD)s->new_pid != pi.dwProcessId ? OpenProcess(SYNCHRONIZE, FALSE, (DWORD)s->new_pid) : NULL;
        int gone = WaitForSingleObject(pi.hProcess, 0) != WAIT_TIMEOUT && (!p || WaitForSingleObject(p, 0) != WAIT_TIMEOUT);
        if (p) CloseHandle(p);
        if (gone && GetTickCount64() - t0 > 3000) { SAY("it ended by itself (build\\play.next.log says why)"); CloseHandle(pi.hProcess); return 0; }
        if (s->failed) { SAY("it did not get there: %s", s->why); end_child(pi.hProcess, s); CloseHandle(pi.hProcess); return 0; }
        if (!loading) {
            if (!s->at_save && !s->ready) continue;
            if (!said) {
                said = 1;
                took[0] = (unsigned)(GetTickCount64() - t0);
                SAY("the mods are in after %.1f s", (double)took[0] / 1000);
            }
            if (!may_go()) continue;
            saves = fs_save_commits();
            loading = 1;
            t0 = GetTickCount64();
            InterlockedExchange(&holds, again || strcmp(back_to, "menu"));
            InterlockedExchange(&s->load, 1);
            progress(1, 0, holds ? AT_REST : SOON);
            continue;
        }
        if (ldn_fight_on()) InterlockedExchange(&holds, 0);
        if (!s->ready) continue;
        if (fs_save_commits() != saves) {
            SAY("the save was written since: another one gets ready");
            end_child(pi.hProcess, s);
            CloseHandle(pi.hProcess);
            return -1;
        }
        if (loading == 1) { loading = 2; took[1] = (unsigned)(GetTickCount64() - t0); took_file(1); SAY("ready %.1f s later", (double)(GetTickCount64() - t0) / 1000); }
        if (may_go()) break;
    }
    HWND w = (HWND)gfx_window_handle();
    s->place.length = sizeof s->place;
    if (w) GetWindowPlacement(w, &s->place);
    s->window = (u64)(uintptr_t)w;
    s->mode = display_mode_now();
    s->focus = gfx_window_focused();
    AllowSetForegroundWindow((DWORD)s->new_pid);
    HANDLE next = OpenProcess(SYNCHRONIZE, FALSE, (DWORD)s->new_pid);
    InterlockedExchange(&s->go, 1);
    for (int i = 0; next && i < 600 && !s->shown; i++)
        if (WaitForSingleObject(next, 15) != WAIT_TIMEOUT) { CloseHandle(next); next = NULL; }
    if (!next && !s->shown) { SAY("it ended as it took over: this game goes on"); CloseHandle(pi.hProcess); return 0; }
    if (w) ShowWindowAsync(w, SW_HIDE);
    /* (the launcher follows these two lines, as after a restart: OpenSmash.Launcher GameFolder.StartLogged) */
    fprintf(stderr, "[settings] starting the game again\n[settings] started again as process %ld\n", s->new_pid);
    fflush(stderr);
    fflush(stdout);
    { void perf_session_clean_exit(void); perf_session_clean_exit(); }
    ExitProcess(0);
}

/* The new mods into this very game: 1, or 0 when it takes another one. */
static void add_goes_on(float part, const char *detail) {
    char t[200];
    if (what_name[0]) snprintf(t, sizeof t, "Installing %s", what_name);
    else snprintf(t, sizeof t, "Installing your new mods");
    if (part > most_shown) most_shown = part;
    menu_progress(t, detail, what_from + (1 - what_from) * most_shown, 1500);
}
/* A session grant is only for this game. Never fall through to a restart. */
int swap_borrow(const char *name) {
    if (InterlockedCompareExchange(&begun,1,0)) return 0;
    most_shown = 0;
    swap_name(name,0.18f);
    int ok = open_add_try(name,add_goes_on);
    swap_name("",0);
    InterlockedExchange(&begun,0);
    return ok;
}
static int into_this_one(void) {
    static char names[16384];
    char scene[32];
    if (!open_add_can()) return 0;
    if (!strcmp(back_to, "menu")) {   /* (a mod another player sent is applied already: hle_mod_share.c) */
        add_goes_on(0.01f, "You can keep playing while it goes on.");
        if (!mods_apply_now()) return 0;
    }
    int n = mods_new(names, sizeof names);
    if (n <= 0) { SAY("%s: a second game gets ready", n ? "more than new mods" : "no new mod"); return 0; }
    if (!open_add_try(names, add_goes_on)) return 0;
    mods_are_in(n);
    mod_share_again();
    menu_progress(NULL, NULL, 0, 0);
    game_scene(scene);
    menu_say(strcmp(scene, "CharaSelectScene") || mod_share_more() || select_again() ? "Installed!" : "Installed! A new fighter is there the next time this screen opens.", 6000);
    SAY("%d new mod%s in this game", n, n == 1 ? "" : "s");
    return 1;
}

static DWORD WINAPI begin_thread(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"swap: the next game");
    char name[64];
    most_shown = 0;
    if (!session_only && into_this_one()) {
        char scene[32] = "MainMenuScene";
        int in_room = strcmp(back_to, "menu") != 0;
        swap_name("", 0);
        InterlockedExchange(&begun, 0);
        while (!in_room && (game_scene(scene), strcmp(scene, "MainMenuScene"))) Sleep(200);   /* (a fighter picked for a match online: it goes on first) */
        net_mods_changed();
        return 0;
    }
    snprintf(name, sizeof name, "Local\\opensmash-swap-%lu", GetCurrentProcessId());
    HANDLE m = CreateFileMappingA(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, sizeof(Shared), name);
    Shared *s = m ? MapViewOfFile(m, FILE_MAP_ALL_ACCESS, 0, 0, sizeof *s) : NULL;
    int r = 0, room = room_for_two();
    if (!room) SAY("not enough memory free for a second game");
    else for (int i = 0; s && i < AGAIN_MAX && (r = one(s, name, i)) < 0; i++) InterlockedExchange(&holds, 0);
    InterlockedExchange(&holds, 0);
    if (s) UnmapViewOfFile(s);
    if (m) CloseHandle(m);
    (void)r;
    menu_progress(NULL, NULL, 0, 0);
    swap_name("", 0);
    if (session_only && room) {   /* (it would end the same way after a restart) */
        mod_share_carry_failed();
        InterlockedExchange(&session_only, 0);
        InterlockedExchange(&begun, 0);
        return 0;
    }
    if (strcmp(back_to, "menu")) {   /* (a mod the player asked for in a room, who waits for it: the way with a new start) */
        SAY("the game starts again instead");
        while (!may_go()) Sleep(100);
        SetEnvironmentVariableA("SSBU_SHARE_RETURN", back_to);
        mod_share_carry(1);
        settings_restart();
    }
    menu_say("The new mods could not be made ready while you play. Restart the game to turn them on (Game page).", 10000);
    InterlockedExchange(&begun, 0);
    return 0;
}
int swap_session(const char *back) {
    if (!room_for_two() || begun) return 0;
    InterlockedExchange(&session_only, 1);
    if (swap_begin(back)) return 1;
    InterlockedExchange(&session_only, 0);
    return 0;
}
int swap_begin(const char *back) {
    if (!swap_can()) { SAY("not enough memory free (or off): the game starts again instead"); return 0; }
    if (InterlockedCompareExchange(&begun, 1, 0)) return 1;
    snprintf(back_to, sizeof back_to, "%s", back);
    HANDLE t = CreateThread(NULL, 0, begin_thread, NULL, 0, NULL);
    if (!t) { InterlockedExchange(&begun, 0); return 0; }
    CloseHandle(t);
    return 1;
}

/* ---- mods put in the folder while the game runs ------------------------------------------------------------------------ */
static DWORD WINAPI watch_thread(void *unused) {
    (void)unused;
    swap_wait_turn();
    SetThreadDescription(GetCurrentThread(), L"swap: the mods folder");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_LOWEST);
    char path[1200], names[200], q[300];
    const DWORD what = FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_LAST_WRITE;
    HANDLE h[2];
    int n = 0;
    snprintf(path, sizeof path, "%s/mods", root_at);
    if ((h[n] = FindFirstChangeNotificationA(path, TRUE, what)) != INVALID_HANDLE_VALUE) n++;
    snprintf(path, sizeof path, "%s/skyline/plugins", root_at);
    if ((h[n] = FindFirstChangeNotificationA(path, FALSE, what)) != INVALID_HANDLE_VALUE) n++;
    while (n) {
        DWORD w = WaitForMultipleObjects((DWORD)n, h, FALSE, INFINITE);
        do {   /* (a copy or a download still going on: until nothing changed for 3 s) */
            if (w >= (DWORD)n) return 0;
            FindNextChangeNotification(h[w]);
        } while ((w = WaitForMultipleObjects((DWORD)n, h, FALSE, 3000)) != WAIT_TIMEOUT);
        while (game_fight_on() || swap_on()) Sleep(500);
        if (!mods_folders_changed(names, sizeof names) || !swap_can()) continue;
        SAY("new in the mods folder: %s", names[0] ? names : "(something taken away)");
        snprintf(q, sizeof q, names[0] ? "A new mod named\n%.120s\nis here!" : "Your mods changed!", names);
        const char *yes = getenv("SSBU_SWAP_YES");
        int a = yes && *yes ? *yes == '1' : -1;
        if (a < 0) {
            while (game_fight_on() || !menu_ask(q, "Load it now? You can keep playing meanwhile.")) Sleep(500);
            while ((a = menu_ask_answer()) < 0) Sleep(100);
        }
        if (a) { swap_name(names, 0); swap_begin("menu"); }
    }
    return 0;
}
static DWORD WINAPI test_thread(void *arg) {
    const char *e = arg, *c = strchr(e, ',');
    Sleep((DWORD)(atof(e) * 1000));
    swap_begin(c ? c + 1 : "menu");
    return 0;
}
void swap_watch_start(const char *root) {
    const char *test = getenv("SSBU_SWAP_TEST"), *off = getenv("SSBU_SWAP_MODS");
    if (test && *test && !waiting) CloseHandle(CreateThread(NULL, 0, test_thread, (void *)(uintptr_t)test, 0, NULL));
    if (off && *off == '0') return;
    snprintf(root_at, sizeof root_at, "%s", root);
    CloseHandle(CreateThread(NULL, 0, watch_thread, NULL, 0, NULL));
}
#endif
