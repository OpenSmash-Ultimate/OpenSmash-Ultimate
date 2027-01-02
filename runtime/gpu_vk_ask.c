/* The first draw with a pipeline this start has not loaded (gpu_vk_ask.h). The drawing thread's alone, but for the report. */
#include "gpu_vk_ask.h"
#include <stdio.h>
#include <stdlib.h>

#define FRAME_NS 3000000ull   /* (a frame's share for all of it: past that the makers get the rest, and those draws come a frame or two later) */
#define SLOW_NS 8000000ull    /* (measured 0.15 ms for one that is there, 0.005 ms for one that is not) */
#define SLOW_MOST 4           /* (this many slow ones: not asked again. One or two are the disk's, or another program's) */

static const char *const kinds[VK_ASK_KINDS] = {"pipelines", "programs"};
static int on[VK_ASK_KINDS];
static u32 slow[VK_ASK_KINDS];
static u64 asked[VK_ASK_KINDS], found[VK_ASK_KINDS], spent[VK_ASK_KINDS], longest[VK_ASK_KINDS], put_off;
static u64 at_frame = ~0ull, in_frame;

void vk_ask_open(int can) {
    const char *e = getenv("SSBU_VK_ASK");
    int wanted = !(e && *e == '0');
    on[VK_ASK_PIPELINE] = wanted && can;
    on[VK_ASK_PROGRAM] = wanted;
    fprintf(stderr, "[vulkan] a pipeline that was prepared and not loaded: %s\n", !wanted ? "made by a maker thread (SSBU_VK_ASK=0)" : can ? "taken from the driver as it is drawn"
            : "made by a maker thread, this driver cannot be asked for it");
}

int vk_ask_may(int kind, u64 frame) {
    if (!on[kind]) return 0;
    if (frame != at_frame) { at_frame = frame; in_frame = 0; }
    if (in_frame < FRAME_NS) return 1;
    put_off++;
    return 0;
}

void vk_ask_took(int kind, u64 ns, int there) {
    asked[kind]++;
    found[kind] += there != 0;
    spent[kind] += ns;
    in_frame += ns;
    if (ns > longest[kind]) longest[kind] = ns;
    if (ns < SLOW_NS || ++slow[kind] < SLOW_MOST) return;
    on[kind] = 0;
    fprintf(stderr, "[vulkan] %s: not asked for as they are drawn any more, %u took over %llu ms (the longest %.1f ms)\n", kinds[kind], slow[kind],
            SLOW_NS / 1000000ull, longest[kind] / 1e6);
}

void vk_ask_report(void) {
    if (!asked[VK_ASK_PIPELINE] && !asked[VK_ASK_PROGRAM]) return;
    fprintf(stderr, "[status] vulkan, not loaded and asked for as they were drawn:");
    for (int k = 0; k < VK_ASK_KINDS; k++)
        fprintf(stderr, " %llu %s, %llu of them prepared (%.3f ms on average, %.1f the longest)%s", (unsigned long long)asked[k], kinds[k], (unsigned long long)found[k],
                asked[k] ? spent[k] / 1e6 / (double)asked[k] : 0.0, longest[k] / 1e6, k + 1 < VK_ASK_KINDS ? ";" : "");
    fprintf(stderr, "; %llu put off for the frame's sake\n", (unsigned long long)put_off);
}
