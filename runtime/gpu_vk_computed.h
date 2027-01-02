/* The second list of pipelines: "<shader cache>/pipelines_computed.warm", what the game's files say it can draw with and nobody was seen to
 * draw (tools/shaders/computed.py writes it, on the player's PC). Its records are those of the shipped list, and come after them.
 *
 * The preparation alone reads it, and gives them to the graphics driver last, for a time that has an end. The game does not load them, which
 * cost 1.6 GB of memory and 1.7 s of each start: it asks the driver for one as it is drawn (gpu_vk_ask.h). */
#ifndef GPU_VK_COMPUTED_H
#define GPU_VK_COMPUTED_H
#include "host.h"

typedef struct VkComputed {
    u8 *records;   /* (malloc's) */
    u32 n;
} VkComputed;

/* The list. head: the shipped list's first bytes, as this build writes them; record: a record's size. n is 0 where there is nothing to take.
 * SSBU_VK_COMPUTED=0: not read. */
VkComputed vk_computed_open(const char *cache, const void *head, size_t head_size, size_t record);
/* Whether there is one to be prepared (unopened). */
int vk_computed_there(const char *cache);
/* Whether the time for the list is over: as long as what came before it took (ms, asked with the first call), and 90 s at least, so that a slow PC
 * gets as far as a fast one. SSBU_VK_COMPUTED_S sets the seconds. */
int vk_computed_enough(u64 before_ms);
#endif
