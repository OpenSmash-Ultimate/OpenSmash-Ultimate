/* The first draw with a pipeline this start has not loaded: the driver is asked for it "only if you have it already"
 * (VK_PIPELINE_CREATE_FAIL_ON_PIPELINE_COMPILE_REQUIRED_BIT). One the preparation has made comes back in a fraction of a millisecond, and the
 * draw is made in the same frame. One nobody has made comes back as "it must be compiled", and a maker thread makes it, as ever.
 *
 * So every pipeline that was prepared can be drawn with at once, without every one of them in memory. The drawing thread does the asking: here is
 * how long it may take in one frame, and when a driver is not asked any more, because it compiles where it was told not to. */
#ifndef GPU_VK_ASK_H
#define GPU_VK_ASK_H
#include "host.h"

enum { VK_ASK_PIPELINE, VK_ASK_PROGRAM, VK_ASK_KINDS };   /* (the driver's cache; a program's own file, read by the drawing thread) */
/* (the device's creation) can: the driver has pipelineCreationCacheControl. SSBU_VK_ASK=0: nothing is asked. */
void vk_ask_open(int can);
/* May the drawing thread ask for one more in this frame? */
int vk_ask_may(int kind, u64 frame);
/* It did: how long it took, and whether it was there. */
void vk_ask_took(int kind, u64 ns, int there);
/* (the status lines) */
void vk_ask_report(void);
#endif
