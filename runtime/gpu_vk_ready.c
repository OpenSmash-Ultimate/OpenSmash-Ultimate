/* Whether the graphics driver still has what the preparation gave it (gpu_vk_ready.h). */
#include "gpu_vk_ready.h"

#define ENOUGH 8      /* (fewer answers say nothing) */
#define ONE_IN 8      /* (more than one in so many not there: lost) */

void vk_ready_ask(VkReady *r, const void *records, u32 n, size_t record, int (*ask)(const void *record)) {
    u32 k = n < VK_READY_SAMPLE ? n : VK_READY_SAMPLE;
    for (u32 i = 0; i < k; i++) {
        int is = ask((const u8 *)records + (size_t)((u64)n * i / k) * record);
        if (is == VK_READY_NOT_ASKED) continue;
        r->asked++;
        r->there += is == VK_READY_THERE;
        r->no_file += is == VK_READY_NO_FILE;
    }
}

int vk_ready_said(const VkReady *r) {
    if (r->asked < ENOUGH) return VK_READY_YES;
    if (r->no_file * ONE_IN > r->asked) return VK_READY_FILES_LOST;
    return (r->asked - r->there) * ONE_IN > r->asked ? VK_READY_DRIVER_LOST : VK_READY_YES;
}
