/* runtime/hle_swap.c with a made-up game around it: the played one starts the next (itself, once more), which gets ready
 * and takes its place. tests/test_swap.py runs it; the order of things is in what both print to the one log (stderr).
 *   swaptest.exe <case>: ok, saved (the save is written in the last seconds), fight (a match goes on meanwhile), dies
 *   (it ends on its way), late (as it takes over), fails (it does not get there), closed (the played game ends first), memory (not enough of it);
 *   into (the mods go into the played game itself, with no memory for two), other (they need a game started with them), gone (not only new mods);
 *   session (another player's copy for this session goes into the next game, which is ready only with it), session-fails (it cannot be added there) */
#include "../../runtime/hle_swap.c"
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")

static const char *which;
static volatile LONG fight, saves;
u64 rt_now_ns(void) { return GetTickCount64() * 1000000ull; }
int game_fight_on(void) { return fight; }
void game_scene(char name[32]) { strcpy(name, swap_waiting() ? "SystemLoadSaveScene" : "MainMenuScene"); }
void *gfx_window_handle(void) { return NULL; }
int gfx_window_focused(void) { return 1; }
void display_swap_place(const void *place, int mode, void *w) { (void)place; (void)w; if (!strcmp(which, "late")) ExitProcess(3); SAY("placed %d", mode); }
void display_swap_front(int focus) { SAY("front %d", focus); }
int display_mode_now(void) { return 2; }
long fs_save_commits(void) { return saves; }
int mods_folders_changed(char *names, size_t n) { (void)names; (void)n; return 0; }
int ldn_role(void) { return 0; }
int ldn_fight_on(void) { return fight; }
int menu_walk_on(void) { return 0; }
int mod_share_more(void) { return 0; }
static int case_is(const char *s) { return !strcmp(which, s); }
int open_add_now(void) { return 0; }
int select_again(void) { return 0; }
int open_add_can(void) { return !swap_waiting() && (case_is("into") || case_is("other") || case_is("gone")); }
int open_add_try(const char *names, void (*progress)(float part, const char *detail)) {
    SAY("asked for %.*s", (int)strcspn(names, "\n"), names);
    progress(0.4f, "in the open game");
    return case_is("into");
}
int mods_apply_now(void) { SAY("applied"); return 1; }
int mods_new(char *names, size_t n) { snprintf(names, n, "A mod\n"); return case_is("gone") ? -1 : 1; }
void mods_are_in(int n) { SAY("%d in", n); }
void net_mods_changed(void) { SAY("the lobby is told"); }
void mod_share_again(void) { SAY("the room is told"); }
static volatile LONG session_left;
int mod_share_session_on(void) { return session_left != 0; }
int mod_share_session_making(void) { return session_left > 1; }
void mod_share_carry(int on) { SAY("session copies %s", on ? "go along" : "went along"); }
void mod_share_carry_failed(void) { SAY("the player's own copy stays"); }
void menu_walk_clock(void) {}
void watchdog_pause(int on) { (void)on; }
void menu_say(const char *text, unsigned ms) { (void)ms; SAY("says %s", text); }
void menu_progress(const char *title, const char *detail, float part, unsigned ms) {   /* (each detail once, and that it only goes on) */
    static char last[200];
    static float at;
    (void)ms;
    if (!title) { at = 0; return; }
    if (part > 1 || part < at) SAY("PROGRESS WENT BACK %f to %f", at, part);
    at = part;
    if (strcmp(last, detail)) { snprintf(last, sizeof last, "%s", detail); SAY("progress %s", detail);
    if (!strcmp(which, "saved") && !saves && strstr(detail, "few more seconds")) InterlockedIncrement(&saves);
    }
}
int menu_ask(const char *text, const char *note) { (void)text; (void)note; return 0; }
int menu_ask_answer(void) { return 0; }
void perf_session_clean_exit(void) {}
void settings_restart(void) { char b[16] = "-"; GetEnvironmentVariableA("SSBU_SHARE_RETURN", b, sizeof b); SAY("restart %s", b); ExitProcess(5); }
int game_start_another(DWORD flags, PROCESS_INFORMATION *pi) {
    char exe[MAX_PATH], line[MAX_PATH + 40];
    STARTUPINFOA si = {sizeof si};
    GetModuleFileNameA(NULL, exe, sizeof exe);
    snprintf(line, sizeof line, "\"%s\" %s", exe, which);
    return CreateProcessA(exe, line, NULL, NULL, TRUE, flags, NULL, NULL, &si, pi);
}
static DWORD WINAPI session_adds(void *unused) {
    (void)unused;
    while (!swap_at_save()) Sleep(10);
    SAY("session copy made, before the save %d", !mine->at_save);
    session_left = 1;
    while (!mine->load) Sleep(10);
    Sleep(900);
    if (case_is("session-fails")) { swap_failed("no place for it"); return 0; }
    SAY("session copy in, before ready %d", !mine->ready);
    session_left = 0;
    return 0;
}
int main(int argc, char **argv) {
    which = argc > 1 ? argv[1] : "ok";
    swap_child_start();
    if (swap_waiting()) {
        const char *back = getenv("SSBU_SHARE_RETURN");
        SAY("child back=%s", back ? back : "-");
        Sleep(400);
        if (!strcmp(which, "dies")) return 3;
        if (!strcmp(which, "fails")) { swap_failed("made up"); Sleep(20000); return 4; }
        if (!strcmp(which, "closed")) { Sleep(20000); return 4; }
        if (case_is("session") || case_is("session-fails")) session_left = 2;
        HANDLE t = session_left ? CreateThread(NULL, 0, session_adds, NULL, 0, NULL) : NULL;
        swap_save_turn();
        SAY("child reads the save");
        Sleep(600);
        for (int i = 0; i < 200 && !mine->ready; i++) { swap_here(); Sleep(50); }
        if (t) CloseHandle(t);
        swap_wait_turn();
        SAY("child plays, waiting %d", swap_waiting());
        return 0;
    }
    int room = !strcmp(which, "dies");
    fight = !strcmp(which, "fight");
    if (!strcmp(which, "memory") || !strcmp(which, "into")) _putenv("SSBU_SWAP_NEED_MB=100000000");
    int session = case_is("session") || case_is("session-fails");
    int made = session ? swap_session("join") : swap_begin(room ? "host" : "menu");
    SAY("begun %d on %d", made, swap_on());
    if (!made) return 6;
    if (!strcmp(which, "closed")) { Sleep(700); return 7; }
    if (fight) { Sleep(2500); InterlockedIncrement(&saves); SAY("match over"); fight = 0; }
    for (int i = 0; i < 200 && swap_on(); i++) Sleep(50);
    SAY("still the first game, on %d, holds %d", swap_on(), swap_holds());
    return 8;
}
