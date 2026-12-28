/* The menus' and the HUD's 2D animations at their own speed above 60 pictures a second (2026-12-26: at 240
 * the title's logo was there at once, and the glow on a chosen button blinked).
 *
 * The game moves two things of its 2D on once a picture, not once a logic frame (13.0.5, main.reloc.bin read): a job its main
 * loop starts at every pass (main+0x375e260, by its table at main+0x523d418) goes through the views shown and, for each,
 *   - moves its layout's animations on (AnimateAndUpdate, main+0x4b810: s0 how many of their frames, the view's own speed at
 *     +0x640, 1 as a rule), and those of the layouts inside it, which are given the same s0 by the same function;
 *   - moves its scrolling texts on (main+0x37a00b0: their place at +0x58 less their speed at +0x5c).
 * Their scripts and everything that waits for them run in the logic frames, 60 a second. So at 240 the animations took a
 * quarter of the time they are made for, and what waits a number of frames beside them did not.
 *
 * Here each pass moves them by the part of a logic frame it stands for (hle_frame_rate.c's rt_ui_step: 1/4 at 240, more after
 * a slow picture, always 1 from logic frame to logic frame): the time they take at 60, a new place at every picture. At 60 a
 * second nothing is changed. SSBU_UI_SPEED=0: as the game does, by the picture. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"

extern volatile float rt_ui_step;   /* (hle_frame_rate.c) */
/* The job's own two calls, told by where they return to: a layout inside another is moved on by the same function from
 * inside it, with an s0 already made less; the game's other calls place an animation (s0 0). No state is kept: the job may go
 * on on another thread than it began on (hle_fiber.c). */
#define FROM_JOB_LAYOUT 0x710375ef14ull
#define FROM_JOB_TEXT   0x710375ef78ull
static GuestFn *layout_orig, *text_orig;

static void layout(Cpu *c) {
    if (c->x[30] == FROM_JOB_LAYOUT) c->v[0].f[0] *= rt_ui_step;
    layout_orig(c);
}
static void text(Cpu *c) {
    float part = rt_ui_step;
    u64 at = c->x[0] + 0x5c;   /* (its speed: only read in there) */
    if (c->x[30] != FROM_JOB_TEXT || part == 1) { text_orig(c); return; }
    u32 speed = ld32(at);
    float f;
    memcpy(&f, &speed, 4);
    f *= part;
    u32 less;
    memcpy(&less, &f, 4);
    st32(at, less);
    text_orig(c);
    st32(at, speed);
}

void ui_speed_install(void) {
    const char *e = getenv("SSBU_UI_SPEED");
    if (e && *e == '0') return;
    u64 a = rt_hook_function(0x710004b810ull, rt_native(layout, "2D animations: at their own speed"));
    if (a) layout_orig = rt_lookup(a);
    u64 b = rt_hook_function(0x71037a00b0ull, rt_native(text, "scrolling texts: at their own speed"));
    if (b) text_orig = rt_lookup(b);
    fprintf(stderr, "[menu] 2D animations above 60 pictures a second: %s\n",
            a && b ? "at the speed they are made for" : "NOT all hooked, some move by the picture");
}
