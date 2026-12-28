/* The sound of a menu's scroll bar held with the mouse (hle_ui_sound.c). */
#pragma once

void ui_scroll_ready(void);   /* a menu with a scroll bar is up: the sound is read, once */
void ui_scroll_start(void);   /* the bar taken */
void ui_scroll_moves(int down);   /* it has just moved, down or up */
/* (ipc_audio.c, the output's thread) the sound over what the device plays next: 48 kHz stereo 16-bit */
void ui_sound_mix(short *out, unsigned frames);
