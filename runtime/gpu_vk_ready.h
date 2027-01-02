/* Whether the graphics driver still has what the preparation gave it: asked, at each start, for a few pipelines out of the whole.
 *
 * The note "<list>.ready" says that they were given to it. It cannot say that they are still there: a driver's cache is emptied by a clean-up
 * program, by its own limit, or by hand, and shader files go the same way. Then the note says ready and the match has gaps. */
#ifndef GPU_VK_READY_H
#define GPU_VK_READY_H
#include "host.h"

enum { VK_READY_GONE, VK_READY_THERE, VK_READY_NO_FILE, VK_READY_NOT_ASKED };   /* (NOT_ASKED: no pipeline, or one that is left out on purpose) */
enum { VK_READY_YES, VK_READY_DRIVER_LOST, VK_READY_FILES_LOST };

typedef struct VkReady { u32 asked, there, no_file; } VkReady;

/* Asks for VK_READY_SAMPLE of these n records, evenly spread. ask: one of the answers above, for one record. */
#define VK_READY_SAMPLE 32
void vk_ready_ask(VkReady *r, const void *records, u32 n, size_t record, int (*ask)(const void *record));
/* What the answers together say. A few that are not there are no sign of it: a driver refuses some, and some programs cannot be translated. */
int vk_ready_said(const VkReady *r);
#endif
