/* The fighter select screen opened anew by the game itself, with the player on it: a mod that went into the open game
 * (hle_open_add.c) has its fighter's tile there at once. The screen lays its tiles out as it opens, once.
 *
 * How the game goes from screen to screen (main 13.0.5, f_7103725030, a layer's step, once a frame): a screen that ended is taken
 * down, and the one below it on the layer's stack - the mode's, which chooses what comes next - goes on; with none below, the
 * next request in the layer's queue is made. So the screen is told to end, as the game does it, the request it was made from is
 * put in the queue once more, and the stack is empty for the game until the new one is there: the mode never hears of it.
 *   a layer: +0x20 its queue, +0x28 its screens, +0x30 what to do (2: end the one that is up), +0x38 the one that is up, +0x8c it ends;
 *   the queue: a list (last, first, how many) of 0xB0 bytes each, then from +0x18 the last one taken: two names (hash, length, text), +0xA8 what goes with it;
 *   the screens: +0x30 the stack (from, to), +0x60 the one that is up: +8 the hash and +0x10 the text of its name.
 * (Not an HLE of anything: named hle_ so every build's runtime file pattern takes it.) SSBU_SELECT_AGAIN=0: never.
 * Tests: SSBU_SELECT_AGAIN_TEST=<seconds>: so long after the screen came up, once. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "frame_hooks.h"
#include "swap.h"

void input_seq_mark(const char *what);   /* (hle_hid.c) */
volatile int select_agains;   /* how often it did (hle_bench.c) */

#ifndef _WIN32
int select_again(void) { return 0; }
#else
#define MAIN 0x7100000000ull
#define LAYERS (MAIN + 0x523cd78)
#define GUEST_ALLOC (MAIN + 0x392e290)   /* (align, size) */
#define SAY(...) do { fprintf(stderr, "[select] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)

static u64 r64(u64 a) { return *P(u64, a); }
static u32 r32(u64 a) { return *P(u32, a); }
static void w64(u64 a, u64 v) { *PW(u64, a) = v; }
static void w32(u64 a, u32 v) { *PW(u32, a) = v; }

enum { NONE, WANTED, OPENS, DONE, NOT };
static volatile LONG state;
static u64 queue, screens, stack_to, node;
static ULONGLONG since;

static int up(u64 *layer) {
    u64 q = r64(LAYERS);
    if (!q || q == LAYERS) return 0;
    *layer = q - 8;
    u64 all = r64(*layer + 0x28), p = all ? r64(all + 0x60) : 0;
    return p && !strcmp(P(const char, p + 0x10), "CharaSelectScene");
}

static int begin(Cpu *c) {
    u64 layer;
    if (!up(&layer)) return 0;
    queue = r64(layer + 0x20);
    screens = r64(layer + 0x28);
    if (r32(layer + 0x30) || *P(u8, layer + 0x8C) || r64(layer + 0x38) != r64(screens + 0x60)) { SAY("the game is about to go elsewhere"); return 0; }
    if (r64(queue + 0x10) || strcmp(P(const char, queue + 0x20), "CharaSelectScene") || !r64(queue + 0x60)) {   /* (its second name's hash and length: none after a screen opened from this one, and what goes with it is gone) */
        SAY("the last request is not this screen's: \"%s\"", P(const char, queue + 0x20));
        return 0;
    }
    Cpu was = *c;
    c->x[0] = 0x10; c->x[1] = 0xB0;
    rt_call(c, GUEST_ALLOC);
    node = c->x[0];
    *c = was;
    if (!node) return 0;
    memcpy(G2W(node + 0x10, 0xA0), G2H(queue + 0x18), 0xA0);
    u64 held = r64(node + 0xA8);
    if (held) InterlockedIncrement64((volatile LONG64 *)PW(u64, held + 8));
    u64 last = r64(queue);
    w64(node, last);
    w64(node + 8, queue);
    w64(last + 8, node);
    w64(queue, node);
    w64(queue + 0x10, 1);
    stack_to = r64(screens + 0x38);
    w64(screens + 0x38, r64(screens + 0x30));
    w32(layer + 0x30, 2);
    since = GetTickCount64();
    SAY("opens anew, %s", r64(node + 0xA0) ? "with what it was given" : "given nothing");
    return 1;
}

static void frame_end(Cpu *c, const u64 args[8], void *unused) {
    (void)args; (void)unused;
    static int test = -1;
    static ULONGLONG seen;
    if (test < 0) { const char *e = getenv("SSBU_SELECT_AGAIN_TEST"); test = e ? atoi(e) : 0; }
    if (test > 0 && state == NONE) {
        u64 layer;
        if (!up(&layer)) seen = 0;
        else if (!seen) seen = GetTickCount64();
        else if (GetTickCount64() - seen > test * 1000ull) { test = 0; InterlockedExchange(&state, WANTED); }
    }
    if (state == WANTED) InterlockedExchange(&state, begin(c) ? OPENS : NOT);
    else if (state == OPENS && !r64(queue + 0x10)) {   /* (taken from the queue, and made in the same step) */
        w64(screens + 0x38, stack_to);
        SAY("there again after %llu ms", GetTickCount64() - since);
        select_agains++;
        input_seq_mark("select-again");
        InterlockedExchange(&state, DONE);
    }
}

/* (any thread but the game's) 1: it opened anew; 0: it is not up, or could not */
int select_again(void) {
    const char *off = getenv("SSBU_SELECT_AGAIN");
    if ((off && *off == '0') || InterlockedCompareExchange(&state, WANTED, NONE) != NONE) return 0;
    while (state == WANTED || state == OPENS) Sleep(20);
    return InterlockedExchange(&state, NONE) == DONE;
}

__attribute__((constructor)) static void select_again_start(void) { frame_hook_add(FRAME_HOOK_END, 510, NULL, frame_end, NULL); }
#endif
