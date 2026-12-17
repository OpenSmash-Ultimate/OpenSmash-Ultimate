/* OpenSmash mastery points on the Online character select's GSP panel (the game's own panel; the results' tag is
 * hle_mastery_tag.c).
 *
 * The Online select (Quickplay, Battle Arena) shows a panel of three rows under the player's card, built by
 * main+0x7101a27570 and set again for the fighter under the cursor by main+0x7101a19990. Each row's number goes
 * through one setter, main+0x7101a1c070 (pane handle, values): values + 0 shown (u32), + 12 kind (u32), + 16 the
 * number (u32), + 24 the fighter's ui_chara (u64); the row shows the number when shown != 0 and kind == 1, "---"
 * otherwise (SSBU Arena found it on 13.0.4; the same addresses and calls in 13.0.5). The calls:
 *   from main+0x7101a19c48  row 1 for the fighter under the cursor (the fighter's Global Smash Power)
 *   from main+0x7101a29264  row 1 when the panel is built
 *   from main+0x7101a292d8  row 2 (the game's "No.1" row)
 *   from main+0x7101a29334  row 3 (the roster's Global Smash Power)
 * OpenSmash has no GSP: the setter is wrapped so that row 1 shows the player's MASTERY POINTS of that fighter (0 for a
 * fighter without points) and rows 2 and 3 show "---". Points not known (not signed in, no lobby answered yet): row 1
 * "---" too. The game's values are never written: the setter gets our own copy.
 * The points: GET /mastery/me on the official lobbies with the account's ticket (net_discord.c discord_mastery_fetch,
 * the sum the results' tag and Rich Presence use), asked on a thread the first time the panel is set and again when the
 * last answer is older than a minute; the panel shows "---" until the first answer is here (the next cursor move
 * shows the number).
 * The row's label is the game's own text ("Global Smash Power"): OpenSmash ships no text patch.
 * SSBU_MASTERY_PANEL=0: the game's own panel, as 0.5.9. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "net_discord.h"
#include "net_results.h"

#define PANEL_ROW1_CURSOR 0x7101a19c48ull
#define PANEL_ROW1_BUILD  0x7101a29264ull
#define PANEL_ROW2_BUILD  0x7101a292d8ull
#define PANEL_ROW3_BUILD  0x7101a29334ull

static int panel_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_MASTERY_PANEL"); on = !(e && *e == '0'); }
    return on;
}

#ifdef _WIN32
static SRWLOCK panel_lock = SRWLOCK_INIT;
static DiscordMastery panel_points;     /* (the last answer, under panel_lock) */
static int panel_have;                  /* an answer is here */
static ULONGLONG panel_at;              /* GetTickCount64 of the last ask */
static volatile LONG panel_asking;

static DWORD WINAPI panel_fetch(LPVOID arg) {
    (void)arg;
    static DiscordMastery got;          /* (one ask at a time: panel_asking) */
    int ok = discord_mastery_fetch(&got);
    AcquireSRWLockExclusive(&panel_lock);
    if (ok) { panel_points = got; panel_have = 1; }
    ReleaseSRWLockExclusive(&panel_lock);
    static int said;
    if (said < 3) {
        said++;
        fprintf(stderr, "[mastery] select panel: the player's points %s\n",
                ok ? "came from the lobbies" : "are not known (no ticket, or no lobby answered): the panel shows ---");
    }
    InterlockedExchange(&panel_asking, 0);
    return 0;
}
static void panel_ask(void) {
    ULONGLONG now = GetTickCount64();
    if (panel_at && now - panel_at < 60000) return;
    if (InterlockedCompareExchange(&panel_asking, 1, 0) != 0) return;
    panel_at = now;
    HANDLE th = CreateThread(NULL, 0, panel_fetch, NULL, 0, NULL);
    if (th) CloseHandle(th);
    else InterlockedExchange(&panel_asking, 0);
}
/* the player's points of a fighter (its ui_chara): 1 with *out when known */
static int panel_points_of(u64 chara, long long *out) {
    char key[24] = "";
    if ((chara >> 56) != 0xc1 || !results_fighter_key(chara & 0xff0000ffffffffffull, key, sizeof key)) return 0;
    int kind = discord_fighter_of_key(key);
    if (kind < 0) return 0;
    int ok = 0;
    AcquireSRWLockShared(&panel_lock);
    if (panel_have) ok = discord_mastery_of(&panel_points, kind, out);
    ReleaseSRWLockShared(&panel_lock);
    return ok;
}
#else   /* (Linux, macOS: no mastery data; the rows show ---) */
static void panel_ask(void) {}
static int panel_points_of(u64 chara, long long *out) { (void)chara; (void)out; return 0; }
#endif

/* (pane handle, values) -> the row's number set */
/* signature: 16 words, sha256 c545c1a9089ca736 */
HLE_WRAP(7101a1c070) {
    u64 from = c->x[30], vals = c->x[1];
    int row = from == PANEL_ROW1_CURSOR || from == PANEL_ROW1_BUILD ? 1 : from == PANEL_ROW2_BUILD ? 2 : from == PANEL_ROW3_BUILD ? 3 : 0;
    if (!row || !vals || !panel_on()) { f_7101a1c070_orig(c); return; }
    u32 mine[8];                        /* (our copy of the values: the setter reads it during the call only) */
    for (int i = 0; i < 8; i++) mine[i] = ld32(vals + 4ull * (u64)i);
    u64 chara = ld64(vals + 24);
    long long pts = 0;
    int shown = 0;
    if (row == 1) {
        panel_ask();
        shown = panel_points_of(chara, &pts);
        if (pts < 0) pts = 0;
        if (pts > 0xfffffffell) pts = 0xfffffffell;
    }
    if (shown) { mine[0] = 1; mine[3] = 1; mine[4] = (u32)pts; }
    else mine[0] = 0;                   /* ("---") */
    static int said;
    if (said < 8) {
        said++;
        fprintf(stderr, "[mastery] select panel: row %d (fighter %016llx): the game's %u -> %s%lld\n", row, (unsigned long long)chara,
                ld32(vals + 16), shown ? "" : "--- ", shown ? pts : 0);
    }
    /* The copy goes to the guest's stack, below its sp, and x1 is its GUEST address: a host pointer is no guest address
     * on macOS (RT_MEMBASE: the guest's memory sits 1 TiB up), where the setter read the static copy's host address as
     * a guest one and the Online select ended in a bus error at "reading address 0x14xxxxd0c" (0.6.0/0.6.1, with
     * training_modpack or the CSK collection last in the backtrace: only the thread's outermost frame, not the cause). */
    u64 sp = c->sp, copy = (sp - sizeof mine) & ~15ull;
    for (int i = 0; i < 8; i++) st32(copy + 4ull * (u64)i, mine[i]);
    c->sp = copy;
    c->x[1] = copy;
    f_7101a1c070_orig(c);
    c->sp = sp;
}
