/* Presentation: frames leaving the display's buffer queue. */
#pragma once
#include "host.h"

/* Called at vsync with the graphic buffer description the driver registered for the slot
 * being shown (the flattened buffer, as received). */
void present_frame(const u8 *graphic_buffer, u32 size);
u64 present_frames(void);
/* (motion replay, ipc_vi.c) the guest address of the picture a queued buffer holds: 1, or 0; and a renderer's copy of a
 * picture (gfx_replay_show's token) shown */
int present_buffer_guest(const u8 *graphic_buffer, u32 size, u64 *guest);
void present_copy(u64 token);
