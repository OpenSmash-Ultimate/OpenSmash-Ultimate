/* Battle Arenas opened and joined without the game's menus (hle_arena.h).
 *
 * How the game does it itself (main 13.0.5; read in the generated C, then seen with hooks in scripted runs):
 *   - "what comes after the main menu" is a number (MODE). Choosing Battle Arenas sets it to MODE_ARENAS and finishes
 *     MainMenuScene with result 1; the scene over it (MenuSequenceScene, its update MENU_UPDATE) then queues
 *     OnlineMeleeRoomSequenceScene, which opens the arenas' first screen, OnlineMeleeRoomTopScene;
 *   - that screen is a state machine (its update MACHINE): 2 its menus, 3 creates an arena with the rules saved last,
 *     4 looks up what SEARCH holds, 5 joins the entry its window has picked, 1 leaves with the result. After 3 or 5 the
 *     arena itself (OnlineMeleeRoomScene) follows.
 * So this sets the same number and finishes the menu the same way, and on that screen asks for state 3, or fills SEARCH
 * as "Enter Arena ID" does, asks for 4, picks the entry found and asks for 5. Everything else is the game's own code:
 * its loading, its network session, its error dialogs. A step the game does not take ends as ARENA_FAILED, with the
 * player on the arenas' first screen, where B goes back as always. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <string.h>

#include "host.h"
#include "hle_arena.h"

#ifdef _WIN32
#define MODE 0x71053050F0ull
#define MODE_ARENAS 0x7010200u
#define MENU_UPDATE 0x710235CB00ull      /* x0 the scene; [x0] its stack: +0x30 busy, +0x38 the scene on top (its name at +0x10) */
#define SCENE_FINISH 0x7103726AF0ull     /* (stack, result) */
#define MACHINE 0x710189F420ull          /* [x0+0x58] the machine: states' functions +0x28 + 16 each, depth +0x114, */
#define TOP_MENUS 0x710189D230ull        /*   state +0x118, its frames +0x11C, the state before +0x120, next ones +0xC8 + 4 each */
#define ROOMS 0x71052C4C58ull            /* [[[ROOMS]+8]+0x88] the room manager */
#define ROOMS_FOUND 0x80                 /*   entries of ENTRY bytes a search found, */
#define ROOMS_COUNT 0x9CC0               /*   how many, */
#define ROOMS_ID 0x9DC0                  /*   and the ID of the arena the player is in */
#define ENTRY 0x320
#define SEARCH 0x7105306F3Cull           /* what a search asks for: +0 on, +4 the ID as the game's string (hash, length, UTF-16), +0x18 +0x1C by ID */
#define SEARCH_SIZE 0x24
#define PICKED 0x9D8                     /* in the screen's window ([[machine+0x138]+0x80]) */
#define STEP_MS 45000                    /* longer than the game's own time-outs */

int game_fight_on(void);                 /* (hle_fight_test.c) */
int game_scene_now(char name[32]);       /* (gpu_news.c) */

static SRWLOCK lock = SRWLOCK_INIT;
static int state, joining, asked;        /* (asked: the next state was asked of the machine) */
static char want_id[ARENA_ID_LEN + 1];
static ULONGLONG step_at, menu_at;       /* the step's start; when the main menu was last seen able to leave */
static u64 menu_update_orig, machine_orig;

static void step(int to) { state = to; step_at = GetTickCount64(); fprintf(stderr, "[arena] %s: step %d\n", joining ? want_id : "open", to); fflush(stderr); }
static int under_way(void) { return state >= ARENA_LEAVING && state <= ARENA_CONNECTING; }

static u64 rooms(void) {
    u64 a = ld64(ROOMS), b = a ? ld64(a + 8) : 0;
    return b ? ld64(b + 0x88) : 0;
}

/* On the main menu's scene, each frame. */
static void menu_update(Cpu *c) {
    u64 stack = ld64(c->x[0]), top = stack ? ld64(stack + 0x38) : 0;
    int up = top && !ld32(stack + 0x30) && !strcmp(P(char, top + 0x10), "MainMenuScene");
    AcquireSRWLockExclusive(&lock);
    if (up) menu_at = GetTickCount64();
    int go = up && state == ARENA_LEAVING && !asked;
    if (go) asked = 1;
    ReleaseSRWLockExclusive(&lock);
    if (go) {
        u64 x[31];
        memcpy(x, c->x, sizeof x);
        st32(MODE, MODE_ARENAS);
        c->x[0] = stack; c->x[1] = 1;
        rt_call(c, SCENE_FINISH);
        memcpy(c->x, x, sizeof x);
    }
    rt_call(c, menu_update_orig);
}

static void next_state(u64 m, int deeper, u32 to) {
    u32 depth = ld32(m + 0x114) + (deeper ? 1 : 0);
    if (depth > 18) return;
    st32(m + 0x114, depth);
    st32(m + 0xC8 + 4ull * depth, to);
}
static void search_for(const char *id) {
    u32 h = 0x811C9DC5u;
    memset(G2W(SEARCH, SEARCH_SIZE), 0, SEARCH_SIZE);
    st32(SEARCH, 1);
    st32(SEARCH + 8, ARENA_ID_LEN);
    for (int i = 0; i < ARENA_ID_LEN; i++) { st16(SEARCH + 12 + 2 * i, (u8)id[i]); h = (h * 0x89) ^ (u8)id[i]; }
    st32(SEARCH + 4, h);
    st32(SEARCH + 0x18, 1);
    st32(SEARCH + 0x1C, 1);
}

/* On a scene's state machine, before its frame: only the arenas' first screen's. */
static void machine_update(Cpu *c) {
    u64 m = ld64(c->x[0] + 0x58);
    if (m && under_way() && ld64(m + 0x28 + 2 * 16) == TOP_MENUS) {
        u32 now = ld32(m + 0x118), frames = ld32(m + 0x11C);
        AcquireSRWLockExclusive(&lock);
        if (now == 2 && frames >= 2 && state == ARENA_LEAVING && ld32(m + 0x114) == 0) {
            if (!joining) { step(ARENA_CONNECTING); next_state(m, 0, 3); }
            else { step(ARENA_SEARCHING); search_for(want_id); next_state(m, 1, 4); }
            asked = 0;
        } else if (state == ARENA_SEARCHING || state == ARENA_CONNECTING) {
            if (now == 3 || now == 4 || now == 5) asked = 1;   /* (it took the step) */
            else if (now == 2 && asked && frames >= 1) {       /* back on its menus: the step is over */
                u64 r = rooms(), window = ld64(ld64(m + 0x138) + 0x80);
                if (state == ARENA_CONNECTING) step(ARENA_FAILED);
                else if (!r || !ld32(r + ROOMS_COUNT)) step(ARENA_NOT_FOUND);
                else {
                    memcpy(G2W(window + PICKED, ENTRY - 8), P(void, r + ROOMS_FOUND), ENTRY - 8);
                    st8(window + PICKED + ENTRY - 8, 1);
                    step(ARENA_CONNECTING);
                    asked = 0;
                    next_state(m, 0, 5);
                }
            }
        }
        ReleaseSRWLockExclusive(&lock);
    }
    rt_call(c, machine_orig);
}

void arena_install(void) {
    static int done;
    if (done) return;
    done = 1;
    menu_update_orig = rt_hook_function(MENU_UPDATE, rt_native(menu_update, "the main menu left for an arena"));
    if (menu_update_orig) machine_orig = rt_hook_function(MACHINE, rt_native(machine_update, "an arena opened or joined"));
    if (!machine_orig) fprintf(stderr, "[arena] this game's menu is another: arenas are opened and joined in its own menus\n");
}

int arena_can_start(void) {
    AcquireSRWLockShared(&lock);
    int ok = machine_orig && !under_way() && menu_at && GetTickCount64() - menu_at < 250;
    ReleaseSRWLockShared(&lock);
    return ok;
}
static int start(const char *id) {
    if (!arena_can_start()) return 0;
    AcquireSRWLockExclusive(&lock);
    joining = id != NULL;
    snprintf(want_id, sizeof want_id, "%s", id ? id : "");
    asked = 0;
    step(ARENA_LEAVING);
    ReleaseSRWLockExclusive(&lock);
    return 1;
}
int arena_open(void) { return start(NULL); }
int arena_join(const char *id) {
    if (!id || strlen(id) != ARENA_ID_LEN) return 0;
    for (int i = 0; i < ARENA_ID_LEN; i++) if (!((id[i] >= '0' && id[i] <= '9') || (id[i] >= 'A' && id[i] <= 'Z'))) return 0;
    return start(id);
}
int arena_cancel(void) {
    AcquireSRWLockExclusive(&lock);
    int ok = state == ARENA_LEAVING;   /* (later the game is connecting and has no way to stop) */
    if (ok) state = ARENA_IDLE;
    ReleaseSRWLockExclusive(&lock);
    return ok;
}
int arena_status(int *join) {
    char name[32];
    int arena = under_way() && game_scene_now(name) && !strcmp(name, "OnlineMeleeRoomScene");
    AcquireSRWLockExclusive(&lock);
    if (state == ARENA_CONNECTING && arena) step(ARENA_DONE);
    else if (under_way() && GetTickCount64() - step_at > STEP_MS) step(ARENA_FAILED);
    if (join) *join = joining;
    int s = state;
    ReleaseSRWLockExclusive(&lock);
    return s;
}
void arena_status_clear(void) {
    AcquireSRWLockExclusive(&lock);
    if (!under_way()) state = ARENA_IDLE;
    ReleaseSRWLockExclusive(&lock);
}

/* The ID of the arena the player is in, "" when it cannot be read. (the friends' thread, net_friends.c) */
void arena_own_id(char id[ARENA_ID_LEN + 1]) {
    char got[ARENA_ID_LEN + 1] = "";
    u64 a = 0, b = 0, r = 0;
    SIZE_T n;
    id[0] = 0;
#define READ(at, to, size) ((at) && ReadProcessMemory(GetCurrentProcess(), P(void, at), to, size, &n) && n == (size))
    if (!READ(ROOMS, &a, 8) || !READ(a + 8, &b, 8) || !READ(b + 0x88, &r, 8) || !READ(r + ROOMS_ID, got, ARENA_ID_LEN)) return;
#undef READ
    for (int i = 0; i < ARENA_ID_LEN; i++) if (!((got[i] >= '0' && got[i] <= '9') || (got[i] >= 'A' && got[i] <= 'Z'))) return;
    memcpy(id, got, sizeof got);
}
#else
void arena_install(void) {}
int arena_can_start(void) { return 0; }
int arena_open(void) { return 0; }
int arena_join(const char *id) { (void)id; return 0; }
int arena_cancel(void) { return 0; }
int arena_status(int *join) { if (join) *join = 0; return ARENA_IDLE; }
void arena_status_clear(void) {}
void arena_own_id(char id[ARENA_ID_LEN + 1]) { id[0] = 0; }
#endif
