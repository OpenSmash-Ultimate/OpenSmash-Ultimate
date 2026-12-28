/* The select screens' 2D animations above 60 pictures a second: not worked out again when nothing changed (2026-12-24, the
 * character select under 240 as the mouse went over it fast).
 *
 * The game animates its 2D for every picture: nn::ui2d::AnimTransformBasic::Animate (main+0x3f070) looks up each curve at
 * the animation's frame and writes what it says into the panes and materials bound to it. The frame moves in the logic
 * frames only, 60 a second, so at 240 most of that gives the values already there - for the select screens' hundred icons
 * about 40% of the layout thread's time, which the game's main thread waits for at every picture.
 *
 * Here an animation is left out in a pass of the main loop when it was worked out in a pass after the last one that ran a
 * logic frame (the loop lays the 2D out before its logic: that pass's own is the state before it), this pass runs none
 * either, and the animation has the same frame, curves and bindings as then. And only once seen to be idle: what it writes
 * is compared before and after for the first times it could have been left out, and now and then after; one that ever
 * changed something - another animation or code writes the same pane - is worked out every time from then on. Curves that
 * write elsewhere than a pane's or a material's own values are never left out.
 *
 * A transform: +0x18 its file, +0x20 its frame, +0x24 enabled, +0x28 its textures, +0x30 its bindings (a target, its curves; 16 bytes each),
 * +0x38 how many. Curves: +0x1c how many blocks, +0x1d the target (0 a pane, 1 a material), +0x20 the blocks' offsets, each
 * starting with its tag. SSBU_UI_ANIM_SKIP=0: every animation at every picture, as the game does. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"

extern volatile u32 rt_pass_no, rt_logic_pass;   /* (hle_frame_rate.c) */
extern volatile LONG rt_refresh_mult;            /* (kernel.c) */
int sel_any_up(void);                            /* (hle_select_screens.c) */

enum { AN = 8192, PROVE = 6, AGAIN = 64 };
typedef struct {
    volatile LONG busy;
    u32 pass, seen;                  /* (worked out in that pass; asked for in that one) */
    u64 anim, curves, binds;
    u32 frame, count, good, left_out;
    u8 never, known;                 /* (never: it writes over something else; known: its curves looked at) */
} Idle;
static Idle table[AN];
static GuestFn *animate_orig;
static volatile LONG64 n_done, n_left;
static volatile u32 said_at;

static int guest(u64 v) { return (v >= ALIAS_BASE && v < ALIAS_BASE + ALIAS_SIZE) || (v >= HEAP_BASE && v < HEAP_BASE + HEAP_LIMIT); }

static int tags_known(u64 curves) {
    static const char T[][5] = {"FLPA", "FLVI", "FLVC", "FLMC", "FLTS", "FLTP"};
    if (!guest(curves) || ld8(curves + 0x1d) > 1) return 0;
    for (u32 i = 0, n = ld8(curves + 0x1c); i < n; i++) {
        u64 b = curves + ld32(curves + 0x20 + 4 * (u64)i);
        u32 tag = guest(b) ? ld32(b) : 0;
        int ok = 0;
        for (size_t k = 0; k < sizeof T / sizeof *T; k++) { u32 t; memcpy(&t, T[k], 4); ok |= t == tag; }
        if (!ok) return 0;
    }
    return 1;
}
static u64 mix(u64 h, u64 at, u32 n) {   /* (n bytes, not past the page's end: what stands behind may be anything) */
    if (!guest(at)) return h;
    u32 room = 0x1000 - (u32)(at & 0xFFF);
    if (n > room) n = room;
    for (u32 i = 0; i + 4 <= n; i += 4) h = (h ^ ld32(at + i)) * 0x100000001B3ull;
    return h;
}
static u64 values(u64 binds, u32 count) {   /* (all it may write) */
    u64 h = 0xcbf29ce484222325ull;
    for (u32 i = 0; i < count; i++) {
        u64 to = ld64(binds + 16 * (u64)i), curves = ld64(binds + 16 * (u64)i + 8);
        if (!guest(to)) continue;
        if (ld8(curves + 0x1d) == 0) {
            h = mix(h, to + 0x30, 0x28);                                                   /* (place, turn, scale, size) */
            h = (h ^ (ld8(to + 0x58) & ~0x10u) ^ (u64)ld8(to + 0x59) << 8) * 0x100000001B3ull;   /* (shown, alpha; 0x10: to be laid out) */
            h = mix(h, to + 0xd0, 0x20);                                                   /* (a picture's or a text's colours) */
        } else {
            h = mix(h, to, 0x28);
            h = mix(h, ld64(to + 8), 0x20);      /* (its colours) */
            h = mix(h, ld64(to + 0x18), 0x60);   /* (its textures, their places) */
        }
    }
    return h;
}

static void say(u32 pass) {
    u32 was = said_at;
    if (pass - was < 2400) return;
    if (pass - was > 4800) { said_at = pass; n_done = n_left = 0; return; }   /* (the screen just come up) */
    if (InterlockedCompareExchange((volatile LONG *)&said_at, (LONG)pass, (LONG)was) != (LONG)was) return;
    LONG64 a = InterlockedExchange64(&n_done, 0), b = InterlockedExchange64(&n_left, 0);
    static int lines;
    if (b && lines++ < 6)
        fprintf(stderr, "[select] the icons' animations: %lld worked out, %lld left out (nothing had changed) in the last %u pictures\n", (long long)a, (long long)b, pass - was);
}

static void animate(Cpu *c) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_UI_ANIM_SKIP"); on = !(e && *e == '0'); }
    u64 a = c->x[0];
    if (!on || rt_refresh_mult <= 2 || !sel_any_up() || !guest(a) || !ld8(a + 0x24)) { animate_orig(c); return; }
    u32 pass = rt_pass_no, frame = ld32(a + 0x20), count = ld16(a + 0x38);
    u64 curves = ld64(a + 0x18), binds = ld64(a + 0x30);
    u32 h = (u32)((a >> 4) * 0x9E3779B97F4A7C15ull >> 51);
    Idle *e = NULL;
    for (u32 k = 0; k < 4; k++) {
        Idle *s = &table[(h + k) & (AN - 1)];
        if (s->anim == a) { e = s; break; }
        if (!e && (!s->anim || pass - s->seen > 600)) e = s;
    }
    if (!e || InterlockedCompareExchange(&e->busy, 1, 0)) { animate_orig(c); return; }   /* (no room, or another thread at it) */
    int same = e->anim == a && e->curves == curves && e->binds == binds && e->count == count;
    if (!same) { e->anim = a; e->curves = curves; e->binds = binds; e->count = count; e->good = e->left_out = 0; e->never = 0; e->known = 0; }
    int idle = same && e->frame == frame && (i32)(e->pass - rt_logic_pass) > 0 && pass - e->pass < 60
               && !ld32(0x710523d000ull) && !ld32(0x710593b44cull);
    e->seen = pass;
    int left = 0;
    if (idle && !e->never) {
        if (!e->known) {
            e->known = 1;
            if (!count || !guest(binds)) e->never = 1;
            for (u32 i = 0; i < count && !e->never; i++) if (!tags_known(ld64(binds + 16 * (u64)i + 8))) e->never = 1;
        }
        if (!e->never) {
            if (e->good >= PROVE && ++e->left_out % AGAIN) left = 1;
            else {
                u64 was = values(binds, count);
                animate_orig(c);
                if (values(binds, count) != was) e->never = 1; else e->good++;
                e->busy = 0;
                InterlockedIncrement64(&n_done);
                return;
            }
        }
    }
    if (!left) { e->frame = frame; e->pass = pass; }
    InterlockedExchange(&e->busy, 0);
    if (left) { InterlockedIncrement64(&n_left); say(pass); return; }
    animate_orig(c);
    InterlockedIncrement64(&n_done);
}

void ui_anim_install(void) {
    u64 a = rt_hook_function(0x710003f070ull, rt_native(animate, "the select screens' animations: not again for nothing"));
    if (a) animate_orig = rt_lookup(a);
    else fprintf(stderr, "[select] the icons' animations NOT hooked: worked out at every picture\n");
}
